<#
.SYNOPSIS
  Build everything run.ps1 needs from the eMMC dump (ASCII-only file, see README.md).

.DESCRIPTION
  0. prebuilt runtime\vclova-desk-prebuilt-*.zip -> kernel\, ramdisk_overlay\emu\, work\prebuilt\fs\
  1. unpack   img\22.boot.img            -> work\boot\ (kernel Image, ramdisk, dtb)
  2. kernel   github.com/clovadevice/desk -> kernel\Image, kernel\wlan.ko (built inside WSL)
  3. ramdisk  work\boot\ramdisk.cpio.gz  -> images\ramdisk-emu.cpio.gz (+ ramdisk_overlay\, wlan.ko)
  4. disk     img\*.img                  -> images\emmc.img (GPT, sparse; cache/userdata formatted)

  The img directory is only read. Steps 2 and 4 are skipped when their output
  already exists; use -RebuildKernel or -RebuildDisk (wipes userdata!) to redo them.

  Prebuilt package (GitHub release, fetched by tools\fetch-runtime.ps1): used when
  kernel\Image is missing and a package is in runtime\, or always with -Prebuilt /
  -PrebuiltZip. It replaces step 2 and the mke2fs of step 4, so WSL is not needed
  with the default -CacheMB / -UserdataMB.

.EXAMPLE
  .\setup.ps1
  .\setup.ps1 -Prebuilt
  .\setup.ps1 -RebuildDisk -UserdataMB 4096
#>
param(
    [string]$ImgDir = "",
    [int]$CacheMB = 256,
    [int]$UserdataMB = 8192,
    [string]$WslDistro = "",
    [switch]$RebuildDisk,
    [switch]$RebuildKernel,
    [switch]$Prebuilt,              # use the newest runtime\vclova-desk-prebuilt-*.zip (overwrites kernel\Image etc.)
    [string]$PrebuiltZip = ""       # use this prebuilt package
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
if (-not $ImgDir) { $ImgDir = Join-Path $root "img" }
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

# ---- 0. prebuilt package: kernel, wlan.ko, native libraries and empty ext4 templates
$preDir = Join-Path $root "work\prebuilt"
$kernel = Join-Path $root "kernel\Image"
if (-not $PrebuiltZip -and ($Prebuilt -or -not (Test-Path -LiteralPath $kernel))) {
    $cand = Get-ChildItem -LiteralPath (Join-Path $root "runtime") -Filter "vclova-desk-prebuilt-*.zip" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($cand) { $PrebuiltZip = $cand.FullName }
    elseif ($Prebuilt) { throw "no vclova-desk-prebuilt-*.zip in runtime\ (tools\fetch-runtime.ps1 -Prebuilt downloads it)" }
}
if ($PrebuiltZip) {
    Write-Host "== 0/4 prebuilt package: $PrebuiltZip"
    $side = "$PrebuiltZip.sha256"
    if (Test-Path -LiteralPath $side) {
        $want = ([System.IO.File]::ReadAllText($side).Trim() -split "\s+")[0].ToLower()
        $got = (Get-FileHash -LiteralPath $PrebuiltZip -Algorithm SHA256).Hash.ToLower()
        if ($want -ne $got) { throw "SHA-256 mismatch: $PrebuiltZip (expected $want, got $got)" }
    }
    if (Test-Path -LiteralPath $preDir) { Remove-Item -LiteralPath $preDir -Recurse -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($PrebuiltZip, $preDir)
    $manifest = Get-Content -LiteralPath (Join-Path $preDir "MANIFEST.json") -Raw | ConvertFrom-Json
    foreach ($f in $manifest.files) {
        $src = Join-Path $preDir ($f.path -replace "/", "\")
        if ((Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash.ToLower() -ne $f.sha256) { throw "SHA-256 mismatch in package: $($f.path)" }
        if ($f.path -like "fs/*") { continue }
        $dst = Join-Path $root ($f.path -replace "/", "\")
        New-Item -ItemType Directory -Force (Split-Path -Parent $dst) | Out-Null
        Copy-Item -LiteralPath $src -Destination $dst -Force
    }
    Write-Host "   version $($manifest.version), $(@($manifest.files).Count) files verified"
}

Write-Host "== 1/4 unpack boot.img"
Invoke-Py (Join-Path $root "tools\unpack_bootimg.py") $boot (Join-Path $root "work\boot") | Out-Null

# The kernel comes before the ramdisk: the build also produces the Wi-Fi module kernel\wlan.ko,
# which is packed into the ramdisk as /emu/wlan.ko.
$wlanKo = Join-Path $root "kernel\wlan.ko"
if ($RebuildKernel -or -not (Test-Path -LiteralPath $kernel) -or -not (Test-Path -LiteralPath $wlanKo)) {
    Write-Host "== 2/4 kernel + wlan.ko (inside WSL, takes a few minutes)"
    Invoke-Wsl bash (To-WslPath (Join-Path $root "kernel\build.sh"))
}
else { Write-Host "== 2/4 kernel: exists, skipped (-RebuildKernel to rebuild)" }

Write-Host "== 3/4 ramdisk"
$ramdiskExtra = @("emu/wlan.ko=$wlanKo")
# frida 15.2.2 (optional, pinning bypass / TLS capture): the server listens on the network, the gadget lives in zygote.
# Both are taken from runtime\frida15 (unpacked from the .xz, tools\fetch-runtime.ps1 -Capture).
$fridaServer = Join-Path $root "runtime\frida15\frida-server"
if (Test-Path -LiteralPath $fridaServer) { $ramdiskExtra += "emu/frida-server=$fridaServer" }
$fridaGadget = Join-Path $root "runtime\frida15\frida-gadget.so"
if (Test-Path -LiteralPath $fridaGadget) { $ramdiskExtra += "emu/frida-gadget.so=$fridaGadget" }
Invoke-Py (Join-Path $root "tools\make_ramdisk.py") (Join-Path $root "work\boot\ramdisk.cpio.gz") `
    (Join-Path $root "ramdisk_overlay") (Join-Path $root "images\ramdisk-emu.cpio.gz") @ramdiskExtra

$disk = Join-Path $root "images\emmc.img"
if ($RebuildDisk -or -not (Test-Path -LiteralPath $disk)) {
    Write-Host "== 4/4 disk image (userdata ${UserdataMB} MiB)"
    if (Test-Path -LiteralPath $disk) { Remove-Item -LiteralPath $disk -Confirm:$false }
    Invoke-Py (Join-Path $root "tools\build_disk.py") --img $ImgDir --out $disk --cache-mb $CacheMB --userdata-mb $UserdataMB
    $tpl = @((Join-Path $preDir "fs\cache-$CacheMB.fsimg"), (Join-Path $preDir "fs\userdata-$UserdataMB.fsimg"))
    if ((Test-Path -LiteralPath $tpl[0]) -and (Test-Path -LiteralPath $tpl[1])) {
        Invoke-Py (Join-Path $root "tools\fsimage.py") apply $disk @tpl      # empty ext4 from the prebuilt package
    }
    else {
        Invoke-Wsl python3 (To-WslPath (Join-Path $root "tools\format_data.py")) (To-WslPath $disk)
    }
}
else { Write-Host "== 4/4 disk image: exists, skipped (-RebuildDisk to recreate; this wipes userdata)" }

Write-Host ""
Write-Host "done. start the emulator with:  .\run.ps1"
