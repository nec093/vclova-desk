# Background runner used while developing the emulator (ASCII-only file).
#   emu_bg.ps1 start [-Gui] [run.ps1 args...]   start run.ps1 detached; serial console on
#                                               TCP 127.0.0.1:4556 (tools\serial_cmd.py), log in work\serial.log
#   emu_bg.ps1 stop                              stop the QEMU started by "start"
#   emu_bg.ps1 status
param(
    [Parameter(Position = 0)][ValidateSet("start", "stop", "status")][string]$Action = "status",
    [switch]$Gui,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest
)
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path $root "work"
$pidFile = Join-Path $work "qemu.launcher.pid"
New-Item -ItemType Directory -Force $work | Out-Null

function Get-EmuQemu {
    if (-not (Test-Path $pidFile)) { return @() }
    $lp = [int](Get-Content $pidFile)
    @(Get-CimInstance Win32_Process -Filter "Name='qemu-system-aarch64.exe' AND ParentProcessId=$lp" -ErrorAction SilentlyContinue)
}

switch ($Action) {
    "stop" {
        foreach ($q in @(Get-EmuQemu)) { Stop-Process -Id $q.ProcessId -Force; "stopped qemu pid $($q.ProcessId)" }
        Remove-Item $pidFile -ErrorAction SilentlyContinue
    }
    "status" {
        $q = @(Get-EmuQemu)
        if ($q.Count) { $q | ForEach-Object { "running: qemu pid $($_.ProcessId)" } } else { "not running" }
    }
    "start" {
        if (@(Get-EmuQemu).Count) { throw "already running (use stop first)" }
        $log = Join-Path $work "serial.log"
        Remove-Item $log -ErrorAction SilentlyContinue
        $a = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$root\scripts\run.ps1`"", "-SerialLog", "`"$log`"", "-SerialTcpPort", "4556", "-QmpPort", "4557", "-NoLogWindow")
        if (-not $Gui) { $a += "-Headless" }
        if ($Rest) { $a += $Rest }
        $p = Start-Process -FilePath powershell.exe -ArgumentList $a -WindowStyle Hidden -PassThru `
            -RedirectStandardError (Join-Path $work "qemu.err") -RedirectStandardOutput (Join-Path $work "qemu.out")
        Set-Content -Path $pidFile -Value $p.Id
        "started (launcher pid $($p.Id)), serial log: $log"
    }
}
