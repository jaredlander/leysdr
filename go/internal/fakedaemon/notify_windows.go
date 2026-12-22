// SPDX-License-Identifier: Apache-2.0

package fakedaemon

import (
	"os/exec"
	"syscall"
)

// shellCommand runs a shell notifier's command as the daemon does. cmd.exe reads its own quoting,
// not the C runtime's, so the command line is given whole: /s strips the outer quotes and nothing
// else.
func shellCommand(command string) *exec.Cmd {
	cmd := exec.Command("cmd.exe")
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true, CmdLine: `cmd.exe /d /s /c "` + command + `"`}
	return cmd
}
