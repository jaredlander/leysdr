// SPDX-License-Identifier: Apache-2.0

package proc

import (
	"context"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"os/signal"
	"syscall"

	"golang.org/x/sys/windows"
)

// ExeSuffix ends an executable's file name.
const ExeSuffix = ".exe"

// stillActive is the exit code GetExitCodeProcess gives for a process that has not exited.
const stillActive = 259

// Alive reports whether pid names a running process. An exited process keeps its pid while
// anybody holds a handle to it, so opening it is not enough: the exit code says.
func Alive(pid int) bool {
	if pid <= 0 {
		return false
	}
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(pid))
	if err != nil {
		// Someone else's process refuses to be opened, and exists.
		return errors.Is(err, windows.ERROR_ACCESS_DENIED)
	}
	defer func() { _ = windows.CloseHandle(h) }()
	var code uint32
	return windows.GetExitCodeProcess(h, &code) == nil && code == stillActive
}

// Terminate asks the leylined at pid to exit by setting its stop event. Windows has no SIGTERM,
// and a daemon with no console of its own cannot be sent Ctrl-C.
func Terminate(pid int) error {
	name, err := windows.UTF16PtrFromString(StopEventName(pid))
	if err != nil {
		return err
	}
	h, err := windows.OpenEvent(windows.EVENT_MODIFY_STATE, false, name)
	if err != nil {
		return err
	}
	defer func() { _ = windows.CloseHandle(h) }()
	return windows.SetEvent(h)
}

// StopContext returns a context that ends when this process is asked to stop: Ctrl-C, or its stop
// event being set, which is how Terminate asks. A stand-in for leylined listens the way it does.
func StopContext(parent context.Context) (context.Context, context.CancelFunc) {
	ctx, cancel := signal.NotifyContext(parent, os.Interrupt, syscall.SIGTERM)
	name, err := windows.UTF16PtrFromString(StopEventName(os.Getpid()))
	if err != nil {
		return ctx, cancel
	}
	h, err := windows.CreateEvent(nil, 0, 0, name)
	if err != nil {
		return ctx, cancel
	}
	go func() {
		// The handle lives as long as the process, as leylined's does.
		if ev, err := windows.WaitForSingleObject(h, windows.INFINITE); err == nil && ev == windows.WAIT_OBJECT_0 {
			cancel()
		}
	}()
	return ctx, cancel
}

// Kill ends pid at once.
func Kill(pid int) error {
	h, err := windows.OpenProcess(windows.PROCESS_TERMINATE, false, uint32(pid))
	if err != nil {
		return err
	}
	defer func() { _ = windows.CloseHandle(h) }()
	return windows.TerminateProcess(h, 1)
}

// Detach makes cmd outlive this process and its console. The child gets a console nobody sees
// rather than none: the decoders and workers it starts inherit it, where with none each would
// open a window of its own.
func Detach(cmd *exec.Cmd) {
	cmd.SysProcAttr = &syscall.SysProcAttr{
		HideWindow:    true,
		CreationFlags: windows.CREATE_NO_WINDOW | windows.CREATE_NEW_PROCESS_GROUP,
	}
}

// IsDaemon reports whether pid is running leylined.exe.
func IsDaemon(_ context.Context, pid int) bool {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(pid))
	if err != nil {
		return false
	}
	defer func() { _ = windows.CloseHandle(h) }()
	buf := make([]uint16, windows.MAX_LONG_PATH)
	size := uint32(len(buf))
	if err := windows.QueryFullProcessImageName(h, 0, &buf[0], &size); err != nil {
		return false
	}
	return isDaemonProgram(windows.UTF16ToString(buf[:size]))
}

// InspectHint is a command that shows a person what pid is.
func InspectHint(pid int) string { return fmt.Sprintf(`tasklist /fi "PID eq %d"`, pid) }

// IsZombie is always false: an exited process on Windows is not Alive, whoever holds it.
func IsZombie(context.Context, int) bool { return false }
