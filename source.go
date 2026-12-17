package main

import (
	"bytes"
	"crypto/sha256"
	"errors"
	"io"
	"os"
	"time"
)

type fixtureSource struct {
	path   string
	digest [32]byte
}

var stale = errors.New("unavailable source revision")

// This adapter is intentionally limited to the generated test block. A live
// profile requires the Mac reader's ownership and attachment checks.
func (s fixtureSource) Read() ([]byte, error) {
	f, err := os.Open(s.path)
	if err != nil {
		return nil, stale
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil || !info.Mode().IsRegular() || info.Size() <= 40 || info.Size() > 1<<20 {
		return nil, stale
	}
	data, err := io.ReadAll(io.LimitReader(f, info.Size()+1))
	if err != nil || int64(len(data)) != info.Size() || sha256.Sum256(data) != s.digest || !bytes.Equal(data[32:36], []byte("crSM")) {
		return nil, stale
	}
	return data[40:], nil
}

var fixtureDate = time.Date(2025, 1, 1, 0, 0, 0, 0, time.UTC)
