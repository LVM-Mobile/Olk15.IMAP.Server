package main

import (
	"crypto/sha256"
	"os"
	"path/filepath"
	"testing"

	"github.com/emersion/go-imap/v2"
	"github.com/emersion/go-imap/v2/imapserver"
)

func TestNoStalePayload(t *testing.T) {
	path := filepath.Join(t.TempDir(), "fixture")
	buf := make([]byte, 44)
	copy(buf[32:], "crSM")
	copy(buf[40:], "test")
	write := func() {
		if err := os.WriteFile(path, buf, 0600); err != nil {
			t.Fatal(err)
		}
	}
	write()
	src := fixtureSource{path, sha256.Sum256(buf)}
	if b, err := src.Read(); err != nil || string(b) != "test" {
		t.Fatal("missing initial source")
	}
	buf[43] = 'X'
	write()
	if b, err := src.Read(); err == nil || b != nil {
		t.Fatal("accepted revised source")
	}
	if err := os.Remove(path); err != nil {
		t.Fatal(err)
	}
	if b, err := src.Read(); err == nil || b != nil {
		t.Fatal("served missing source")
	}
}

func TestFixtureSearch(t *testing.T) {
	s := session{view: &index{Items: []item{{UID: 1, Arrived: fixtureDate.Unix(), Sent: fixtureDate.Unix()}}}}
	for _, test := range []struct {
		c     imap.SearchCriteria
		count uint32
	}{
		{imap.SearchCriteria{}, 1},
		{imap.SearchCriteria{Since: fixtureDate.AddDate(0, 0, 1)}, 0},
		{imap.SearchCriteria{UID: []imap.UIDSet{imap.UIDSetNum(2)}}, 0},
		{imap.SearchCriteria{Before: fixtureDate}, 0},
	} {
		got, err := s.Search(imapserver.NumKindUID, &test.c, nil)
		if err != nil || got.Count != test.count {
			t.Fatal("incorrect UID search")
		}
	}
}

func TestUIDGapsAndWildcard(t *testing.T) {
	view := index{Validity: 7, Next: 44, Items: []item{{UID: 2}, {UID: 9}, {UID: 37}}}
	sets := []struct {
		set  imap.NumSet
		want [3]bool
	}{
		{imap.UIDSet{{Start: 9, Stop: 0}}, [3]bool{false, true, true}},
		{imap.UIDSet{{Start: 38, Stop: 0}}, [3]bool{false, false, true}},
		{imap.SeqSet{{Start: 2, Stop: 2}}, [3]bool{false, true, false}},
		{imap.UIDSetNum(3, 8, 36), [3]bool{}},
	}
	for _, test := range sets {
		for i := range view.Items {
			if view.match(test.set, i) != test.want[i] {
				t.Fatalf("set %s index %d", test.set.String(), i)
			}
		}
	}
}
