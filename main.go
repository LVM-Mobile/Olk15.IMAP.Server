package main

import (
	"bufio"
	"crypto/tls"
	"crypto/x509"
	"log"
	"net"
	"os"
	"strings"
	"time"

	"github.com/emersion/go-imap/v2"
	"github.com/emersion/go-imap/v2/imapserver"
)

func read(path string) []byte {
	b, err := os.ReadFile(path)
	if err != nil {
		log.Fatal("Missing local configuration")
	}
	return b
}

func health() {
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(read("/config/cert.pem")) {
		os.Exit(1)
	}
	c, err := tls.DialWithDialer(&net.Dialer{Timeout: 2 * time.Second}, "tcp", "127.0.0.1:19993", &tls.Config{RootCAs: roots})
	if err != nil {
		os.Exit(1)
	}
	defer c.Close()
	c.SetReadDeadline(time.Now().Add(time.Second))
	line, err := bufio.NewReader(c).ReadString('\n')
	if err != nil || !strings.HasPrefix(line, "* OK") {
		os.Exit(1)
	}
}

func main() {
	if len(os.Args) == 2 && os.Args[1] == "health" {
		health()
		return
	}
	if len(os.Args) == 3 && os.Args[2] == "--json" && (os.Args[1] == "reader-status" || os.Args[1] == "retry-status" || os.Args[1] == "recovery-status") {
		if !checkReaderStatus("/status/v1") {
			os.Exit(1)
		}
		return
	}
	if len(os.Args) == 2 && (os.Args[1] == "reader-status" || os.Args[1] == "retry-status") {
		endpoint := "/ready"
		if os.Args[1] == "retry-status" {
			endpoint = "/retries"
		}
		if !checkReaderStatus(endpoint) {
			os.Exit(1)
		}
		return
	}
	if len(os.Args) == 2 && os.Args[1] == "relay" {
		relay()
		return
	}
	username := "archive"
	if value, set := os.LookupEnv("OLK15_READ_ONLY"); set && value != "true" {
		log.Fatal("OLK15_READ_ONLY must be true")
	}
	cert, err := tls.LoadX509KeyPair("/config/cert.pem", "/config/key.pem")
	if err != nil {
		log.Fatal("Invalid TLS configuration")
	}
	credential := read("/config/digest")
	if len(credential) != 32 {
		log.Fatal("Invalid credentials")
	}
	var src provider
	if len(os.Args) == 2 && (os.Args[1] == "bridge" || os.Args[1] == "desktop") {
		address := ":19994"
		if os.Args[1] == "desktop" {
			address = privateReader
			username = desktopSettings()
		}
		reader := &remote{}
		if err := reader.listen(cert, address); err != nil {
			log.Fatal("Reader channel unavailable")
		}
		if os.Args[1] == "desktop" {
			if err := listenReaderStatus(reader); err != nil {
				log.Fatal("Reader readiness listener unavailable")
			}
		}
		src = reader
	} else if len(os.Args) == 1 {
		pin := read("/config/fixture.sha256")
		if len(pin) != 32 {
			log.Fatal("Invalid fixture pin")
		}
		sample := fixtureSource{"/source/demo.olk15MsgSource", [32]byte(pin)}
		if _, err := sample.Read(); err != nil {
			log.Fatal(stale)
		}
		src = sample
	} else {
		log.Fatal("Unknown mode")
	}
	listener, err := tls.Listen("tcp", ":19993", &tls.Config{Certificates: []tls.Certificate{cert}, MinVersion: tls.VersionTLS12})
	if err != nil {
		log.Fatal(err)
	}
	server := imapserver.New(&imapserver.Options{Caps: imap.CapSet{imap.CapIMAP4rev1: {}, imap.CapNamespace: {}}, NewSession: func(*imapserver.Conn) (imapserver.Session, *imapserver.GreetingData, error) {
		return &session{data: src, credential: credential, username: username}, nil, nil
	}})
	log.Fatal(server.Serve(listener))
}
