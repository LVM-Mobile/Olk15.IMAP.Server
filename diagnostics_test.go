package main

import (
	"reflect"
	"strings"
	"testing"
)

func TestParseRetryCounters(t *testing.T) {
	tests := []struct {
		name    string
		raw     string
		want    map[string]uint64
		wantErr bool
	}{
		{"all keys", "active=0 verified=1 pending=2 deferred=3 quarantined=4 oldest_seconds=5 due=6 cache_hits=7 retries=8 recovered=9 failures=10",
			map[string]uint64{"active": 0, "verified": 1, "pending": 2, "deferred": 3, "quarantined": 4, "oldest_seconds": 5, "due": 6, "cache_hits": 7, "retries": 8, "recovered": 9, "failures": 10}, false},
		{"uint64 maximum", "cache_hits=18446744073709551615", map[string]uint64{"cache_hits": ^uint64(0)}, false},
		{"empty", "", nil, true},
		{"oversize", strings.Repeat("a", 1025), nil, true},
		{"overflow", "cache_hits=18446744073709551616", nil, true},
		{"unknown key", "unknown=1", nil, true},
		{"duplicate", "cache_hits=1 cache_hits=2", nil, true},
		{"double space", "cache_hits=1  due=2", nil, true},
		{"leading space", " cache_hits=1", nil, true},
		{"trailing space", "cache_hits=1 ", nil, true},
		{"missing separator", "cache_hits", nil, true},
		{"extra separator", "cache_hits=1=2", nil, true},
		{"empty value", "cache_hits=", nil, true},
		{"empty key", "=1", nil, true},
		{"signed value", "cache_hits=+1", nil, true},
		{"non-ASCII", "cache_hits=1é", nil, true},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got, err := parseRetryCounters(tt.raw)
			if (err != nil) != tt.wantErr {
				t.Fatalf("error = %v, wantErr %v", err, tt.wantErr)
			}
			if tt.wantErr && err != errInvalidRetryCounters {
				t.Fatalf("non-generic error: %v", err)
			}
			if !reflect.DeepEqual(got, tt.want) {
				t.Fatalf("got %v, want %v", got, tt.want)
			}
		})
	}
}
