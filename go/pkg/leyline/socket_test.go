// SPDX-License-Identifier: Apache-2.0

package leyline

import (
	"net"
	"os"
	"path/filepath"
	"strconv"
	"testing"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/types/known/emptypb"

	"github.com/reflexive-labs/leysdr/go/internal/testutil"
)

// The pidfile and log are named after the socket, so two sockets in one
// directory (/tmp/leyline-<uid>.sock for every user) never share them.
func TestPidAndLogPathsFollowSocketName(t *testing.T) {
	env := func(m map[string]string) func(string) string { return func(k string) string { return m[k] } }
	uid := strconv.Itoa(os.Getuid())
	tmp := os.TempDir()
	home := homeDir()

	// Non-darwin, nothing set: /tmp/leyline-<uid>.{sock,pid,log}.
	sock := defaultSocketPath("linux", env(nil))
	if want := filepath.Join(tmp, "leyline-"+uid+".sock"); sock != want {
		t.Fatalf("linux socket %q, want %q", sock, want)
	}
	if got, want := PidPathFor(sock), filepath.Join(tmp, "leyline-"+uid+".pid"); got != want {
		t.Errorf("linux pid %q, want %q", got, want)
	}
	if got, want := defaultLogPath("linux", sock), filepath.Join(tmp, "leyline-"+uid+".log"); got != want {
		t.Errorf("linux log %q, want %q", got, want)
	}
	// XDG_RUNTIME_DIR: leyline.{sock,pid,log} inside it.
	sock = defaultSocketPath("linux", env(map[string]string{"XDG_RUNTIME_DIR": "/run/user/7"}))
	if sock != filepath.FromSlash("/run/user/7/leyline.sock") || PidPathFor(sock) != filepath.FromSlash("/run/user/7/leyline.pid") ||
		defaultLogPath("linux", sock) != filepath.FromSlash("/run/user/7/leyline.log") {
		t.Errorf("xdg: %q %q %q", sock, PidPathFor(sock), defaultLogPath("linux", sock))
	}
	// darwin: the socket dir under Application Support, the log under ~/Library/Logs.
	sock = defaultSocketPath("darwin", env(nil))
	dir := filepath.Join(home, "Library", "Application Support", "Leyline")
	if sock != filepath.Join(dir, "leyline.sock") || PidPathFor(sock) != filepath.Join(dir, "leyline.pid") {
		t.Errorf("darwin: %q %q", sock, PidPathFor(sock))
	}
	if got, want := defaultLogPath("darwin", sock), filepath.Join(home, "Library", "Logs", "Leyline", "leylined.log"); got != want {
		t.Errorf("darwin log %q, want %q", got, want)
	}
	// windows: everything in %LOCALAPPDATA%\Leyline, or its usual place when that is unset.
	sock = defaultSocketPath("windows", env(map[string]string{"LOCALAPPDATA": "local"}))
	if sock != filepath.Join("local", "Leyline", "leyline.sock") || defaultLogPath("windows", sock) != filepath.Join("local", "Leyline", "leyline.log") {
		t.Errorf("windows: %q %q", sock, defaultLogPath("windows", sock))
	}
	if got, want := defaultSocketPath("windows", env(nil)), filepath.Join(home, "AppData", "Local", "Leyline", "leyline.sock"); got != want {
		t.Errorf("windows with no LOCALAPPDATA: %q, want %q", got, want)
	}
	// LEYLINE_SOCKET overrides everywhere; an odd name still gets siblings.
	sock = defaultSocketPath("darwin", env(map[string]string{SocketEnv: "/srv/radio/main"}))
	if sock != "/srv/radio/main" || PidPathFor(sock) != filepath.FromSlash("/srv/radio/main.pid") ||
		LogPathFor(sock) != filepath.FromSlash("/srv/radio/main.log") {
		t.Errorf("override: %q %q %q", sock, PidPathFor(sock), LogPathFor(sock))
	}
}

// Dial makes a relative socket path absolute against the working directory, because gRPC reads
// "unix://run/leyline.sock" as the authority "run" and the path "/leyline.sock".
func TestDialResolvesARelativeSocket(t *testing.T) {
	c, err := Dial(t.Context(), filepath.Join("run", "leyline.sock"))
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	wd, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	if want := filepath.Join(wd, "run", "leyline.sock"); c.path != want {
		t.Errorf("dialled %q, want %q", c.path, want)
	}
}

// Windows dials through a dialer of our own, since a Windows path is not a gRPC target; the same
// route works against a Unix socket here, so it is proved without Windows.
func TestWindowsSocketTargetReachesTheSocket(t *testing.T) {
	path := testutil.SocketPath(t, "d.sock")
	l, err := net.Listen("unix", path)
	if err != nil {
		t.Fatal(err)
	}
	srv := grpc.NewServer(grpc.UnknownServiceHandler(func(any, grpc.ServerStream) error {
		return status.Error(codes.DataLoss, "reached")
	}))
	go func() { _ = srv.Serve(l) }()
	defer srv.Stop()
	target, opts := socketTarget("windows", path)
	conn, err := grpc.NewClient(target, append(opts, grpc.WithTransportCredentials(insecure.NewCredentials()))...)
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = conn.Close() }()
	if err := conn.Invoke(t.Context(), "/any/Method", &emptypb.Empty{}, &emptypb.Empty{}); status.Code(err) != codes.DataLoss {
		t.Errorf("the call did not reach the server: %v", err)
	}
}
