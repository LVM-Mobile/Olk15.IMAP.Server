package main

import (
	"encoding/binary"
	"encoding/json"
	"io"
	"net"
	"strings"
	"testing"

	"github.com/emersion/go-imap/v2"
	"github.com/emersion/go-imap/v2/imapserver"
)

func TestSpansMatchScan(t *testing.T) {
	idx := index{Items: []item{{UID: 2}, {UID: 9}, {UID: 17}, {UID: 37}}}
	ends := []uint32{0, 1, 2, 3, 4, 5, 8, 9, 10, 37, 38, ^uint32(0)}
	for _, a := range ends {
		for _, b := range ends {
			for _, set := range []imap.NumSet{
				imap.SeqSet{{Start: a, Stop: b}, {Start: 4, Stop: 3}},
				imap.UIDSet{{Start: imap.UID(a), Stop: imap.UID(b)}, {Start: 17, Stop: 9}},
				imap.UIDSet{{Start: imap.UID(a), Stop: imap.UID(b)}},
			} {
				hits := make([]bool, len(idx.Items))
				for _, r := range idx.spans(set) {
					for i := r.lo; i < r.hi; i++ {
						if hits[i] {
							t.Fatal("duplicate sequence")
						}
						hits[i] = true
					}
				}
				for i, ok := range hits {
					if ok != idx.match(set, i) {
						t.Fatalf("set %v sequence %d", set, i+1)
					}
				}
				if len((&index{}).spans(set)) != 0 {
					t.Fatal("empty folder")
				}
			}
		}
	}
}

func TestConditionalIndexAndStaleConnection(t *testing.T) {
	a, b := net.Pipe()
	defer a.Close()
	r := remote{conn: a}
	frame := func(uid imap.UID) []byte {
		data, _ := json.Marshal(index{Version: 2, Validity: 7, Next: uid + 1, Conditional: true, Items: []item{
			{State: "verified", UID: uid, Digest: strings.Repeat("a", 64), Size: 1, Folder: "test"},
		}})
		return data
	}
	go func() {
		defer b.Close()
		for i, data := range [][]byte{frame(2), {1}, frame(4), {1}} {
			var req [8]byte
			if _, err := io.ReadFull(b, req[:]); err != nil {
				return
			}
			if binary.BigEndian.Uint64(req[:]) != uint64(min(i, 1)) {
				t.Error("wrong conditional request")
				return
			}
			binary.Write(b, binary.BigEndian, uint32(len(data)))
			b.Write(data)
		}
	}()
	x, err := r.Index()
	if err != nil || len(x.names) != 2 || x.names[0] != "INBOX" {
		t.Fatal("initial")
	}
	if y, err := r.Index(); err != nil || x != y {
		t.Fatal("index was not shared")
	}
	z, err := r.Index()
	if err != nil || z == x || z.folders["test"].Items[0].UID != 4 || x.folders["test"].Items[0].UID != 2 {
		t.Fatal("snapshot changed")
	}
	if _, err = r.Index(); err != nil {
		t.Fatal(err)
	}
	if _, err = r.Index(); err == nil || r.cached != nil {
		t.Fatal("disconnected reader reused")
	}
}

func BenchmarkSingleUID(b *testing.B) {
	idx := index{Items: make([]item, 80000)}
	for i := range idx.Items {
		idx.Items[i].UID = imap.UID(2*i + 1)
	}
	set := imap.UIDSetNum(137001)
	b.Run("scan", func(b *testing.B) {
		for b.Loop() {
			n := 0
			for i := range idx.Items {
				if idx.match(set, i) {
					n++
				}
			}
			if n != 1 {
				b.Fatal(n)
			}
		}
	})
	b.Run("binary", func(b *testing.B) {
		for b.Loop() {
			if r := idx.spans(set); len(r) != 1 || r[0].lo != 68500 {
				b.Fatal(r)
			}
		}
	})
}

// Linear reference implementation for equivalence tests and benchmarks.
func within(n, start, end, max uint32) bool {
	if start == 0 {
		start = max
	}
	if end == 0 {
		end = max
	}
	return (start <= n && n <= end) || (end <= n && n <= start)
}

func (idx *index) match(set imap.NumSet, i int) bool {
	switch v := set.(type) {
	case imap.SeqSet:
		for _, r := range v {
			if within(uint32(i+1), r.Start, r.Stop, uint32(len(idx.Items))) {
				return true
			}
		}
	case imap.UIDSet:
		last := idx.Items[len(idx.Items)-1].UID
		for _, r := range v {
			if within(uint32(idx.Items[i].UID), uint32(r.Start), uint32(r.Stop), uint32(last)) {
				return true
			}
		}
	}
	return false
}

func TestSearchIntersection(t *testing.T) {
	s := session{view: &index{Items: []item{{UID: 2}, {UID: 9}, {UID: 17}, {UID: 37}}}}
	c := imap.SearchCriteria{
		SeqNum: []imap.SeqSet{{{Start: 2, Stop: 0}}},
		UID:    []imap.UIDSet{{{Start: 37, Stop: 2}}, {{Start: 2, Stop: 17}}},
	}
	got, err := s.Search(imapserver.NumKindUID, &c, nil)
	if err != nil || got.Count != 2 || got.Min != 9 || got.Max != 17 {
		t.Fatal(got, err)
	}
}
