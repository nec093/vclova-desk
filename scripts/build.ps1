<#
.SYNOPSIS
  Build VClovaDesk.exe from src\manager\*.cs with the C# compiler of Windows (ASCII-only file).

.DESCRIPTION
  Uses csc.exe of the .NET Framework 4 that comes with Windows; nothing has to be installed.
  The sources listed in src\manager\sources.txt are joined into one file (core.cs holds the
  using lines) and ui.xaml is embedded.  Output: VClovaDesk.exe in the repository root.

.EXAMPLE
  .\scripts\build.ps1
  .\scripts\build.ps1 -IfNeeded      # only when a source is newer than the exe
#>
param([switch]$IfNeeded)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root "src\manager"
$exe = Join-Path $root "VClovaDesk.exe"
$files = Get-Content -LiteralPath (Join-Path $src "sources.txt") | Where-Object { $_ -and -not $_.StartsWith("#") } |
    ForEach-Object { Join-Path $src $_.Trim() }
$inputs = @($files) + (Join-Path $src "ui.xaml") + (Join-Path $src "sources.txt")

if ($IfNeeded -and (Test-Path -LiteralPath $exe)) {
    $built = (Get-Item -LiteralPath $exe).LastWriteTimeUtc
    if (-not ($inputs | Where-Object { (Get-Item -LiteralPath $_).LastWriteTimeUtc -gt $built })) { exit 0 }
}

$fw = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $fw "csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "not found: $csc (.NET Framework 4.x)" }

$work = Join-Path $root "work\build"
New-Item -ItemType Directory -Force $work | Out-Null
$joined = Join-Path $work "VClovaDesk.cs"
$enc = New-Object System.Text.UTF8Encoding($false)
$sb = New-Object System.Text.StringBuilder
foreach ($f in $files) { [void]$sb.Append([System.IO.File]::ReadAllText($f, [System.Text.Encoding]::UTF8)).Append("`n") }
[System.IO.File]::WriteAllText($joined, $sb.ToString(), $enc)

$refs = "System.Drawing.dll", "System.Web.Extensions.dll", "System.Numerics.dll", "System.Security.dll", "System.Management.dll",
    "System.IO.Compression.dll", "System.IO.Compression.FileSystem.dll", "System.Windows.Forms.dll", "System.Xaml.dll", "System.Xml.dll",
    "PresentationFramework.dll", "PresentationCore.dll", "WindowsBase.dll"
$args = @("-nologo", "-target:winexe", "-platform:anycpu", "-optimize+", "-codepage:65001", "-warn:3",
    "-lib:$(Join-Path $fw 'WPF')", "-out:$exe", "-resource:$(Join-Path $src 'ui.xaml'),ui.xaml")
$args += $refs | ForEach-Object { "-r:$_" }
$args += $joined
# A running VClovaDesk.exe (manager, audio bridge, MITM) cannot be overwritten, but it can be renamed:
# move it aside; copies left over from earlier builds are removed once nothing uses them
Get-ChildItem -LiteralPath $work -Filter "VClovaDesk.old.*.exe" -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item -LiteralPath $_.FullName -ErrorAction SilentlyContinue }
if (Test-Path -LiteralPath $exe) {
    try { Remove-Item -LiteralPath $exe -ErrorAction Stop }
    catch { Move-Item -LiteralPath $exe -Destination (Join-Path $work ("VClovaDesk.old." + [DateTime]::Now.Ticks + ".exe")) }
}
& $csc @args
if ($LASTEXITCODE -ne 0) { throw "csc failed (exit code $LASTEXITCODE)" }
"built: $exe ($([math]::Round((Get-Item -LiteralPath $exe).Length / 1KB)) KB)"
