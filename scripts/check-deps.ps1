# Check that the downloaded runtime, the dump and the built images are where VClovaDesk expects them.
# It only inspects the file system; it downloads nothing (ASCII-only file).
#   scripts\check-deps.ps1          what is needed to boot
#   scripts\check-deps.ps1 -All     also pairing / capture and building from source
param([switch]$All)
$ErrorActionPreference = "Continue"
$root = Split-Path -Parent $PSScriptRoot
$ok = $true

function Check($label, $path, $hint) {
    $present = [bool]$path -and (Test-Path -LiteralPath $path)
    $mark = if ($present) { "  OK " } else { $script:ok = $false; "MISS " }
    "{0} {1}" -f $mark, $label
    if (-not $present) { "       -> $hint" }
}
function Tool($name) { (Get-Command $name -ErrorAction SilentlyContinue | Select-Object -First 1).Source }

"== boot =="
Check "VClovaDesk.exe"      (Join-Path $root "VClovaDesk.exe")                       "release package, or scripts\build.ps1"
Check "QEMU"                (Join-Path $root "runtime\qemu\qemu-system-aarch64.exe") "setup screen of VClovaDesk.exe, or scripts\fetch-runtime.ps1"
Check "netsimd"             (Join-Path $root "runtime\netsimd\netsimd.exe")          "setup screen, or scripts\fetch-runtime.ps1"
Check "kernel"              (Join-Path $root "kernel\Image")                         "release package, scripts\fetch-runtime.ps1 -Only prebuilt, or docs/build.md"
Check "ramdisk"             (Join-Path $root "images\ramdisk-emu.cpio.gz")           "setup screen, or scripts\setup.ps1"
Check "disk image"          (Join-Path $root "images\emmc.img")                      "setup screen, or scripts\setup.ps1 (needs the eMMC dump, img\README.md)"

if ($All) {
    "== pairing / capture =="
    Check "certificates"    (Join-Path $root "work\certs\server.pfx")                "made by setup (VClovaDesk.exe --certs)"
    Check "Android SDK"     (Join-Path $env:LOCALAPPDATA "Android\Sdk\emulator\emulator.exe") "install Android Studio / SDK (docs/pairing.md)"
    Check "system image"    (Join-Path $root "runtime\phone\sdk\system-images\android-34\google_apis\x86_64\system.img") "scripts\fetch-runtime.ps1 -Phone"
    Check "CLOVA app"       ((Get-ChildItem -LiteralPath (Join-Path $root "runtime") -Filter *.xapk -ErrorAction SilentlyContinue | Select-Object -First 1).FullName) "place the com.naver.nozzle .xapk in runtime\"
    Check "Frida (python)"  (Join-Path $root "runtime\python\Lib\site-packages\_frida.cp310-win_amd64.pyd") "scripts\fetch-runtime.ps1 -Only frida (or reopen VClovaDesk.exe)"
    Check "Frida (server)"  (Join-Path $root "runtime\frida15\frida-server")         "scripts\fetch-runtime.ps1 -Only frida (or reopen VClovaDesk.exe)"
    "== build from source =="
    Check "WSL"             (Tool wsl.exe)                                           "install WSL2 (Ubuntu)"
    Check "NDK (zip)"       (Join-Path $root "downloads\android-ndk-r21e-linux-x86_64.zip") "download Android NDK r21e into downloads\"
    Check "AOSP headers"    (Join-Path $root "downloads\aosp-7.1.2_r36")             "place AOSP 7.1.2_r36 headers/libs in downloads\aosp-7.1.2_r36\"
    Check "Mesa source"     (Join-Path $root "downloads\mesa-19.3.5.tar.xz")         "download Mesa 19.3.5 source into downloads\"
}

""
if ($ok) { "everything checked is present." } else { "some items are missing (see above)."; exit 1 }
