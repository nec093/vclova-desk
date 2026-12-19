<#
.SYNOPSIS
  Download the third-party runtime into runtime\ from the official sources (ASCII-only file).
  Same as the setup screen of VClovaDesk.exe; the work is done by VClovaDesk.exe --fetch (src\manager\fetch.cs).

.DESCRIPTION
  Every download is pinned to one version and checked against a fixed hash; nothing is installed.
  Downloads are kept in runtime\.cache and reused.

    (default)   QEMU for Windows        -> runtime\qemu\       (7-Zip unpacks the installer; without it the installer runs)
                netsimd                 -> runtime\netsimd\    (from the Android Emulator package)
                prebuilt binaries       -> kernel\, ramdisk_overlay\emu\, images\template\  (only when kernel\Image is missing)
                Frida 15.2.2            -> runtime\frida15\ (frida-server / gadget), runtime\python\ (embeddable Python 3.10
                                           from python.org + frida from PyPI; no Python needs to be installed)
    -Phone      Android 14 system image -> runtime\phone\sdk\... (1.5 GB, for scripts\clovaphone.ps1)

.EXAMPLE
  .\scripts\fetch-runtime.ps1
  .\scripts\fetch-runtime.ps1 -Phone
  .\scripts\fetch-runtime.ps1 -Only qemu,netsimd -CacheDir D:\downloads
#>
param(
    [switch]$Phone,
    [string[]]$Only = @(),          # any of: qemu, netsimd, prebuilt, frida, phone
    [string]$Tag = "",              # release tag for the prebuilt binaries, default: the latest release
    [string]$Repo = "",
    [string]$CacheDir = "",         # default: runtime\.cache
    [switch]$Force                  # fetch again even when present
)
$ErrorActionPreference = "Stop"
$list = @($Only | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if (-not $list.Count) {
    $list = @("qemu", "netsimd", "frida")
    if (-not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) "kernel\Image"))) { $list += "prebuilt" }
    if ($Phone) { $list += "phone" }
}
$a = @("--fetch", ($list -join ","))
if ($Tag) { $a += @("--tag", $Tag) }
if ($Repo) { $a += @("--repo", $Repo) }
if ($CacheDir) { $a += @("--cache", $CacheDir) }
if ($Force) { $a += "--force" }
& (Join-Path $PSScriptRoot "vclovadesk.ps1") @a
exit $LASTEXITCODE
