// SPDX-License-Identifier: Apache-2.0

package e2e

import (
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"testing"
	"unsafe"

	"golang.org/x/sys/windows"
)

// interruptible prepares cmd, before it starts, for interrupt: a console event goes to a process
// group, so cmd needs one that the test is not in.
func interruptible(cmd *exec.Cmd) {
	cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: windows.CREATE_NEW_PROCESS_GROUP}
}

// interrupt sends cmd Ctrl-Break, which a Go program takes as it takes Ctrl-C. Windows does not
// deliver Ctrl-C itself to a new group.
func interrupt(cmd *exec.Cmd) error {
	return windows.GenerateConsoleCtrlEvent(windows.CTRL_BREAK_EVENT, uint32(cmd.Process.Pid))
}

// writeProgram writes a shell script the daemon can start as path: Windows starts only .exe
// files, so a copy of the engine's leyline-fake-script goes beside it as path.exe and runs path.sh
// (engine/Sources/FakeScript).
func writeProgram(t *testing.T, path, script string) {
	t.Helper()
	runner, err := os.ReadFile(filepath.Join(filepath.Dir(os.Getenv("LEYLINED_BIN")), "leyline-fake-script.exe"))
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path+".exe", runner, 0o755); err != nil {
		t.Fatal(err)
	}
	replaceProgram(t, path, script)
}

// replaceProgram makes path run script from now on, whatever is running it at the time.
func replaceProgram(t *testing.T, path, script string) {
	t.Helper()
	if _, err := os.Stat(path + ".exe"); err != nil {
		writeProgram(t, path, script)
		return
	}
	if err := os.WriteFile(path+".sh", []byte(script), 0o755); err != nil {
		t.Fatal(err)
	}
}

// checkMode only asks that the file is there: Windows has an access list in place of permission
// bits, and a file in the person's profile inherits one that keeps others out.
func checkMode(t *testing.T, path string, _ os.FileMode) {
	t.Helper()
	if _, err := os.Stat(path); err != nil {
		t.Errorf("%s: %v", path, err)
	}
}

// appendDeviceID is a shell hook, for cmd.exe, that adds the record's device id to file.
func appendDeviceID(file string) string { return `>>"` + file + `" echo %LEYLINE_DEVICE_ID%` }

// workerProcesses lists the running `ley worker assistant --conversation` processes. Windows shows
// a process's command line and environment to nobody but one who may read its memory, as the person
// running it may.
func workerProcesses(t *testing.T) []workerProcess {
	t.Helper()
	snapshot, err := windows.CreateToolhelp32Snapshot(windows.TH32CS_SNAPPROCESS, 0)
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = windows.CloseHandle(snapshot) }()
	var out []workerProcess
	entry := windows.ProcessEntry32{Size: uint32(unsafe.Sizeof(windows.ProcessEntry32{}))}
	for err = windows.Process32First(snapshot, &entry); err == nil; err = windows.Process32Next(snapshot, &entry) {
		if !strings.EqualFold(windows.UTF16ToString(entry.ExeFile[:]), "ley.exe") {
			continue
		}
		cmdline, environ, err := argsAndEnvironment(entry.ProcessID)
		if err != nil {
			t.Logf("process %d: %v", entry.ProcessID, err)
			continue
		}
		if strings.Contains(cmdline, "worker assistant --conversation ") {
			out = append(out, workerProcess{pid: strconv.Itoa(int(entry.ProcessID)), cmdline: cmdline, environ: environ})
		}
	}
	return out
}

// argsAndEnvironment reads a process's command line and its environment, joined by spaces, from the
// parameters block Windows keeps in the process itself.
func argsAndEnvironment(pid uint32) (cmdline, environ string, err error) {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_INFORMATION|windows.PROCESS_VM_READ, false, pid)
	if err != nil {
		return "", "", err
	}
	defer func() { _ = windows.CloseHandle(h) }()
	read := func(from, into unsafe.Pointer, size uintptr) error {
		return windows.ReadProcessMemory(h, uintptr(from), (*byte)(into), size, nil)
	}
	text := func(from unsafe.Pointer, bytes uintptr) ([]uint16, error) {
		if bytes < 2 {
			return nil, nil
		}
		buf := make([]uint16, bytes/2)
		return buf, read(from, unsafe.Pointer(&buf[0]), uintptr(len(buf))*2)
	}
	var info windows.PROCESS_BASIC_INFORMATION
	if err := windows.NtQueryInformationProcess(h, windows.ProcessBasicInformation, unsafe.Pointer(&info), uint32(unsafe.Sizeof(info)), nil); err != nil {
		return "", "", err
	}
	var peb windows.PEB
	if err := read(unsafe.Pointer(info.PebBaseAddress), unsafe.Pointer(&peb), unsafe.Sizeof(peb)); err != nil {
		return "", "", err
	}
	var params windows.RTL_USER_PROCESS_PARAMETERS
	if err := read(unsafe.Pointer(peb.ProcessParameters), unsafe.Pointer(&params), unsafe.Sizeof(params)); err != nil {
		return "", "", err
	}
	args, err := text(unsafe.Pointer(params.CommandLine.Buffer), uintptr(params.CommandLine.Length))
	if err != nil {
		return "", "", err
	}
	env, err := text(params.Environment, params.EnvironmentSize)
	if err != nil {
		return "", "", err
	}
	for i, c := range env {
		if c == 0 {
			env[i] = ' '
		}
	}
	// The daemon quotes every argument, so they are parted before they are joined.
	argv, err := windows.DecomposeCommandLine(windows.UTF16ToString(args))
	if err != nil {
		return "", "", err
	}
	return strings.Join(argv, " "), windows.UTF16ToString(env), nil
}
