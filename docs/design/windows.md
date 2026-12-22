# Design: Leyline on Windows

Status: the engine, `ley` and a Windows app are implemented and run in CI on Windows Server 2025.
None of it has been used with a radio on USB or heard through a speaker on a Windows machine. This
page covers what is different on Windows and why; everything else in `docs/` applies as written.
Using it is `../guide/windows.md`; the app's structure is `../dev/windows-app.md`.

## Decisions

1. **The same engine, compiled for Windows.** `leylined.exe` is `engine/` built with Swift for
   Windows, and `ley.exe` is `go/` built with Go. There is no second implementation, so a fixture
   decodes the same on each platform and the engine's tests run on all three. The DSP uses the
   portable kernels the Linux build uses, because Accelerate is Apple's.
2. **The same contract over the same kind of socket.** Windows 10 1803 and later have Unix domain
   sockets, so clients speak `leyline.v1` over one there too (invariant 1). A named pipe would have
   needed a second transport in each of the three languages.
3. **A second app rather than a shared one.** SwiftUI runs only on Apple's platforms. The Windows
   app is C# and WinUI 3, a client like the others: it links no engine code and does no DSP.
4. **A folder, with no installer.** Everything the programs need is in the folder they are in.
   Nothing is written to the registry and nothing starts at login.

## Where things are

| what | where |
|---|---|
| socket | `%LOCALAPPDATA%\Leyline\leyline.sock` (`LEYLINE_SOCKET` overrides) |
| pidfile, log | `leyline.pid` and `leyline.log`, beside the socket |
| recordings, records, labels, notes, provider keys | `%LOCALAPPDATA%\Leyline` |
| decoders | `%LOCALAPPDATA%\Leyline\decoders`, then `decoders` beside `leylined.exe` |

`LEYLINE_DECODERS` is separated by `;`, as `PATH` is, because a Windows path contains `:`.

Files that macOS and Linux create with mode 0600, the provider keys among them, get an access list
that names only the user who runs the daemon. The keys are in a file: the Windows credential store
is not used.

## The operating system layer

`engine/Sources/CLeylineOS` is C over the Windows API, and Swift sees only its header. It exists
because the parts of the API the daemon needs are macros Swift cannot import, and because
Foundation on Windows lacks what the daemon relies on elsewhere: `FileHandle` has no descriptor,
and the C runtime's `open` neither lets another process delete an open file nor sets an access
list. `OSFile` (`EngineCore/OSFile.swift`) puts files by descriptor behind one interface on all
three platforms.

Audio goes out through waveOut, which converts to the device's rate. `WaveOutSink` has
`CoreAudioSink`'s shape: a ring the pipeline writes without blocking, drained by the audio thread
without allocating (invariant 4).

The radio drivers are loaded when the daemon starts, as on the other platforms: `rtlsdr.dll` and
`hackrf.dll` are looked for beside `leylined.exe` first and then on `PATH`. A missing one is logged
once, and the other backends carry on.

## Stopping the daemon

Windows has no SIGTERM, and a program without a console cannot be sent Ctrl-C. `leylined` creates
an event named `Local\leylined-stop-<pid>` and shuts down in the usual order when it is set. `ley
daemon stop` sets it. `Local\` limits the event to the user's session. Ctrl-C and closing the
console window do the same for a daemon run in the foreground.

`ley daemon start` starts the daemon detached, with a console that is not shown. The decoders the
daemon starts inherit that console; with none, each would open a window of its own. `ley daemon
install` is not available, because it writes a LaunchAgent.

## The gRPC transport

`grpc-swift-nio-transport` depends on `swift-nio-ssl` for TLS, and `swift-nio-ssl` does not build
on Windows. The daemon never uses TLS: its transport is a socket on the same machine. So the
Windows build uses a copy of the package with TLS, zlib compression and Apple's Network.framework
transport removed. The patch makes two more changes, both for a Unix socket on Windows:

- The server does not set `SO_REUSEADDR`. Windows refuses that option on a Unix socket, and the
  daemon then could not listen.
- The server does not try to delete a socket file left at its path. On Windows that file is a
  reparse point NIO cannot open, and the daemon has already checked it and removed it.

SwiftNIO is a copy too. On Windows it reports a full send buffer, and a read with nothing to read,
as an error and closes the connection, so a client that reads slowly would be cut off. The patch
makes it wait, as it does on the other platforms.

`scripts/fetch-patched-packages.sh` fetches both packages at the versions `engine/Package.resolved`
pins and applies `third_party/patches/`; an update of a pin that its patch no longer fits fails
there. `LEYLINE_PATCHED_PACKAGES=1` builds with the same copies on Linux. SwiftPM removes the
packages' pins from `engine/Package.resolved` when it builds with the copies; restore the file
before committing.

The Windows build needs Swift 6.3, the first release with which SwiftNIO supports Windows. The
other platforms stay on the version `../dev/setup.md` states.

## Child programs

Decoders, the assistant's worker and `ley watch` hooks are started by `ProgramHandle`
(`LeylineServer/ProgramHandle.swift`) through `CLeylineOS` and not through Foundation's `Process`.
On Windows, Foundation's version lets every child inherit every pipe that is open, so closing one
decoder's input does not reach it while another decoder runs. `ProgramHandle` passes each child
its own three streams and nothing else.

A child is asked to stop by closing its input, as elsewhere, and is ended if it does not. A `ley
watch` hook runs under `cmd.exe`, so it is written in that shell's syntax on Windows.

## What is not available

| what | instead |
|---|---|
| the Mac app's assistant, decoder pages and map, bookmarks, automations and transmissions log | `ley mcp`, `ley decode`, `ley bookmarks`, `ley automations`, `ley monitor` |
| starting the daemon at login | the app starts it, or `ley daemon start` |
| a desktop notification from `ley watch` | its webhook or its shell command |
| naming the program that holds a radio | `ley devices` shows `IN_USE (other program)` |
| Windows on Arm | not built; the x64 build has not been tried under emulation |
| updates | download the new folder |

## How it is tested

CI builds all of it on Windows Server 2025 and runs the engine's and the daemon's tests, the Go
tests, `ley` driving the Windows-built daemon, and the app's session against that daemon. It then
builds the folder a person downloads, removes the Swift toolchain from `PATH`, and works the app in
it through UI Automation: the app starts the daemon, tunes to a recorded signal, and `ley` confirms
the channel. The runner has no radio and no sound card, so USB drivers and audible output are not
covered.
