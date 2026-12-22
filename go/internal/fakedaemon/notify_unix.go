// SPDX-License-Identifier: Apache-2.0

//go:build !windows

package fakedaemon

import "os/exec"

// shellCommand runs a shell notifier's command as the daemon does.
func shellCommand(command string) *exec.Cmd { return exec.Command("/bin/sh", "-c", command) }
