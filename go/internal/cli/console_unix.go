// SPDX-License-Identifier: Apache-2.0

//go:build !windows

package cli

import (
	"os"

	"golang.org/x/sys/unix"
)

// isTTY reports whether f is a terminal: the window-size ioctl succeeds on a terminal alone (a
// pty with no size set reports zero columns, and still succeeds).
func isTTY(f *os.File) bool {
	_, err := unix.IoctlGetWinsize(int(f.Fd()), unix.TIOCGWINSZ)
	return err == nil
}

// ttySize asks the terminal for its size with TIOCGWINSZ; zeroes when f is not
// a terminal. Rows matter as well as columns: a chart that redraws in place
// with cursor-up cannot address a block taller than the screen, because the
// cursor clamps at the top and the first lines are stranded.
func ttySize(f *os.File) (cols, rows int) {
	ws, err := unix.IoctlGetWinsize(int(f.Fd()), unix.TIOCGWINSZ)
	if err != nil {
		return 0, 0
	}
	return int(ws.Col), int(ws.Row)
}

// EnableConsole has nothing to do here: a Unix terminal always reads escape sequences.
func EnableConsole(...*os.File) (restore func()) { return func() {} }
