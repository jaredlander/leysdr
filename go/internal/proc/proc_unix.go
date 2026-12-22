// SPDX-License-Identifier: Apache-2.0

//go:build !windows

package proc

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
)

// ExeSuffix ends an executable's file name.
const ExeSuffix = ""

// Alive reports whether pid names a process, a zombie included.
func Alive(pid int) bool { return pid > 0 && syscall.Kill(pid, 0) == nil }

// Terminate asks pid to exit, with SIGTERM.
func Terminate(pid int) error { return syscall.Kill(pid, syscall.SIGTERM) }

// StopContext returns a context that ends when this process is asked to stop: an interrupt, or the
// SIGTERM Terminate sends. A stand-in for leylined listens the way it does.
func StopContext(parent context.Context) (context.Context, context.CancelFunc) {
	return signal.NotifyContext(parent, os.Interrupt, syscall.SIGTERM)
}

// Kill ends pid at once.
func Kill(pid int) error { return syscall.Kill(pid, syscall.SIGKILL) }

// Detach makes cmd outlive this process and its terminal, by starting it in a session of its own.
func Detach(cmd *exec.Cmd) { cmd.SysProcAttr = &syscall.SysProcAttr{Setsid: true} }

// IsDaemon reports whether pid is running leylined.
func IsDaemon(ctx context.Context, pid int) bool {
	out, err := exec.CommandContext(ctx, "ps", "-o", "comm=", "-p", strconv.Itoa(pid)).Output()
	return err == nil && isDaemonProgram(string(out))
}

// InspectHint is a command that shows a person what pid is.
func InspectHint(pid int) string { return fmt.Sprintf("ps -p %d", pid) }

// IsZombie reports whether pid is an exited process waiting to be reaped
// (state Z on both macOS and Linux). /proc answers on Linux without a
// fork; macOS has no /proc, so there it asks ps, as IsDaemon does.
func IsZombie(ctx context.Context, pid int) bool {
	if b, err := os.ReadFile(fmt.Sprintf("/proc/%d/stat", pid)); err == nil {
		// "<pid> (<comm>) <state> ...", and comm may hold spaces or a ")".
		if i := strings.LastIndex(string(b), ")"); i >= 0 {
			return strings.HasPrefix(strings.TrimLeft(string(b)[i+1:], " "), "Z")
		}
		return false
	}
	out, err := exec.CommandContext(ctx, "ps", "-o", "state=", "-p", strconv.Itoa(pid)).Output()
	if err != nil {
		return false
	}
	st := strings.TrimSpace(string(out))
	return st != "" && st[0] == 'Z'
}
