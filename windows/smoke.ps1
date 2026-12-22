# SPDX-License-Identifier: Apache-2.0
# Opens the app the way a person does and works it through UI Automation, the interface screen
# readers use, so a control without a name fails here too. With -Fixture, the folder must hold the
# engine as well: the app starts it, ley plays the file as a radio, the app tunes to it, and ley is
# asked whether the channel is there.
#
#   powershell -File windows/smoke.ps1 -App <folder> [-Fixture <file.cf32>] [-Pictures <folder>]
param(
    [Parameter(Mandatory)] [string] $App,
    [string] $Fixture,
    [string] $Pictures = '.'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms

$state = Join-Path ([IO.Path]::GetTempPath()) "leysmoke-$PID"
New-Item -ItemType Directory $state, $Pictures -Force | Out-Null
$App = (Resolve-Path $App).Path
$Pictures = (Resolve-Path $Pictures).Path
$env:LEYLINE_SOCKET = Join-Path $state 'd.sock'
$env:LOCALAPPDATA = $state

function Wait-For([string] $What, [scriptblock] $Test, [int] $Seconds = 60) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) {
        $found = & $Test
        if ($found) { return $found }
        Start-Sleep -Milliseconds 250
    }
    throw "not within $Seconds s: $What"
}

function Find([string] $Name) {
    $byName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $byName)
}

function Press([string] $Name) {
    $button = Wait-For "a button '$Name' that can be pressed" { $b = Find $Name; if ($b -and $b.Current.IsEnabled) { $b } }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Save-Picture([string] $Name) {
    $size = [Windows.Forms.SystemInformation]::VirtualScreen
    $image = [Drawing.Bitmap]::new($size.Width, $size.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $graphics.CopyFromScreen($size.Location, [Drawing.Point]::Empty, $size.Size)
    $image.Save((Join-Path $Pictures "$Name.png"))
    $graphics.Dispose(); $image.Dispose()
}

function Get-Ley {
    $text = & (Join-Path $App 'ley.exe') @args
    if ($LASTEXITCODE -ne 0) { throw "ley $args exited $LASTEXITCODE" }
    $text | Out-String | ConvertFrom-Json
}

$process = Start-Process (Join-Path $App 'Leyline.exe') -PassThru
try {
    $window = Wait-For 'the window' {
        if ($process.HasExited) { throw "Leyline.exe exited $($process.ExitCode)" }
        $byProcess = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
        [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Children, $byProcess)
    }
    foreach ($name in 'Radio', 'Frequency in megahertz', 'Mode', 'Bands', 'Listen', 'Spectrum and waterfall') {
        Wait-For "a control named '$name'" { Find $name } 20 | Out-Null
    }
    Start-Sleep 3
    Save-Picture 'opened'

    if ($Fixture) {
        $info = Wait-For 'the engine the app started' {
            try { Get-Ley daemon status --json 2>$null } catch { $null }
        }
        Write-Host "engine $($info.version), pid $($info.pid)"
        # The file becomes a radio, and ley's own channel on it stays beside the app's.
        & (Join-Path $App 'ley.exe') play (Resolve-Path $Fixture).Path --loop --persistent --no-audio --json
        if ($LASTEXITCODE -ne 0) { throw 'ley did not play the fixture' }
        $before = @((Get-Ley state --json).channels).Count
        $box = Find 'Frequency in megahertz'
        Wait-For 'a radio to listen with' { (Find 'Listen').Current.IsEnabled } | Out-Null
        $box.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('146.62')
        Press 'Listen'
        Wait-For 'Stop in place of Listen' { Find 'Stop' } 20 | Out-Null
        Start-Sleep 4
        Save-Picture 'listening'
        $channels = @((Get-Ley state --json).channels)
        if ($channels.Count -ne $before + 1) { throw "the engine has $($channels.Count) channels, not the app's one beside $before" }
        Write-Host "the engine's channels: $($channels | ConvertTo-Json -Compress -Depth 4)"
        Press 'Stop'
        Wait-For 'Listen again' { Find 'Listen' } 20 | Out-Null
    }

    $process.CloseMainWindow() | Out-Null
    if (-not $process.WaitForExit(15000)) { throw 'the app did not close' }
    if ($process.ExitCode -ne 0) { throw "the app closed with $($process.ExitCode)" }
    Write-Host 'smoke test passed'
}
catch {
    Save-Picture 'failed'
    Get-ChildItem $state -Recurse -Filter *.log | ForEach-Object { Write-Host "--- $($_.Name)"; Get-Content $_.FullName -Tail 60 }
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-3); Level = 2 } -ErrorAction SilentlyContinue |
        Select-Object -First 5 | ForEach-Object { Write-Host $_.Message }
    throw
}
finally {
    if (-not $process.HasExited) { $process.Kill() }
    if ($Fixture) { & (Join-Path $App 'ley.exe') daemon stop }
}
