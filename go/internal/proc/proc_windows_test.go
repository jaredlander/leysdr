// SPDX-License-Identifier: Apache-2.0

package proc

import (
	"os"
	"testing"

	"golang.org/x/sys/windows"
)

// Terminate sets the event the daemon named after its pid, and fails when there is none.
func TestTerminateSetsTheStopEvent(t *testing.T) {
	pid := os.Getpid()
	if err := Terminate(pid); err == nil {
		t.Fatal("Terminate found an event nobody created")
	}
	name, err := windows.UTF16PtrFromString(StopEventName(pid))
	if err != nil {
		t.Fatal(err)
	}
	h, err := windows.CreateEvent(nil, 1, 0, name)
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = windows.CloseHandle(h) }()
	if err := Terminate(pid); err != nil {
		t.Fatal(err)
	}
	if ev, err := windows.WaitForSingleObject(h, 0); err != nil || ev != windows.WAIT_OBJECT_0 {
		t.Errorf("the event was not set: %d, %v", ev, err)
	}
}
