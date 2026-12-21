package main

import (
	"bufio"
	"bytes"
	"crypto/sha256"
	"crypto/subtle"
	"fmt"
	"log"
	"sort"
	"strings"
	"time"

	"github.com/emersion/go-imap/v2"
	"github.com/emersion/go-imap/v2/imapserver"
	"github.com/emersion/go-message/textproto"
)

type session struct {
	data       provider
	view       *index
	credential []byte
	username   string
}

func reject(text string) error                                               { return &imap.Error{Type: imap.StatusResponseTypeNo, Text: text} }
func denied() error                                                          { return reject("Read-only mailbox") }
func (*session) Close() error                                                { return nil }
func (s *session) Unselect() error                                           { s.view = nil; return nil }
func (*session) Poll(*imapserver.UpdateWriter, bool) error                   { return nil }
func (*session) Idle(_ *imapserver.UpdateWriter, stop <-chan struct{}) error { <-stop; return nil }
func (*session) Create(string, *imap.CreateOptions) error                    { return denied() }
func (*session) Delete(string) error                                         { return denied() }
func (*session) Rename(string, string, *imap.RenameOptions) error            { return denied() }
func (*session) Subscribe(string) error                                      { return denied() }
func (*session) Unsubscribe(string) error                                    { return denied() }
func (*session) Append(string, imap.LiteralReader, *imap.AppendOptions) (*imap.AppendData, error) {
	return nil, denied()
}
func (*session) Copy(imap.NumSet, string) (*imap.CopyData, error) { return nil, denied() }
func (*session) Store(*imapserver.FetchWriter, imap.NumSet, *imap.StoreFlags, *imap.StoreOptions) error {
	return denied()
}
func (*session) Expunge(*imapserver.ExpungeWriter, *imap.UIDSet) error { return denied() }

func (s *session) Login(name, password string) error {
	hash := sha256.Sum256([]byte(password))
	ok := subtle.ConstantTimeCompare(hash[:], s.credential) == 1 && name == s.username
	if _, demo := s.data.(fixtureSource); demo {
		switch {
		case ok:
			log.Print("demo: authentication accepted")
		case name != s.username:
			log.Print("demo: authentication denied (unexpected user)")
		default:
			log.Print("demo: authentication denied (password mismatch)")
		}
	}
	if !ok {
		return imapserver.ErrAuthFailed
	}
	return nil
}

func (s *session) List(w *imapserver.ListWriter, ref string, patterns []string, _ *imap.ListOptions) error {
	idx, err := s.data.Index()
	if err != nil {
		return unavailable
	}
	for _, p := range patterns {
		if p == "" {
			return w.WriteList(&imap.ListData{Delim: '/', Attrs: []imap.MailboxAttr{imap.MailboxAttrNoSelect}})
		}
	}
	for _, name := range idx.names {
		for _, p := range patterns {
			if imapserver.MatchList(name, '/', ref, p) {
				if err := w.WriteList(&imap.ListData{Mailbox: name, Delim: '/'}); err != nil {
					return err
				}
				break
			}
		}
	}
	return nil
}

func (s *session) mailbox(name string) (*index, error) {
	idx, err := s.data.Index()
	if err != nil {
		return nil, unavailable
	}
	if strings.EqualFold(name, "INBOX") {
		name = "INBOX"
	}
	box := idx.folders[name]
	if box == nil {
		return nil, reject("Unknown mailbox")
	}
	return box, nil
}

func (s *session) Select(name string, _ *imap.SelectOptions) (*imap.SelectData, error) {
	box, err := s.mailbox(name)
	if err != nil {
		return nil, err
	}
	s.view = box
	return &imap.SelectData{NumMessages: uint32(len(box.Items)), UIDNext: box.Next, UIDValidity: box.Validity, ReadOnly: true}, nil
}

func (s *session) Status(name string, _ *imap.StatusOptions) (*imap.StatusData, error) {
	box, err := s.mailbox(name)
	if err != nil {
		return nil, err
	}
	n, zero := uint32(len(box.Items)), uint32(0)
	return &imap.StatusData{Mailbox: name, NumMessages: &n, NumUnseen: &n, NumRecent: &zero, UIDNext: box.Next, UIDValidity: box.Validity}, nil
}

