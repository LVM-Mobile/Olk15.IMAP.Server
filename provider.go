package main

import (
	"bytes"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"log"
	"net"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/emersion/go-imap/v2"
)

type binding struct {
	digest [sha256.Size]byte
	size   int64
}

type item struct {
	// Shared by sessions pinned to this generation. Never retain the payload.
	resolved *atomic.Pointer[binding]
	State    string
	UID      imap.UID
	Arrived  int64
	Sent     int64
	Digest   string
	Size     int64
	Folder   string
}
type index struct {
	Version        int
	Validity       uint32
	Next           imap.UID
	Items          []item
	Conditional    bool
	FailureDetails bool
	HealthV1       bool
	folders        map[string]*index
	names          []string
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

func (m item) metadata() item {
	if m.resolved != nil {
		if b := m.resolved.Load(); b != nil {
			m.Size, m.Digest, m.State = b.size, hex.EncodeToString(b.digest[:]), "verified"
		}
	}
	return m
}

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
		if m.State == "unresolved" {
			m.resolved = new(atomic.Pointer[binding])
		}
		box := idx.folders[m.Folder]
		box.Items = append(box.Items, m)
	}
	idx.Items = nil
}

// One outbound connection from the Mac. Serialize requests, never persist payloads.
// Each request is a pair of big-endian uint32s (validity, uid). Zero requests
// the current index. (0,2) requires the v2 readiness marker 0x82.
// Responses are length-prefixed. Nonempty FETCH replies start with SHA-256.
// Zero length means stale.
type readerStatus int32

const (
	readerWaiting readerStatus = iota
	readerChecking
	readerReady
	readerDegraded
	readerUnavailable
)

func (status readerStatus) String() string {
	switch status {
	case readerChecking:
		return "checking-reader"
	case readerReady:
		return "ready"
	case readerDegraded:
		return "degraded"
	case readerUnavailable:
		return "reader-unavailable"
	default:
		return "waiting-for-reader"
	}
}

const (
	readerHandshakeTimeout = 5 * time.Second
	readerReadyTimeout     = 2 * time.Second
	readerRequestTimeout   = 90 * time.Second
)

type remote struct {
	mu        sync.Mutex
	detailed  bool
	conn      net.Conn
	cached    *index
	committed *index
	status    atomic.Pointer[healthSample]
	progress  bool
}

const healthInterval = 10 * time.Second

type healthSample struct {
	state readerStatus
	at    time.Time
}

func (r *remote) setStatus(status readerStatus) {
	previous := r.status.Swap(&healthSample{status, time.Now()})
	if previous == nil || previous.state != status {
		log.Printf("reader stage=readiness status=%s", status)
	}
}

// Docker probes read a timestamped sample and never wait behind a payload.
func (r *remote) healthStatus(now time.Time) readerStatus {
	sample := r.status.Load()
	if sample == nil {
		return readerWaiting
	}
	if now.Sub(sample.at) > 2*healthInterval {
		return readerUnavailable
	}
	return sample.state
}

func (r *remote) probeLocked() {
	reply, err := r.exchangeLockedTimeout(0, 2, 1, readerReadyTimeout)
	status := readerUnavailable
	if err == nil && len(reply) == 1 {
		switch reply[0] {
		case 0x82:
			status = readerReady
		case 0x83:
			status = readerDegraded
		}
	}
	r.setStatus(status)
}

func (r *remote) readiness() readerStatus {
	if r.mu.TryLock() {
		defer r.mu.Unlock()
		if r.conn != nil {
			r.probeLocked()
		}
	}
	return r.healthStatus(time.Now())
}

func (r *remote) attach(conn net.Conn) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.conn != nil {
		r.conn.Close()
	}
	r.cached = nil
	r.conn = conn
	r.detailed = false
	r.progress = false
	r.setStatus(readerChecking)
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
			started := time.Now()
			conn, err := ln.Accept()
			if err != nil {
				log.Printf("reader stage=accept duration=%s error=%T", time.Since(started).Round(time.Millisecond), err)
				return
			}
			started = time.Now()
			if err = conn.SetDeadline(time.Now().Add(readerHandshakeTimeout)); err == nil {
				err = conn.(*tls.Conn).Handshake()
			}
			if err != nil {
				log.Printf("reader stage=handshake duration=%s error=%T", time.Since(started).Round(time.Millisecond), err)
				conn.Close()
				continue
			}
			if err = conn.SetDeadline(time.Time{}); err != nil {
				log.Printf("reader stage=handshake-clear-deadline duration=%s error=%T", time.Since(started).Round(time.Millisecond), err)
				conn.Close()
				continue
			}
			log.Printf("reader stage=handshake duration=%s error=<nil>", time.Since(started).Round(time.Millisecond))
			r.attach(conn)
		}
	}()
	return nil
}

