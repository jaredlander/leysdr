// SPDX-License-Identifier: Apache-2.0

//go:build !windows

package e2e

import (
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"syscall"
	"testing"
)

// interruptible prepares cmd, before it starts, for interrupt.
func interruptible(*exec.Cmd) {}

// interrupt sends cmd what Ctrl-C does.
func interrupt(cmd *exec.Cmd) error { return cmd.Process.Signal(syscall.SIGINT) }

// writeProgram writes a shell script the daemon can start as path.
func writeProgram(t *testing.T, path, script string) {
	t.Helper()
	if err := os.WriteFile(path, []byte(script), 0o755); err != nil {
		t.Fatal(err)
	}
}

// replaceProgram makes path run script from now on, whatever is running it at the time.
func replaceProgram(t *testing.T, path, script string) {
	t.Helper()
	next := path + ".next"
	writeProgram(t, next, script)
	if err := os.Rename(next, path); err != nil {
		t.Fatal(err)
	}
}

// checkMode fails unless the file at path has the permission bits want.
func checkMode(t *testing.T, path string, want os.FileMode) {
	t.Helper()
	fi, err := os.Stat(path)
	if err != nil {
		t.Errorf("%s: %v", path, err)
	} else if fi.Mode().Perm() != want {
		t.Errorf("%s: mode %v, want %v", path, fi.Mode().Perm(), want)
	}
}

// appendDeviceID is a shell hook that adds the record's device id to file.
func appendDeviceID(file string) string { return `printf %s\\n "$LEYLINE_DEVICE_ID" >> ` + file }

// workerProcesses lists the running `ley worker assistant --conversation` processes: from
// /proc on Linux, and on macOS from `ps -E`, which prints a process's environment after its
// arguments, so there both strings are that one line.
func workerProcesses(t *testing.T) []workerProcess {
	t.Helper()
	const marker = "worker assistant --conversation "
	var out []workerProcess
	if runtime.GOOS == "darwin" {
		b, err := exec.Command("ps", "-axww", "-E", "-o", "pid=,command=").Output()
		if err != nil {
			t.Fatalf("ps -E: %v", err)
		}
		for _, line := range strings.Split(string(b), "\n") {
			pid, rest, _ := strings.Cut(strings.TrimSpace(line), " ")
			if strings.Contains(rest, marker) {
				out = append(out, workerProcess{pid: pid, cmdline: rest, environ: rest})
			}
		}
		return out
	}
	procs, _ := filepath.Glob("/proc/[0-9]*/cmdline")
	for _, p := range procs {
		cmdline, err := os.ReadFile(p)
		if err != nil {
			continue
		}
		args := strings.ReplaceAll(string(cmdline), "\x00", " ")
		if !strings.Contains(args, marker) {
			continue
		}
		environ, err := os.ReadFile(filepath.Join(filepath.Dir(p), "environ"))
		if err != nil {
			t.Errorf("read the environment of %s: %v", filepath.Dir(p), err)
			continue
		}
		out = append(out, workerProcess{
			pid: filepath.Base(filepath.Dir(p)), cmdline: args,
			environ: strings.ReplaceAll(string(environ), "\x00", " "),
		})
	}
	return out
}