func inDates(epoch int64, since, before time.Time) bool {
	d := time.Unix(epoch, 0).UTC()
	return !d.Before(since) && (before.IsZero() || d.Before(before))
}

func (s *session) Search(kind imapserver.NumKind, c *imap.SearchCriteria, _ *imap.SearchOptions) (*imap.SearchData, error) {
	if len(c.Header)+len(c.Body)+len(c.Text)+len(c.Or)+len(c.Not)+len(c.Flag) > 0 || c.ModSeq != nil {
		return nil, reject("Unsupported search")
	}
	var seq imap.SeqSet
	var uids imap.UIDSet
	result := &imap.SearchData{}
	ranges := []span{{0, len(s.view.Items)}}
	for _, set := range c.SeqNum {
		ranges = intersect(ranges, s.view.spans(set))
	}
	for _, set := range c.UID {
		ranges = intersect(ranges, s.view.spans(set))
	}
	for _, r := range ranges {
		for i := r.lo; i < r.hi; i++ {
			m := s.view.Items[i].metadata()
			if !inDates(m.Arrived, c.Since, c.Before) || !inDates(m.Sent, c.SentSince, c.SentBefore) {
				continue
			}
			if m.State == "unresolved" && (c.Larger != 0 || c.Smaller != 0) {
				select {
				case payloadSlot <- struct{}{}:
					data, err := s.data.Payload(s.view.Validity, m)
					<-payloadSlot
					if err != nil {
						return nil, fetchFailure(err)
					}
					m.Size = int64(len(data))
				default:
					return nil, unavailable
				}
			}
			found := (c.Larger == 0 || m.Size > c.Larger) && (c.Smaller == 0 || m.Size < c.Smaller)
			if !found {
				continue
			}
			seq.AddNum(uint32(i + 1))
			uids.AddNum(m.UID)
			result.Count++
			result.Max = uint32(i + 1)
			if kind == imapserver.NumKindUID {
				result.Max = uint32(m.UID)
			}
			if result.Min == 0 {
				result.Min = result.Max
			}
		}
	}
	result.All = seq
	if kind == imapserver.NumKindUID {
		result.All = uids
	}
	return result, nil
}

// Limit simultaneous large responses across all sessions.
var payloadSlot = make(chan struct{}, 1)

// spans resolves wildcards before sorting. Overlapping ranges must emit each
// sequence number only once, even for reversed or sparse UID sets.
type span struct{ lo, hi int } // zero-based, half-open

// Intersect sorted, disjoint ranges for AND-ed UID and sequence constraints.
func intersect(a, b []span) []span {
	var out []span
	for len(a) > 0 && len(b) > 0 {
		lo, hi := max(a[0].lo, b[0].lo), min(a[0].hi, b[0].hi)
		if lo < hi {
			out = append(out, span{lo, hi})
		}
		if a[0].hi < b[0].hi {
			a = a[1:]
		} else {
			b = b[1:]
		}
	}
	return out
}

func (idx *index) spans(set imap.NumSet) []span {
	n := len(idx.Items)
	if n == 0 {
		return nil
	}
	var spans []span
	add := func(a, b uint32, uid bool) {
		max := uint32(n)
		if uid {
			max = uint32(idx.Items[n-1].UID)
		}
		if a == 0 {
			a = max
		}
		if b == 0 {
			b = max
		}
		if b < a {
			a, b = b, a
		}
		if a > max {
			return
		}
		lo, hi := int(a-1), int(min(b, max))
		if uid {
			lo = sort.Search(n, func(i int) bool { return uint32(idx.Items[i].UID) >= a })
			hi = sort.Search(n, func(i int) bool { return uint32(idx.Items[i].UID) > b })
		}
		if lo < hi {
			spans = append(spans, span{lo, hi})
		}
	}
	switch v := set.(type) {
	case imap.SeqSet:
		for _, r := range v {
			add(r.Start, r.Stop, false)
		}
	case imap.UIDSet:
		for _, r := range v {
			add(uint32(r.Start), uint32(r.Stop), true)
		}
	}
	if len(spans) < 2 {
		return spans
	}
	sort.Slice(spans, func(i, j int) bool { return spans[i].lo < spans[j].lo })
	out := spans[:1]
	for _, r := range spans[1:] {
		prev := &out[len(out)-1]
		if r.lo <= prev.hi {
			prev.hi = max(prev.hi, r.hi)
		} else {
			out = append(out, r)
		}
	}
	return out
}

