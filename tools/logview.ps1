# Live log viewer (ASCII-only file).  Follows a log file like "tail -f" and keeps
# following when the emulator is restarted and the file is recreated.
#   logview.ps1 [-Log serial|logcat] [-File <path>] [-Filter <regex>] [-Tail <bytes>]
# The file is opened only briefly for each read, so QEMU can recreate it at any time.
param(
    [ValidateSet("serial", "logcat")][string]$Log = "serial",
    [string]$File,
    [string]$Filter,
    [int]$Tail = 16384
)
$root = Split-Path -Parent $PSScriptRoot
if (-not $File) { $File = Join-Path $root "work\$Log.log" }
$Host.UI.RawUI.WindowTitle = "Clova Desk emulator - $Log log"
Write-Host "following $File  (Ctrl+C to quit)" -ForegroundColor DarkGray

$utf8 = New-Object System.Text.UTF8Encoding($false)
$dec = $utf8.GetDecoder()
$pos = -1L
$pending = ""
$buf = New-Object byte[] 65536
$chars = New-Object char[] 65536

function Write-LogLine([string]$line) {
    $line = $line -replace "\x1b\[[0-9;?]*[A-Za-z]", "" -replace "[\x00-\x08\x0b-\x1f]", ""
    if ($Filter -and $line -notmatch $Filter) { return }
    $color = $null
    if ($Log -eq "logcat") {
        # threadtime format: "MM-DD HH:MM:SS.mmm  PID  TID L TAG: msg"
        if ($line -match "^\d\d-\d\d \d\d:\d\d:\d\d\.\d+\s+\d+\s+\d+ ([VDIWEF]) ") {
            switch ($Matches[1]) { "E" { $color = "Red" } "F" { $color = "Magenta" } "W" { $color = "Yellow" } "D" { $color = "DarkGray" } "V" { $color = "DarkGray" } }
        }
    } elseif ($line -match "avc: +denied") { $color = "DarkGray" }
    elseif ($line -match "(?i)panic|oops|unhandled|fatal|killed by signal") { $color = "Red" }
    if ($color) { Write-Host $line -ForegroundColor $color } else { Write-Host $line }
}

while ($true) {
    if (-not (Test-Path -LiteralPath $File)) { $pos = 0; Start-Sleep -Milliseconds 500; continue }
    try {
        $fs = New-Object System.IO.FileStream($File, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read,
            ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
    } catch { Start-Sleep -Milliseconds 500; continue }
    try {
        $len = $fs.Length
        if ($pos -lt 0) { $pos = [Math]::Max(0L, $len - $Tail) }       # first open: show only the tail
        if ($len -lt $pos) {                                           # file was recreated
            Write-Host "---- log restarted ----" -ForegroundColor Cyan
            $pos = 0; $pending = ""; $dec.Reset()
        }
        $got = $false
        if ($len -gt $pos) {
            [void]$fs.Seek($pos, [System.IO.SeekOrigin]::Begin)
            while (($n = $fs.Read($buf, 0, $buf.Length)) -gt 0) {
                $pos += $n
                $c = $dec.GetChars($buf, 0, $n, $chars, 0)
                $pending += New-Object string($chars, 0, $c)
                $got = $true
            }
        }
    } finally { $fs.Close() }
    if ($got) {
        $lines = $pending -split "\r?\n"
        $pending = $lines[$lines.Length - 1]
        for ($i = 0; $i -lt $lines.Length - 1; $i++) { Write-LogLine $lines[$i] }
        if ($pending.Length -gt 8192) { Write-LogLine $pending; $pending = "" }
    } else {
        Start-Sleep -Milliseconds 250
    }
}
