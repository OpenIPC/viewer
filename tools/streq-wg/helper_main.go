//go:build !cgo

package main

import "os"

func main() {
	serveHelper(os.Stdin, os.Stdout)
}
