<#
.SYNOPSIS
  Build what the emulator boots from the eMMC dump (ASCII-only file).  Same as the setup screen of VClovaDesk.exe.

.DESCRIPTION
  1. certificates   work\certs\, ramdisk_overlay\emu\ca\ (dummy server / capture; made once)
  2. ramdisk        img\22.boot.img + ramdisk_overlay\ + kernel\wlan.ko -> images\ramdisk-emu.cpio.gz
  3. disk           img\*.img -> images\emmc.img (GPT, sparse; cache/userdata formatted)

  The work is done by VClovaDesk.exe --setup (src\manager\setup.cs); this script builds the exe
  first when the sources are newer.  The img directory is only read.  The disk is kept when it
  exists; -RebuildDisk recreates it (this wipes userdata).

  kernel\Image and kernel\wlan.ko come with the release, or from scripts\fetch-runtime.ps1 -Only prebuilt,
  or from -RebuildKernel (builds them inside WSL, docs/build.md).

.EXAMPLE
  .\scripts\setup.ps1
  .\scripts\setup.ps1 -ImgDir D:\dump -RebuildDisk -UserdataMB 4096
#>
param(
    [string]$ImgDir = "",
    [int]$CacheMB = 256,
    [int]$UserdataMB = 8192,
    [switch]$RebuildDisk,
    [switch]$RebuildKernel,
    [string]$WslDistro = ""
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function To-WslPath([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p)
    "/mnt/" + $full.Substring(0, 1).ToLower() + ($full.Substring(2) -replace "\\", "/")
}

if ($RebuildKernel) {
    Write-Host "== kernel + wlan.ko (inside WSL, takes a few minutes)"
    $build = @("bash", (To-WslPath (Join-Path $root "kernel\build.sh")))
    if ($WslDistro) { & wsl.exe -d $WslDistro -- @build } else { & wsl.exe -- @build }
    if ($LASTEXITCODE -ne 0) { throw "kernel build failed" }
}

$a = @("--setup", "--cache-mb", "$CacheMB", "--userdata-mb", "$UserdataMB")
if ($ImgDir) { $a += @("--img", $ImgDir) }
if ($RebuildDisk) { $a += "--rebuild-disk" }
& (Join-Path $PSScriptRoot "vclovadesk.ps1") @a
exit $LASTEXITCODE
