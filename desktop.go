package main

import (
	"io"
	"log"
	"net"
	"os"
	"path"
	"strconv"
	"strings"
	"time"
	"unicode"
)

const privateReader = "127.0.0.1:19994"

func desktopSettings() string {
	root := os.Getenv("OLK15_PROFILE_ROOT")
	if !path.IsAbs(root) || path.Clean(root) == "/" || strings.IndexFunc(root, unicode.IsControl) >= 0 {
		log.Fatal("Set OLK15_PROFILE_ROOT to the absolute Mac profile Data directory")
	}
	if value := os.Getenv("OLK15_ACCOUNT_ID"); value != "" {
		id, err := strconv.ParseInt(value, 10, 64)
		if err != nil || id < 1 || strconv.FormatInt(id, 10) != value {
			log.Fatal("OLK15_ACCOUNT_ID must be a positive integer")
		}
	}
	if v := os.Getenv("OLK15_RECONSTRUCT"); v != "true" && v != "false" {
		log.Fatal("OLK15_RECONSTRUCT must be true or false")
	}
	name := os.Getenv("OLK15_USERNAME")
	if name == "" || strings.TrimSpace(name) != name || strings.IndexFunc(name, unicode.IsControl) >= 0 {
		log.Fatal("Invalid OLK15_USERNAME")
	}
	return name
}

func relay() {
	conn, err := net.DialTimeout("tcp", privateReader, 5*time.Second)
	if err != nil {
		log.Fatal("Reader channel unavailable")
	}
	defer conn.Close()
	done := make(chan struct{}, 2)
	copyStream := func(dst io.Writer, src io.Reader) {
		io.Copy(dst, src)
		done <- struct{}{}
	}
	go copyStream(conn, os.Stdin)
	go copyStream(os.Stdout, conn)
	<-done
}
