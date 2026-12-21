package main

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"reflect"
	"strings"
	"testing"
	"time"
)

func TestRelayRetriesAndDrains(t *testing.T) {
	client, server := net.Pipe()
	request := []byte("request")
	response := []byte("response")
	serverDone := make(chan error, 1)
	go func() {
		defer server.Close()
		got := make([]byte, len(request))
		if _, err := io.ReadFull(server, got); err != nil {
			serverDone <- err
			return
		}
		if !bytes.Equal(got, request) {
			serverDone <- errors.New("request changed")
			return
		}
		_, err := server.Write(response)
		serverDone <- err
	}()

	dials := 0
	dial := func() (net.Conn, error) {
		dials++
		if dials <= 6 {
			return nil, errors.New("private diagnostic containing mail or secrets")
		}
		return client, nil
	}
	var delays []time.Duration
	sleep := func(delay time.Duration) { delays = append(delays, delay) }
	var diagnostics bytes.Buffer
	var output bytes.Buffer
	runRelay(bytes.NewReader(request), &output, log.New(&diagnostics, "", 0), dial, sleep)

	if err := <-serverDone; err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(output.Bytes(), response) {
		t.Fatalf("response changed: %q", output.Bytes())
	}
	wantDelays := []time.Duration{250 * time.Millisecond, 500 * time.Millisecond, time.Second, 2 * time.Second, 4 * time.Second, 5 * time.Second}
	if !reflect.DeepEqual(delays, wantDelays) {
		t.Fatalf("retry delays %v, want %v", delays, wantDelays)
	}
	logs := diagnostics.String()
	if strings.Contains(logs, "private diagnostic") {
		t.Fatal("relay logged error contents")
	}
	for _, field := range []string{"stage=dial", "stage=connect", "stage=stop", "error=*errors.errorString", "exit_code=0"} {
		if !strings.Contains(logs, field) {
			t.Fatalf("diagnostics missing %q: %s", field, logs)
		}
	}
}

func TestReaderDeadlinePreservesCommittedIndex(t *testing.T) {
	client, server := net.Pipe()
	committed := &index{Validity: 7}
	reader := remote{conn: client, cached: committed, committed: committed}
	requestSeen := make(chan struct{})
	release := make(chan struct{})
	go func() {
		var request [8]byte
		if _, err := io.ReadFull(server, request[:]); err == nil {
			close(requestSeen)
		}
		<-release
		server.Close()
	}()

	reader.mu.Lock()
	started := time.Now()
	_, err := reader.exchangeLockedTimeout(0, 0, 1, 20*time.Millisecond)
	elapsed := time.Since(started)
	reader.mu.Unlock()
	<-requestSeen
	close(release)

	if !errors.Is(err, stale) || elapsed > time.Second {
		t.Fatalf("deadline result %v after %s", err, elapsed)
	}
	if reader.conn != nil || reader.cached != nil {
		t.Fatal("failed connection remained active")
	}
	if reader.committed != committed {
		t.Fatal("committed index was discarded")
	}
	if reader.readiness() != readerUnavailable {
		t.Fatal("failed reader did not become unavailable")
	}
}

func TestReadinessAndConditionalIndexAfterReconnect(t *testing.T) {
	oldClient, oldServer := net.Pipe()
	reader := remote{conn: oldClient}
	oldDone := make(chan error, 1)
	go func() {
		defer oldServer.Close()
		var request [8]byte
		if _, err := io.ReadFull(oldServer, request[:]); err != nil {
			oldDone <- err
			return
		}
		if binary.BigEndian.Uint64(request[:]) != 0 {
			oldDone <- fmt.Errorf("initial request was conditional: %x", request)
			return
		}
		raw, err := json.Marshal(index{Version: 2, Validity: 7, Next: 3, Conditional: true, Items: []item{
			{State: "verified", UID: 2, Digest: strings.Repeat("a", 64), Size: 1, Folder: "test"},
		}})
		if err == nil {
			err = binary.Write(oldServer, binary.BigEndian, uint32(len(raw)))
		}
		if err == nil {
			err = writeRequest(oldServer, raw)
		}
		oldDone <- err
	}()

	initial, err := reader.Index()
	if err != nil {
		t.Fatal(err)
	}
	if err := <-oldDone; err != nil {
		t.Fatal(err)
	}

	newClient, newServer := net.Pipe()
	defer newClient.Close()
	reader.attach(newClient)
	newDone := make(chan error, 1)
	go func() {
		defer newServer.Close()
		for _, expected := range []uint64{2, 1} {
			var request [8]byte
			if _, err := io.ReadFull(newServer, request[:]); err != nil {
				newDone <- err
				return
			}
			if binary.BigEndian.Uint64(request[:]) != expected {
				newDone <- fmt.Errorf("request %x, want %d", request, expected)
				return
			}
			response := []byte{byte(expected)}
			if expected == 2 {
				response[0] = 0x82
			}
			if err := binary.Write(newServer, binary.BigEndian, uint32(len(response))); err != nil {
				newDone <- err
				return
			}
			if err := writeRequest(newServer, response); err != nil {
				newDone <- err
				return
			}
		}
		newDone <- nil
	}()

	if status := reader.readiness(); status != readerReady {
		t.Fatalf("readiness %s", status)
	}
	reconnected, err := reader.Index()
	if err != nil {
		t.Fatal(err)
	}
	if reconnected != initial || reader.committed != initial {
		t.Fatal("reconnect replaced the committed index")
	}
	if err := <-newDone; err != nil {
		t.Fatal(err)
	}
}

func TestRejectLegacyReadiness(t *testing.T) {
	reader := scriptedReader(t, []byte{2}, 0)
	if reader.readiness() != readerUnavailable {
		t.Fatal("accepted a legacy reader without protocol 2 descriptors")
	}
}

func TestRelayGivesUpOnDeadChannel(t *testing.T) {
	attempts := 0
	code := runRelay(bytes.NewReader(nil), io.Discard, log.New(io.Discard, "", 0), func() (net.Conn, error) {
		attempts++
		return nil, io.EOF
	}, func(time.Duration) {})
	if code == 0 || attempts != 7 {
		t.Fatalf("exit %d after %d attempts", code, attempts)
	}
}