func writeRequest(writer io.Writer, request []byte) error {
	for len(request) > 0 {
		n, err := writer.Write(request)
		if err != nil {
			return err
		}
		if n <= 0 {
			return io.ErrShortWrite
		}
		request = request[n:]
	}
	return nil
}

func (r *remote) disconnectLocked(conn net.Conn, stage string, started time.Time, err error) {
	log.Printf("reader stage=%s duration=%s error=%T", stage, time.Since(started).Round(time.Millisecond), err)
	conn.Close()
	if r.conn == conn {
		r.conn = nil
		r.cached = nil
		r.setStatus(readerUnavailable)
	}
}

func (r *remote) exchangeLocked(validity uint32, uid imap.UID, limit uint32) ([]byte, error) {
	return r.exchangeLockedTimeout(validity, uid, limit, readerRequestTimeout)
}

func (r *remote) exchangeLockedTimeout(validity uint32, uid imap.UID, limit uint32, timeout time.Duration) ([]byte, error) {
	c := r.conn
	if c == nil {
		return nil, stale
	}
	started := time.Now()
	if err := c.SetDeadline(time.Now().Add(timeout)); err != nil {
		r.disconnectLocked(c, "deadline", started, err)
		return nil, stale
	}
	var request [8]byte
	binary.BigEndian.PutUint32(request[:4], validity)
	binary.BigEndian.PutUint32(request[4:], uint32(uid))
	if err := writeRequest(c, request[:]); err != nil {
		r.disconnectLocked(c, "write", started, err)
		return nil, stale
	}
	var size uint32
	// Progress words are negotiated per connection and valid only inside
	// FETCH. They never extend the absolute RPC deadline.
	for {
		if err := binary.Read(c, binary.BigEndian, &size); err != nil {
			r.disconnectLocked(c, "read-header", started, err)
			return nil, stale
		}
		if !r.progress || validity == 0 || (size != 0x40000082 && size != 0x40000083) {
			break
		}
		if size == 0x40000082 {
			r.setStatus(readerReady)
		} else {
			r.setStatus(readerDegraded)
		}
	}
	// The high bit is reserved for negotiated metadata, never a MIME literal.
	detailed := size&0x80000000 != 0
	if detailed && r.detailed && validity != 0 {
		size &= 0x7fffffff
		limit = 4096
	}
	if size > limit {
		r.disconnectLocked(c, "read-limit", started, stale)
		return nil, stale
	}
	if size == 0 {
		return nil, stale
	}
	data := make([]byte, size)
	if _, err := io.ReadFull(c, data); err != nil {
		r.disconnectLocked(c, "read-payload", started, err)
		return nil, stale
	}
	if detailed {
		var detail failureDetails
		if json.Unmarshal(data, &detail) != nil || recoveryReasons[detail.Issue] == "" {
			return nil, stale
		}
		return nil, detail
	}
	return data, nil
}

func (r *remote) Index() (*index, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.indexLocked()
}

func (r *remote) indexLocked() (result *index, err error) {
	if r.conn == nil {
		return nil, stale
	}
	defer func() {
		if err != nil {
			r.setStatus(readerUnavailable)
		}
	}()
	// The committed snapshot survives reconnects; the active cache does not.
	snapshot := r.cached
	if snapshot == nil {
		snapshot = r.committed
	}
	var conditional imap.UID
	if snapshot != nil {
		conditional = 1
	}
	raw, err := r.exchangeLocked(0, conditional, 32<<20)
	if err == nil && conditional == 1 && len(raw) == 1 && raw[0] == 1 {
		r.cached = snapshot
		return snapshot, nil
	}
	r.cached = nil
	if err != nil {
		return nil, err
	}
	var idx index
	if json.Unmarshal(raw, &idx) != nil || idx.Version != 2 || idx.Validity == 0 || idx.Next == 0 {
		return nil, stale
	}
	var last imap.UID
	for _, m := range idx.Items {
		_, digestErr := hex.DecodeString(m.Digest)
		verified := m.State == "verified" && len(m.Digest) == 64 && digestErr == nil && m.Size > 0 && m.Size <= 64<<20
		unresolved := m.State == "unresolved" && m.Digest == "" && m.Size == 0
		if m.UID <= last || m.UID >= idx.Next || (!verified && !unresolved) || m.Folder == "" {
			return nil, stale
		}
		last = m.UID
	}
	if idx.FailureDetails && !r.detailed {
		ack, err := r.exchangeLocked(0, 4, 1)
		if err != nil || len(ack) != 1 || ack[0] != 0x82 {
			return nil, stale
		}
		r.detailed = true
	}
	if idx.HealthV1 && !r.progress {
		ack, err := r.exchangeLocked(0, 6, 1)
		if err != nil || len(ack) != 1 || ack[0] != 0x82 {
			return nil, stale
		}
		r.progress = true
	}
	idx.partition()
	if idx.Conditional {
		r.cached = &idx
		r.committed = &idx
	} else {
		r.committed = nil
	}
	return &idx, nil
}

