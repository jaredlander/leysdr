// SPDX-License-Identifier: Apache-2.0

package cli

import (
	"os"

	"golang.org/x/sys/windows"
)

// isTTY reports whether f is a console: only a console has a mode. NUL is a character device too,
// and has none.
func isTTY(f *os.File) bool {
	var mode uint32
	return windows.GetConsoleMode(windows.Handle(f.Fd()), &mode) == nil
}

// ttySize is the size of the console's window, not of its scrollback buffer, which is thousands
// of rows; zeroes when f is not a console.
func ttySize(f *os.File) (cols, rows int) {
	var info windows.ConsoleScreenBufferInfo
	if err := windows.GetConsoleScreenBufferInfo(windows.Handle(f.Fd()), &info); err != nil {
		return 0, 0
	}
	return int(info.Window.Right-info.Window.Left) + 1, int(info.Window.Bottom-info.Window.Top) + 1
}

// EnableConsole has each console among files act on escape sequences, which the older console
// window prints as text until it is asked not to. restore puts the modes back.
func EnableConsole(files ...*os.File) (restore func()) {
	var undo []func()
	for _, f := range files {
		h := windows.Handle(f.Fd())
		var mode uint32
		if windows.GetConsoleMode(h, &mode) != nil {
			continue
		}
		if windows.SetConsoleMode(h, mode|windows.ENABLE_PROCESSED_OUTPUT|windows.ENABLE_VIRTUAL_TERMINAL_PROCESSING) == nil {
			undo = append(undo, func() { _ = windows.SetConsoleMode(h, mode) })
		}
	}
	return func() {
		for _, f := range undo {
			f()
		}
	}
}

// cbreak turns off line buffering and echo on the console at fd and keeps Ctrl-C a signal, as
// the Unix one does. restore puts the console back as it was.
func cbreak(fd int) (restore func(), err error) {
	return clearInputMode(fd, windows.ENABLE_LINE_INPUT|windows.ENABLE_ECHO_INPUT)
}

// noEcho turns off echo on the console at fd and keeps line editing, so a key pasted at a prompt
// is read a line at a time and never shown. restore puts the console back.
func noEcho(fd int) (restore func(), err error) {
	return clearInputMode(fd, windows.ENABLE_ECHO_INPUT)
}

func clearInputMode(fd int, bits uint32) (restore func(), err error) {
	h := windows.Handle(fd)
	var old uint32
	if err := windows.GetConsoleMode(h, &old); err != nil {
		return nil, err
	}
	if err := windows.SetConsoleMode(h, old&^bits); err != nil {
		return nil, err
	}
	return func() { _ = windows.SetConsoleMode(h, old) }, nil
}
