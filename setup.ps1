<#
.SYNOPSIS
  Build everything run.ps1 needs from the eMMC dump (ASCII-only file, see README.md).

.DESCRIPTION
  1. unpack   img\22.boot.img            -> work\boot\ (kernel Image, ramdisk, dtb)
  2. kernel   github.com/clovadevice/desk -> kernel\Image, kernel\wlan.ko (built inside WSL)
  3. ramdisk  work\boot\ramdisk.cpio.gz  -> images\ramdisk-emu.cpio.gz (+ ramdisk_overlay\, wlan.ko)
  4. disk     img\*.img                  -> images\emmc.img (GPT, sparse; cache/userdata formatted)

  The img directory is only read. Steps 2 and 4 are skipped when their output
  already exists; use -RebuildKernel or -RebuildDisk (wipes userdata!) to redo them.

.EXAMPLE
  .\setup.ps1
  .\setup.ps1 -RebuildDisk -UserdataMB 4096
#>
param(
    [string]$ImgDir = "",
    [int]$CacheMB = 256,
    [int]$UserdataMB = 8192,
    [string]$WslDistro = "",
    [switch]$RebuildDisk,
    [switch]$RebuildKernel
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
if (-not $ImgDir) { $ImgDir = Join-Path (Split-Path -Parent $root) "img" }
$boot = Join-Path $ImgDir "22.boot.img"
if (-not (Test-Path -LiteralPath $boot)) { throw "boot image not found: $boot" }

function To-WslPath([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p)
    "/mnt/" + $full.Substring(0, 1).ToLower() + ($full.Substring(2) -replace "\\", "/")
}
function Invoke-Wsl {
    if ($WslDistro) { & wsl.exe -d $WslDistro -- @args } else { & wsl.exe -- @args }
    if ($LASTEXITCODE -ne 0) { throw "WSL command failed: $args" }
}
function Invoke-Py {
    & python -I @args
    if ($LASTEXITCODE -ne 0) { throw "python failed: $args" }
}

New-Item -ItemType Directory -Force (Join-Path $root "work"), (Join-Path $root "images") | Out-Null

Write-Host "== 1/4 unpack boot.img"
Invoke-Py (Join-Path $root "tools\unpack_bootimg.py") $boot (Join-Path $root "work\boot") | Out-Null

# The kernel comes before the ramdisk: the build also produces the Wi-Fi module kernel\wlan.ko,
# which is packed into the ramdisk as /emu/wlan.ko.
$kernel = Join-Path $root "kernel\Image"
$wlanKo = Join-Path $root "kernel\wlan.ko"
if ($RebuildKernel -or -not (Test-Path -LiteralPath $kernel) -or -not (Test-Path -LiteralPath $wlanKo)) {
    Write-Host "== 2/4 kernel + wlan.ko (inside WSL, takes a few minutes)"
    Invoke-Wsl bash (To-WslPath (Join-Path $root "kernel\build.sh"))
}
else { Write-Host "== 2/4 kernel: exists, skipped (-RebuildKernel to rebuild)" }

Write-Host "== 3/4 ramdisk"
$ramdiskExtra = @("emu/wlan.ko=$wlanKo")
# frida 15.2.2 (ピン留め回避 / TLS 傍受、任意): server はネットワーク待受、gadget は zygote 常駐用。
# いずれも downloads\frida15 に展開済みのものを使う (.xz から展開)。
$fridaServer = Join-Path $root "downloads\frida15\frida-server"
if (Test-Path -LiteralPath $fridaServer) { $ramdiskExtra += "emu/frida-server=$fridaServer" }
$fridaGadget = Join-Path $root "downloads\frida15\frida-gadget.so"
if (Test-Path -LiteralPath $fridaGadget) { $ramdiskExtra += "emu/frida-gadget.so=$fridaGadget" }
Invoke-Py (Join-Path $root "tools\make_ramdisk.py") (Join-Path $root "work\boot\ramdisk.cpio.gz") `
    (Join-Path $root "ramdisk_overlay") (Join-Path $root "images\ramdisk-emu.cpio.gz") @ramdiskExtra

$disk = Join-Path $root "images\emmc.img"
if ($RebuildDisk -or -not (Test-Path -LiteralPath $disk)) {
    Write-Host "== 4/4 disk image (userdata ${UserdataMB} MiB)"
    if (Test-Path -LiteralPath $disk) { Remove-Item -LiteralPath $disk -Confirm:$false }
    Invoke-Py (Join-Path $root "tools\build_disk.py") --img $ImgDir --out $disk --cache-mb $CacheMB --userdata-mb $UserdataMB
    Invoke-Wsl python3 (To-WslPath (Join-Path $root "tools\format_data.py")) (To-WslPath $disk)
}
else { Write-Host "== 4/4 disk image: exists, skipped (-RebuildDisk to recreate; this wipes userdata)" }

Write-Host ""
Write-Host "done. start the emulator with:  .\run.ps1"
