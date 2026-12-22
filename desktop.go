package main

import (
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"path"
	"regexp"
	"strconv"
	"strings"
	"time"
	"unicode"
)

const (
	privateReader       = "127.0.0.1:19994"
	readerStatusAddress = "127.0.0.1:19996"
	relayDialTimeout    = 5 * time.Second
	relayInitialBackoff = 250 * time.Millisecond
	relayMaxBackoff     = 5 * time.Second
	relayWriteTimeout   = 10 * time.Second
	relayDrainTimeout   = 5 * time.Second
)

var aggregateStats = regexp.MustCompile(`^[a-z_]+=[0-9]+( [a-z_]+=[0-9]+)*$`)

func (r *remote) retryStats() string {
	if !r.mu.TryLock() {
		return ""
	}
	defer r.mu.Unlock()
	data, err := r.exchangeLockedTimeout(0, 3, 1024, readerReadyTimeout)
	if err != nil || !aggregateStats.Match(data) {
		return ""
	}
	return string(data)
}

func listenReaderStatus(reader *remote) error {
	listener, err := net.Listen("tcp", readerStatusAddress)
	if err != nil {
		return err
	}
	mux := http.NewServeMux()
	mux.HandleFunc("GET /ready", func(w http.ResponseWriter, _ *http.Request) {
		status := reader.healthStatus(time.Now())
		if status != readerReady {
			w.WriteHeader(http.StatusServiceUnavailable)
		}
		fmt.Fprintln(w, status)
	})
	mux.HandleFunc("GET /status/v1", func(w http.ResponseWriter, _ *http.Request) {
		data, ok := reader.diagnostics()
		w.Header().Set("Content-Type", "application/json")
		if !ok {
			w.WriteHeader(http.StatusServiceUnavailable)
		}
		fmt.Fprintln(w, string(data))
	})
	go func() {
		for range time.Tick(healthInterval / 2) {
			reader.readiness()
		}
	}()
	mux.HandleFunc("GET /retries", func(w http.ResponseWriter, _ *http.Request) {
		stats := reader.retryStats()
		if stats == "" {
			http.Error(w, "reader busy or unavailable", http.StatusServiceUnavailable)
			return
		}
		fmt.Fprintln(w, stats)
	})
	go func() {
		for range time.Tick(time.Minute) {
			if stats := reader.retryStats(); stats != "" {
				log.Printf("reader stage=retries %s", stats)
			}
		}
	}()
	server := &http.Server{Handler: mux, ReadHeaderTimeout: time.Second, WriteTimeout: 4 * time.Second}
	go func() {
		if err := server.Serve(listener); err != nil && err != http.ErrServerClosed {
			log.Print("Reader readiness listener stopped")
		}
	}()
	return nil
}

func checkReaderStatus(endpoint string) bool {
	client := &http.Client{Timeout: 3 * time.Second}
	response, err := client.Get("http://" + readerStatusAddress + endpoint)
	if err != nil {
		if endpoint == "/status/v1" {
			fmt.Println(unavailableJSON)
		} else {
			fmt.Println("reader-status-unavailable")
		}
		return false
	}
	defer response.Body.Close()
	io.Copy(os.Stdout, io.LimitReader(response.Body, 1024))
	return response.StatusCode == http.StatusOK
}

func desktopSettings() string {
	root := os.Getenv("OLK15_PROFILE_ROOT")
	if !path.IsAbs(root) || path.Clean(root) == "/" || strings.IndexFunc(root, unicode.IsControl) >= 0 {
		log.Fatal("Set OLK15_PROFILE_ROOT to the absolute Mac profile Data directory")
	}
	if value := os.Getenv("OLK15_ACCOUNT_ID"); value != "" {
		id, err := strconv.ParseInt(value, 10, 64)
		if err != nil || id < 1 || strconv.FormatInt(id, 10) != value {
			log.Fatal("OLK15_ACCOUNT_ID must be a positive integer")
		}
	}
	if v := os.Getenv("OLK15_RECONSTRUCT"); v != "true" && v != "false" {
		log.Fatal("OLK15_RECONSTRUCT must be true or false")
	}
	name := os.Getenv("OLK15_USERNAME")
	if name == "" || strings.TrimSpace(name) != name || strings.IndexFunc(name, unicode.IsControl) >= 0 {
		log.Fatal("Invalid OLK15_USERNAME")
	}
	return name
}

type relayResult struct {
	stage string
	err   error
}

type relayNetworkWriter struct{ conn net.Conn }

func (w relayNetworkWriter) Write(data []byte) (int, error) {
	if err := w.conn.SetWriteDeadline(time.Now().Add(relayWriteTimeout)); err != nil {
		return 0, err
	}
	return w.conn.Write(data)
}

func relayStreams(conn net.Conn, stdin io.Reader, stdout io.Writer) relayResult {
	done := make(chan relayResult, 2)
	go func() {
		_, err := io.Copy(relayNetworkWriter{conn}, stdin)
		done <- relayResult{stage: "stdin", err: err}
	}()
	go func() {
		_, err := io.Copy(stdout, conn)
		done <- relayResult{stage: "reader", err: err}
	}()

	first := <-done
	if first.stage == "reader" {
		conn.Close()
		return first
	}
	if writer, ok := conn.(interface{ CloseWrite() error }); ok {
		writer.CloseWrite()
	}
	conn.SetReadDeadline(time.Now().Add(relayDrainTimeout))
	second := <-done
	conn.Close()
	if first.err != nil {
		return first
	}
	return second
}

func runRelay(stdin io.Reader, stdout io.Writer, logger *log.Logger, dial func() (net.Conn, error), sleep func(time.Duration)) int {
	backoff := relayInitialBackoff
	var conn net.Conn
	for attempt := 1; ; attempt++ {
		started := time.Now()
		var err error
		conn, err = dial()
		if err == nil {
			logger.Printf("relay stage=connect duration=%s", time.Since(started).Round(time.Millisecond))
			break
		}
		if attempt >= 7 {
			logger.Printf("relay stage=dial duration=%s exit_code=1 error=%T", time.Since(started).Round(time.Millisecond), err)
			return 1
		}
		logger.Printf("relay stage=dial duration=%s error=%T retry=%s", time.Since(started).Round(time.Millisecond), err, backoff)
		sleep(backoff)
		backoff *= 2
		if backoff > relayMaxBackoff {
			backoff = relayMaxBackoff
		}
	}

	started := time.Now()
	result := relayStreams(conn, stdin, stdout)
	code := 0
	if result.err != nil {
		code = 1
	}
	logger.Printf("relay stage=stop direction=%s duration=%s exit_code=%d error=%T", result.stage, time.Since(started).Round(time.Millisecond), code, result.err)
	return code
}

func relay() {
	dialer := net.Dialer{Timeout: relayDialTimeout, KeepAlive: 30 * time.Second}
	code := runRelay(os.Stdin, os.Stdout, log.New(os.Stderr, "", 0), func() (net.Conn, error) {
		return dialer.Dial("tcp", privateReader)
	}, time.Sleep)
	if code != 0 {
		os.Exit(code)
	}
}
