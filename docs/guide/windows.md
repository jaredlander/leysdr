# Leyline on Windows

What you will have at the end: the Leyline app and `ley` on a Windows PC, and a radio (or an IQ
recording) they can see. The app shows a spectrum and waterfall, tunes and plays a station, and
records. `ley` does everything else ([Using `ley`](using-ley.md)).

The Windows version is built and tested by machine, on a computer with no radio and no sound card.
Nobody has reported using it with a dongle yet, so expect to find problems, and please report them.

It needs 64-bit Windows 10 version 1809 or later, or Windows 11, on an Intel or AMD processor.

## Install

There is no published release for Windows. Each run of the project's CI attaches the finished
folder to its summary page as `Leyline-windows-x64`, or build it yourself ("Build from source"
below).

1. Unpack `Leyline-<version>-windows-x64.zip` somewhere you can write, such as
   `C:\Users\you\Leyline`. Keep the files together: the programs use the ones beside them.
2. Open `Leyline.exe`. The programs are not signed, so Windows shows "Windows protected your PC";
   choose More info, then Run anyway.
3. The app starts the engine, `leylined.exe`, which stays running when you close the window. `ley
   daemon stop` stops it.

To use `ley`, open a terminal in the folder, or add the folder to your `PATH`:

```powershell
.\ley daemon status
.\ley devices
```

## Set up an RTL-SDR or a HackRF

An RTL-SDR on another machine needs nothing here: choose + in the app and type the address where
`rtl_tcp` runs, or use `ley devices attach rtltcp pi.local:1234`. For one on USB:

1. **Give the dongle the WinUSB driver.** Windows installs a television driver for an RTL-SDR, and
   the radio library cannot open the dongle through it. Run [Zadig](https://zadig.akeo.ie), choose
   Options > List All Devices, select "Bulk-In, Interface (Interface 0)", pick WinUSB, and click
   Replace Driver. A HackRF usually needs no change.
2. **Put the radio library beside `leylined.exe`.** Leyline does not carry it yet. With
   [MSYS2](https://www.msys2.org), in its UCRT64 terminal:

   ```sh
   pacman -S mingw-w64-ucrt-x86_64-rtl-sdr mingw-w64-ucrt-x86_64-hackrf
   ```

   Then add `C:\msys64\ucrt64\bin` to your `PATH`, or copy `librtlsdr.dll` or `libhackrf.dll` and the
   DLLs they need (`libusb-1.0.dll`, `libwinpthread-1.dll`) from there into Leyline's folder.
3. **Restart the engine**, which looks for the libraries when it starts:

   ```powershell
   .\ley daemon stop
   .\ley daemon start
   .\ley devices
   ```

If the list is empty, `%LOCALAPPDATA%\Leyline\leyline.log` says which library could not be loaded
or opened.

If the app itself closes unexpectedly, `%LOCALAPPDATA%\Leyline\app.log` has the reason; please put
it in the report.

## Without a radio

In the app, choose + and "Play an IQ file as a radio…". From a terminal, `ley play file.cf32
--loop`. [IQ files and fixtures](../reference/iq-files.md) describes the format.

## Using the app

- **Tune** by typing megahertz and pressing Enter, choosing a band at the left, or clicking the
  spectrum. The wheel zooms and a double click shows the whole width again.
- **Mode, bandwidth, squelch, volume and gain** change the channel while it plays. "From the noise"
  sets the squelch 10 dB over the noise floor as it is now.
- **Record** keeps what you hear until you click it again. The Recordings page plays, shows and
  deletes recordings.
- If a tune would move the radio away from another program's channel, or from a job, the app says
  whose it is and asks first.

The Mac app's decoder pages, bookmarks and automations are not in this one: use `ley decode`, `ley
bookmarks` and `ley automations`. Its assistant is not either; an agent of your own can run the
radio through [`ley mcp`](../reference/mcp.md).

## Build from source

You need Visual Studio 2022 with "Desktop development with C++", [Swift](https://www.swift.org/install/windows/)
6.3, [Go](https://go.dev/dl/) 1.27, the [.NET SDK](https://dotnet.microsoft.com/download) 10 and
[Git for Windows](https://gitforwindows.org). In Git Bash:

```sh
git config --global core.longpaths true
git clone https://github.com/reflexive-labs/leysdr.git && cd leysdr
./scripts/package-windows.sh
```

The folder and its zip are in `windows/dist`.

## Remove it

Stop the engine with `ley daemon stop`, then delete the folder. Your recordings and settings are in
`%LOCALAPPDATA%\Leyline`; delete that too if you do not want them.