// Short failure frames cannot overlap a digest followed by nonempty MIME.
// Only these locally defined descriptions may reach logs or the IMAP client.
var recoveryReasons = map[string]string{
	"UnsupportedStructure":   "Unsupported message format or MIME structure",
	"ProtectedContent":       "Protected content cannot be reconstructed safely",
	"MissingPart":            "A required message part or attachment is missing",
	"MissingFile":            "A required source file is missing",
	"InvalidData":            "Invalid message data",
	"LimitExceeded":          "Message exceeds a recovery limit",
	"IdentityMismatch":       "Message or attachment identity mismatch",
	"Ambiguous":              "Multiple possible message sources",
	"AmbiguousBlock":         "Multiple possible attachment blocks",
	"Inaccessible":           "Cannot read a source file",
	"NoSource":               "Message source is missing",
	"UnsafePath":             "Unsafe source path",
	"UnknownExpectation":     "Insufficient evidence to verify message completeness",
	"ReconstructionRequired": "Message reconstruction is disabled",
	"Changed":                "Source changed during recovery",
	"Discovery":              "Attachment lookup in progress",
	"Timeout":                "Reader timed out",
	"Recovering":             "Message recovery in progress",
	"Busy":                   "Reader busy",
	"Unavailable":            "Reader unavailable",
}

type failureDetails struct {
	Issue           string
	Blocked, Cached bool
	FailedAt        int64
	Sent, NextAt    *int64
	MessageId       string
	Attempts        int
}

func (e failureDetails) Error() string { return recoveryReasons[e.Issue] }

var moscow = time.FixedZone("MSK", 3*3600)

func failureTime(seconds *int64) string {
	if seconds == nil || *seconds < -62135596800 || *seconds > 253402289999 {
		return "unknown"
	}
	return time.Unix(*seconds, 0).In(moscow).Format(time.RFC3339)
}

func (e failureDetails) report(m item) error {
	sent := failureTime(e.Sent)
	next := failureTime(e.NextAt)
	if e.Blocked {
		next = "none"
	}
	log.Printf("reader stage=fetch uid=%d issue=%s cached=%t quarantined=%t failed_at=%s message_date=%s folder=%q message_id=%q attempts=%d next_retry=%s",
		m.UID, e.Issue, e.Cached, e.Blocked, failureTime(&e.FailedAt), sent, m.Folder, e.MessageId, e.Attempts, next)
	return recoveryFailure{m.UID, e.Issue, e.Blocked, sent}
}

type recoveryFailure struct {
	uid     imap.UID
	issue   string
	blocked bool
	sent    string
}

func (e recoveryFailure) Error() string { return recoveryReasons[e.issue] }

func (r *remote) Payload(validity uint32, m item) ([]byte, error) {
	r.mu.Lock()
	// Back-to-back short FETCH calls must not starve the periodic probe.
	if r.progress && r.conn != nil {
		if sample := r.status.Load(); sample == nil || time.Since(sample.at) >= healthInterval {
			r.probeLocked()
		}
	}
	limit := uint32(m.Size)
	if m.State == "unresolved" {
		limit = 64 << 20
	}
	frame, err := r.exchangeLocked(validity, m.UID, limit+sha256.Size)
	r.mu.Unlock()
	if detail, ok := err.(failureDetails); ok {
		return nil, detail.report(m)
	}
	if err != nil || len(frame) <= sha256.Size {
		if len(frame) > 1 && frame[0] >= 0xc1 && frame[0] <= 0xc4 {
			issue := string(frame[1:])
			if _, ok := recoveryReasons[issue]; ok {
				blocked := frame[0]&1 == 1
				log.Printf("reader stage=fetch uid=%d issue=%s cached=%t quarantined=%t", m.UID, issue, frame[0] >= 0xc3, blocked)
				return nil, recoveryFailure{uid: m.UID, issue: issue, blocked: blocked}
			}
		}
		return nil, stale
	}
	data := frame[sha256.Size:]
	sum := sha256.Sum256(data)
	if !bytes.Equal(sum[:], frame[:sha256.Size]) || (m.State != "unresolved" && (int64(len(data)) != m.Size || !strings.EqualFold(hex.EncodeToString(sum[:]), m.Digest))) {
		return nil, errors.New("source revision changed")
	}
	if m.resolved != nil {
		b := binding{digest: sum, size: int64(len(data))}
		if !m.resolved.CompareAndSwap(nil, &b) && *m.resolved.Load() != b {
			return nil, stale
		}
	}
	return data, nil
}