var unavailable = &imap.Error{Type: imap.StatusResponseTypeNo, Code: "UNAVAILABLE", Text: "Source changed or unavailable, retry"}

func fetchFailure(err error) *imap.Error {
	reason, ok := err.(recoveryFailure)
	if !ok {
		return unavailable
	}
	response := *unavailable
	if reason.blocked {
		response.Code = "CANNOT"
	}
	response.Text = fmt.Sprintf("UID %d: %s (%s)", reason.uid, reason.Error(), reason.issue)
	if reason.sent != "" && reason.sent != "unknown" {
		response.Text += " sent=" + reason.sent
	}
	return &response
}

func (s *session) Fetch(w *imapserver.FetchWriter, set imap.NumSet, o *imap.FetchOptions) error {
	var failed *imap.Error
	for _, r := range s.view.spans(set) {
		for i := r.lo; i < r.hi; i++ {
			if err := s.fetchOne(w, uint32(i+1), s.view.Items[i].metadata(), o); err != nil {
				if failure, ok := err.(*imap.Error); ok && (failure.Code == "UNAVAILABLE" || failure.Code == "CANNOT") {
					if failed == nil || failed.Code != "UNAVAILABLE" && failure.Code == "UNAVAILABLE" {
						failed = failure
					}
					continue
				}
				return err
			}
		}
	}
	if failed != nil {
		return failed
	}
	return nil
}

func (s *session) fetchOne(w *imapserver.FetchWriter, seq uint32, m item, o *imap.FetchOptions) error {
	var data []byte
	var envelope *imap.Envelope
	if (o.RFC822Size && m.State == "unresolved") || o.Envelope || o.BodyStructure != nil || len(o.BodySection) > 0 {
		select {
		case payloadSlot <- struct{}{}:
			defer func() { <-payloadSlot }()
		default:
			return unavailable
		}
		var err error
		data, err = s.data.Payload(s.view.Validity, m)
		if err != nil {
			return fetchFailure(err)
		}
		m.Size = int64(len(data))
		if o.Envelope {
			header, err := textproto.ReadHeader(bufio.NewReader(bytes.NewReader(data)))
			if err != nil {
				return reject("Invalid source")
			}
			envelope = imapserver.ExtractEnvelope(header)
		}
	}
	response := w.CreateMessage(seq)
	response.WriteUID(m.UID)
	if o.Flags {
		response.WriteFlags(nil)
	}
	if o.InternalDate {
		response.WriteInternalDate(time.Unix(m.Arrived, 0).UTC())
	}
	if o.RFC822Size {
		response.WriteRFC822Size(m.Size)
	}
	if o.Envelope {
		response.WriteEnvelope(envelope)
	}
	if o.BodyStructure != nil {
		response.WriteBodyStructure(imapserver.ExtractBodyStructure(bytes.NewReader(data)))
	}
	for _, part := range o.BodySection {
		payload := data
		if len(part.Part) != 0 || part.Specifier != "" || part.Partial != nil {
			payload = imapserver.ExtractBodySection(bytes.NewReader(data), part)
		}
		literal := response.WriteBodySection(part, int64(len(payload)))
		_, err := literal.Write(payload)
		closeErr := literal.Close()
		if err != nil {
			return err
		}
		if closeErr != nil {
			return closeErr
		}
	}
	return response.Close()
}

func (*session) Namespace() (*imap.NamespaceData, error) {
	return &imap.NamespaceData{Personal: []imap.NamespaceDescriptor{{Delim: '/'}}}, nil
}
