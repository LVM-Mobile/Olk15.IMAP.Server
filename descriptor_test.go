package main

import (
	"crypto/sha256"
	"encoding/binary"
	"encoding/json"
	"io"
	"net"
	"testing"

	"github.com/emersion/go-imap/v2"
	"github.com/emersion/go-imap/v2/imapserver"
)

func scriptedReader(t *testing.T, data []byte, extra int) *remote {
	t.Helper()
	client, server := net.Pipe()
	t.Cleanup(func() { client.Close() })
	go func() {
		defer server.Close()
		var request [8]byte
		if _, err := io.ReadFull(server, request[:]); err != nil {
			return
		}
		binary.Write(server, binary.BigEndian, uint32(len(data)+extra))
		server.Write(data)
	}()
	return &remote{conn: client}
}

func TestDescriptorVersionAndEvidence(t *testing.T) {
	candidate := item{State: "unresolved", UID: 1, Folder: "test"}
	for _, test := range []struct {
		version int
		state   string
		size    int64
		want    bool
	}{
		{2, "unresolved", 0, true}, {1, "unresolved", 0, false}, {3, "unresolved", 0, false},
		{2, "unresolved", 50, false}, {2, "verified", 0, false}, {2, "unknown", 0, false},
	} {
		m := candidate
		m.State, m.Size = test.state, test.size
		raw, _ := json.Marshal(index{Version: test.version, Validity: 7, Next: 2, Items: []item{m}})
		if _, err := scriptedReader(t, raw, 0).Index(); (err == nil) != test.want {
			t.Fatalf("%+v: %v", test, err)
		}
	}
	body := []byte("Message-ID: <test>\r\n\r\nhello")
	sum := sha256.Sum256(body)
	frame := append(sum[:], body...)
	if got, err := scriptedReader(t, frame, 0).Payload(7, candidate); err != nil || string(got) != string(body) {
		t.Fatal(err)
	}
	if got, err := scriptedReader(t, frame, 1).Payload(7, candidate); err == nil || got != nil {
		t.Fatal("truncated literal accepted")
	}
	frame[0] ^= 1
	if got, err := scriptedReader(t, frame, 0).Payload(7, candidate); err == nil || got != nil {
		t.Fatal("digest mismatch accepted")
	}
}

type countReads struct{ n int }

func (*countReads) Index() (*index, error)                     { return nil, stale }
func (p *countReads) Payload(_ uint32, _ item) ([]byte, error) { p.n++; return []byte("abc"), nil }
func TestDeferredSizeSearch(t *testing.T) {
	p := new(countReads)
	s := session{data: p, view: &index{Items: []item{{UID: 1, State: "unresolved"}, {UID: 2, State: "verified", Size: 9}}}}
	c := imap.SearchCriteria{}
	if got, err := s.Search(imapserver.NumKindUID, &c, nil); err != nil || got.Count != 2 || p.n != 0 {
		t.Fatal(got, err, p.n)
	}
	c.Larger, c.Smaller = 2, 4
	if got, err := s.Search(imapserver.NumKindUID, &c, nil); err != nil || got.Count != 1 || p.n != 1 {
		t.Fatal(got, err, p.n)
	}
}

func TestConcurrentUnresolvedUID(t *testing.T) {
	idx := index{Validity: 7, Items: []item{{UID: 1, State: "unresolved", Folder: "test"}}}
	idx.partition()
	m := idx.folders["test"].Items[0]
	client, server := net.Pipe()
	defer client.Close()
	reader := remote{conn: client}
	go func() {
		defer server.Close()
		for _, body := range []string{"abc", "abc", "xyz"} {
			var req [8]byte
			if _, err := io.ReadFull(server, req[:]); err != nil {
				return
			}
			sum := sha256.Sum256([]byte(body))
			binary.Write(server, binary.BigEndian, uint32(len(body)+len(sum)))
			server.Write(append(sum[:], body...))
		}
	}()
	done := make(chan error, 2)
	for i := 0; i < 2; i++ {
		go func() { _, err := reader.Payload(7, m); done <- err }()
	}
	for i := 0; i < 2; i++ {
		if err := <-done; err != nil {
			t.Fatal(err)
		}
	}
	if got := m.metadata(); got.State != "verified" || got.Size != 3 {
		t.Fatal(got)
	}
	if data, err := reader.Payload(7, m); err == nil || data != nil {
		t.Fatal("replacement delivered to stale session")
	}
}

func TestRetryResponses(t *testing.T) {
	for _, test := range []struct {
		frame string
		code  imap.ResponseCode
		text  string
	}{
		{"\xc1UnsupportedStructure", "CANNOT", "UID 1: Unsupported message format or MIME structure (UnsupportedStructure)"},
		{"\xc3InvalidData", "CANNOT", "UID 1: Invalid message data (InvalidData)"},
		{"\xc2MissingPart", "UNAVAILABLE", "UID 1: A required message part or attachment is missing (MissingPart)"},
		{"\xc4MissingFile", "UNAVAILABLE", "UID 1: A required source file is missing (MissingFile)"},
		{"\xc2private\r\n", "UNAVAILABLE", unavailable.Text},
		{"", "UNAVAILABLE", unavailable.Text},
	} {
		reader := scriptedReader(t, []byte(test.frame), 0)
		data, err := reader.Payload(7, item{UID: 1, State: "unresolved"})
		got := fetchFailure(err)
		if data != nil || err == nil || got.Code != test.code || got.Text != test.text {
			t.Fatalf("unexpected failure for %x: %v", test.frame, got)
		}
	}
}

func TestRetryStats(t *testing.T) {
	for _, test := range []struct{ data, want string }{
		{"active=12 due=2", "active=12 due=2"}, {"subject=private", ""}, {"active=1\nuid=22", ""},
	} {
		if got := scriptedReader(t, []byte(test.data), 0).retryStats(); got != test.want {
			t.Fatal("unexpected stats")
		}
	}
}

func TestDetailedFailureFrames(t *testing.T) {
	for _, test := range []struct {
		data string
		want string
	}{
		{`{"Issue":"MissingPart","Sent":1546304523,"Attempts":2}`, "UID 1: A required message part or attachment is missing (MissingPart) sent=2019-01-01T04:02:03+03:00"},
		{`{"Issue":"InvalidData","Sent":null}`, "UID 1: Invalid message data (InvalidData)"},
		{`{"Issue":"InvalidData","Sent":9223372036854775807}`, "UID 1: Invalid message data (InvalidData)"},
		{`{"Issue":"private"}`, unavailable.Text},
	} {
		reader := scriptedReader(t, []byte(test.data), 1<<31)
		reader.detailed = true
		data, err := reader.Payload(7, item{UID: 1, State: "unresolved"})
		if data != nil || err == nil || fetchFailure(err).Text != test.want {
			t.Fatalf("unexpected response: %v", fetchFailure(err))
		}
	}
}
