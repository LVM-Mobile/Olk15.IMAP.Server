package main

import (
	"encoding/json"
	"errors"
	"strconv"
	"strings"
	"time"
)

const unavailableJSON = `{"version":1,"state":"reader-unavailable","counters":null}`

var errInvalidRetryCounters = errors.New("invalid retry counters")

func parseRetryCounters(raw string) (map[string]uint64, error) {
	if len(raw) == 0 || len(raw) > 1024 {
		return nil, errInvalidRetryCounters
	}
	for i := range len(raw) {
		if raw[i] > 0x7f {
			return nil, errInvalidRetryCounters
		}
	}

	counters := make(map[string]uint64, 16)
	for _, field := range strings.Split(raw, " ") {
		key, value, ok := strings.Cut(field, "=")
		if !ok || key == "" || value == "" || strings.Contains(value, "=") {
			return nil, errInvalidRetryCounters
		}
		switch key {
		case "active", "verified", "pending", "deferred", "quarantined",
			"oldest_seconds", "due", "cache_hits", "retries", "recovered", "failures",
			"draining", "recovering", "generation", "validation_age_seconds", "degraded":
		default:
			return nil, errInvalidRetryCounters
		}
		if _, exists := counters[key]; exists {
			return nil, errInvalidRetryCounters
		}
		for i := range len(value) {
			if value[i] < '0' || value[i] > '9' {
				return nil, errInvalidRetryCounters
			}
		}
		n, err := strconv.ParseUint(value, 10, 64)
		if err != nil {
			return nil, errInvalidRetryCounters
		}
		counters[key] = n
	}
	return counters, nil
}

func (r *remote) diagnostics() ([]byte, bool) {
	status := r.healthStatus(time.Now())
	var counters map[string]uint64
	if r.mu.TryLock() {
		defer r.mu.Unlock()
		if r.conn != nil {
			raw, err := r.exchangeLockedTimeout(0, 5, 1024, readerReadyTimeout)
			if err == nil {
				parsed, parseErr := parseRetryCounters(string(raw))
				state, hasState := parsed["degraded"]
				_, hasAge := parsed["validation_age_seconds"]
				if parseErr == nil && parsed["generation"] > 0 && hasState && state <= 1 && hasAge {
					counters = parsed
					status = readerReady
					if state == 1 {
						status = readerDegraded
					}
					r.setStatus(status)
				}
			}
		}
		status = r.healthStatus(time.Now())
	}
	out, err := json.Marshal(struct {
		Version  int               `json:"version"`
		State    string            `json:"state"`
		Counters map[string]uint64 `json:"counters"`
	}{1, status.String(), counters})
	if err != nil || len(out) >= 1024 {
		return []byte(unavailableJSON), false
	}
	return out, counters != nil && status == readerReady
}
