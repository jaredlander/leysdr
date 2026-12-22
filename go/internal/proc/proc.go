// SPDX-License-Identifier: Apache-2.0

// Package proc does to another process what ley and its tools need and Unix and Windows spell
// differently: whether it is alive, whether it is leylined, asking it to stop, and starting one
// that outlives the terminal it was started from.
package proc

import (
	"fmt"
	"strings"
)

// DaemonName is the daemon's program name, without the .exe it has on Windows.
const DaemonName = "leylined"

// StopEventName is the named event a leylined on Windows waits on for the request SIGTERM makes
// elsewhere (engine/Sources/LeylineServer/StopRequests.swift creates it; docs/design/windows.md,
// "Stopping the daemon"). Local\ keeps it inside the person's own login session.
func StopEventName(pid int) string { return fmt.Sprintf(`Local\leylined-stop-%d`, pid) }

// isDaemonProgram reports whether path names the daemon's program: the full path `ps` prints on
// macOS, the bare name Linux gives, or a Windows image path, in either slash.
func isDaemonProgram(path string) bool {
	path = strings.TrimSpace(path)
	if i := strings.LastIndexAny(path, `/\`); i >= 0 {
		path = path[i+1:]
	}
	return path == DaemonName || strings.EqualFold(path, DaemonName+".exe")
}
