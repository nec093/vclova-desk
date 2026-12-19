# Run VClovaDesk.exe with the given arguments and wait for it (ASCII-only file).
# Used by the other scripts: the exe is a Windows (GUI) program, so it is started with Start-Process -Wait
# to share this console.  When the sources are present and newer than the exe, it is built first.
#   scripts\vclovadesk.ps1 --version
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root "VClovaDesk.exe"
if (Test-Path -LiteralPath (Join-Path $root "src\manager\sources.txt")) { & (Join-Path $PSScriptRoot "build.ps1") -IfNeeded | Out-Host }
if (-not (Test-Path -LiteralPath $exe)) { throw "not found: $exe" }
$quoted = @($args | ForEach-Object { if ("$_" -match '[\s"]') { '"' + ("$_" -replace '"', '\"') + '"' } else { "$_" } })
$p = if ($quoted.Count) { Start-Process -FilePath $exe -ArgumentList $quoted -Wait -NoNewWindow -PassThru } else { Start-Process -FilePath $exe -Wait -NoNewWindow -PassThru }
exit $p.ExitCode
