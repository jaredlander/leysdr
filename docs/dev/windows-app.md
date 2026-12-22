# Windows app internals

How the app in `windows/` is structured and tested. It is a peer client of the daemon, as the Mac
app is, and the rules in `app.md` hold for it: it renders what the daemon says (invariant 7), does
no DSP (invariant 2) and never links the engine. What Windows changes in the engine is
`../design/windows.md`.

| project | what | builds on |
|---|---|---|
| `Leyline.Client` | everything that is not a control: the connection, `Mirror` (the snapshot with events folded in), `PendingWrites` (the last write of each parameter per 20 ms), `RadioSession` (one window's capture, channel, sink and recording), the band table, frequencies as text, and the spectrum and waterfall as pixels | anywhere .NET runs |
| `Leyline.App` | the WinUI 3 window. `MainWindow` draws a `RadioSession` and turns input into its commands; `SpectrumView` copies finished pixels to the screen | Windows |
| `Leyline.Client.Tests` | the rules without a daemon, then the session against a real `leylined` playing a fixture, which are skipped without `LEYLINED_BIN` | anywhere .NET runs |

The contract's C# is generated from `proto/` during the build and not checked in. The band table is
the Mac app's file, embedded.

A rule belongs in `Leyline.Client` with a test, because Linux runs those tests and nothing but a
Windows machine runs the window. When a control and the daemon disagree the daemon is right: a
control a person has just moved is left alone for 600 ms, then shows the daemon's value.

```sh
make windows-lint windows-test                      # on Linux or macOS, with the .NET 10 SDK
dotnet run --project windows/Leyline.App            # on Windows; LEYLINE_LEY names the ley to start the engine with
powershell -File windows/smoke.ps1 -App <folder>    # works the built app through UI Automation
./scripts/package-windows.sh                        # the folder people download
```

`dotnet restore windows/Leyline.App` after changing a package, on any platform, and commit
`packages.lock.json`; then add the package to `third_party/licenses/MANIFEST.txt`, which `make
license-check` compares with it.
