package main

import (
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/emersion/go-imap/v2"
)

type item struct {
	UID     imap.UID
	Arrived int64
	Sent    int64
	Digest  string
	Size    int64
	Folder  string
}
type index struct {
	Validity    uint32
	Next        imap.UID
	Items       []item
	Conditional bool
	folders     map[string]*index
	names       []string
}
type provider interface {
	Index() (*index, error)
	Payload(uint32, item) ([]byte, error)
}

func (s fixtureSource) Index() (*index, error) {
	data, err := s.Read()
	if err != nil {
		return nil, err
	}
	idx := &index{Validity: 1, Next: 2, Items: []item{{UID: 1, Arrived: fixtureDate.Unix(), Sent: fixtureDate.Unix(), Size: int64(len(data)), Folder: "INBOX"}}}
	idx.partition()
	return idx, nil
}
func (s fixtureSource) Payload(_ uint32, _ item) ([]byte, error) { return s.Read() }

// Build one immutable directory per generation. Keep each folder ordered by UID.
// An open session pins only its selected folder when the reader publishes a change.
func (idx *index) partition() {
	counts := map[string]int{"INBOX": 0}
	for _, m := range idx.Items {
		counts[m.Folder]++
	}
	idx.folders = make(map[string]*index, len(counts))
	idx.names = make([]string, 0, len(counts))
	for name, n := range counts {
		idx.names = append(idx.names, name)
		idx.folders[name] = &index{Validity: idx.Validity, Next: idx.Next, Items: make([]item, 0, n)}
	}
	sort.Strings(idx.names)
	for _, m := range idx.Items {
		box := idx.folders[m.Folder]
		box.Items = append(box.Items, m)
	}
	idx.Items = nil
}

// One outbound connection from the Mac. Serialize requests, never persist payloads.
// Each request is a pair of big-endian uint32s (validity, uid). Zero requests
// the current index. Responses are length-prefixed. Zero length means stale.
type remote struct {
	mu     sync.Mutex
	conn   net.Conn
	cached *index
}

func (r *remote) listen(cert tls.Certificate, address string) error {
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(read("/config/reader.pem")) {
		return stale
	}
	ln, err := tls.Listen("tcp", address, &tls.Config{
		Certificates: []tls.Certificate{cert}, MinVersion: tls.VersionTLS12,
		ClientCAs: roots, ClientAuth: tls.RequireAndVerifyClientCert,
	})
	if err != nil {
		return err
	}
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			conn.SetDeadline(time.Now().Add(5 * time.Second))
			if conn.(*tls.Conn).Handshake() != nil {
				conn.Close()
				continue
			}
			r.mu.Lock()
			if r.conn != nil {
				r.conn.Close()
			}
			r.cached = nil
			r.conn = conn
			r.mu.Unlock()
		}
	}()
	return nil
}

func (r *remote) exchangeLocked(validity uint32, uid imap.UID, limit uint32) ([]byte, error) {
	c := r.conn
	if c == nil {
		return nil, stale
	}
	c.SetDeadline(time.Now().Add(90 * time.Second))
	var request [8]byte
	binary.BigEndian.PutUint32(request[:4], validity)
	binary.BigEndian.PutUint32(request[4:], uint32(uid))
	var size uint32
	if _, err := c.Write(request[:]); err == nil && binary.Read(c, binary.BigEndian, &size) == nil && size <= limit {
		if size == 0 {
			return nil, stale
		}
		data := make([]byte, size)
		if _, err := io.ReadFull(c, data); err == nil {
			return data, nil
		}
	}
	c.Close()
	r.conn = nil
	r.cached = nil
	return nil, stale
}

func (r *remote) Index() (*index, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	// (0,1) asks whether the last successfully decoded index is still current.
	// A new connection always starts with an unconditional (0,0) request.
	var conditional imap.UID
	if r.cached != nil {
		conditional = 1
	}
	raw, err := r.exchangeLocked(0, conditional, 32<<20)
	if err == nil && conditional == 1 && len(raw) == 1 && raw[0] == 1 {
		return r.cached, nil
	}
	r.cached = nil
	if err != nil {
		return nil, err
	}
	var idx index
	if json.Unmarshal(raw, &idx) != nil || idx.Validity == 0 || idx.Next == 0 {
		return nil, stale
	}
	var last imap.UID
	for _, m := range idx.Items {
		if m.UID <= last || m.UID >= idx.Next || len(m.Digest) != 64 || m.Size <= 0 || m.Size > 64<<20 || m.Folder == "" {
			return nil, stale
		}
		last = m.UID
	}
	idx.partition()
	if idx.Conditional {
		r.cached = &idx
	}
	return &idx, nil
}

func (r *remote) Payload(validity uint32, m item) ([]byte, error) {
	r.mu.Lock()
	data, err := r.exchangeLocked(validity, m.UID, uint32(m.Size))
	r.mu.Unlock()
	if err != nil || int64(len(data)) != m.Size {
		return nil, stale
	}
	sum := sha256.Sum256(data)
	if !strings.EqualFold(hex.EncodeToString(sum[:]), m.Digest) {
		return nil, errors.New("source revision changed")
	}
	return data, nil
}
