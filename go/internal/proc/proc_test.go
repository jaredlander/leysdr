// SPDX-License-Identifier: Apache-2.0

package proc

import (
	"os"
	"os/exec"
	"testing"
)

func TestIsDaemonProgram(t *testing.T) {
	for in, want := range map[string]bool{
		//nolint:gocritic // the padded key is the case under test: ps output with whitespace around it
		" leylined \n": true, "sleep\n": false, "/usr/bin/ley\n": false,
		"leylined\n":                true,
		"/opt/leyline/bin/leylined": true,
		`C:\Leyline\leylined.exe`:   true,
		`C:\Leyline\LEYLINED.EXE`:   true,
		"/bin/leylined-old":         false,
		`C:\leylined\something.exe`: false,
		"":                          false,
	} {
		if got := isDaemonProgram(in); got != want {
			t.Errorf("isDaemonProgram(%q) = %v, want %v", in, got, want)
		}
	}
}

// helperEnv makes a re-run of the test binary wait on stdin, so the test has a process to look at.
const helperEnv = "LEYLINE_PROC_TEST_HELPER"

func TestMain(m *testing.M) {
	if os.Getenv(helperEnv) != "" {
		_, _ = os.Stdin.Read(make([]byte, 1))
		os.Exit(0)
	}
	os.Exit(m.Run())
}

func TestAliveFollowsAProcess(t *testing.T) {
	if !Alive(os.Getpid()) {
		t.Error("this process is not alive")
	}
	if Alive(0) || Alive(-1) {
		t.Error("a pid that names no process is alive")
	}
	if IsDaemon(t.Context(), os.Getpid()) {
		t.Error("the test binary passes for leylined")
	}
	cmd := exec.Command(os.Args[0])
	cmd.Env = append(os.Environ(), helperEnv+"=1")
	in, err := cmd.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = in.Close() }()
	Detach(cmd)
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	pid := cmd.Process.Pid
	if !Alive(pid) {
		t.Error("a running child is not alive")
	}
	if err := Kill(pid); err != nil {
		t.Fatal(err)
	}
	_ = cmd.Wait()
	if Alive(pid) {
		t.Error("a reaped child is still alive")
	}
}
