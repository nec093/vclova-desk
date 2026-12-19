# Check that the third-party software and dumps are placed where the scripts expect them.
# It only inspects the file system; it downloads nothing.  See docs/setup.md for the sources.
#   tools\check-deps.ps1              check the runtime (enough to boot a prebuilt image)
#   tools\check-deps.ps1 -All         also check the build and pairing prerequisites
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

"== runtime =="
Check "QEMU"                 (Join-Path $root "runtime\qemu\qemu-system-aarch64.exe") "place QEMU for Windows in runtime\qemu\ (docs/setup.md)"
Check "netsimd"             (Join-Path $root "runtime\netsimd\netsimd.exe")   "copy netsimd.exe + DLLs from the Android SDK emulator into runtime\netsimd\"
Check "Python 3"            (((Get-Command python -ErrorAction SilentlyContinue)).Source) "install Windows Python 3"
Check "eMMC dumps (img)"    (Join-Path $root "img\25.system.img")             "place the device's <index>.<name>.img dumps in img\ (docs/setup.md)"
Check "disk image"          (Join-Path $root "images\emmc.img")              "build it with setup.ps1 (docs/images.md)"
Check "kernel"              (Join-Path $root "kernel\Image")                 "tools\fetch-runtime.ps1 (prebuilt) then setup.ps1, or build it (docs/build.md)"
Check "ramdisk"             (Join-Path $root "images\ramdisk-emu.cpio.gz")   "build it with setup.ps1 (docs/build.md)"

if ($All) {
    "== build =="
    Check "WSL"             (((Get-Command wsl -ErrorAction SilentlyContinue)).Source)      "install WSL2 (Ubuntu)"
    Check "NDK (zip)"       (Join-Path $root "downloads\android-ndk-r21e-linux-x86_64.zip") "download Android NDK r21e into downloads\"
    Check "AOSP headers"    (Join-Path $root "downloads\aosp-7.1.2_r36")                    "place AOSP 7.1.2_r36 headers/libs in downloads\aosp-7.1.2_r36\"
    Check "Mesa source"     (Join-Path $root "downloads\mesa-19.3.5.tar.xz")                "download Mesa 19.3.5 source into downloads\"
    "== pairing / capture =="
    Check "Android SDK"     (Join-Path $env:LOCALAPPDATA "Android\Sdk\emulator\emulator.exe") "install Android Studio / SDK"
    Check "system image"    (Join-Path $root "runtime\phone\sdk\system-images\android-34\google_apis\x86_64\system.img") "unpack x86_64-34_r14.zip into runtime\phone\sdk\...\x86_64\"
    Check "CLOVA app"       ((Get-ChildItem -LiteralPath (Join-Path $root "runtime") -Filter *.xapk -ErrorAction SilentlyContinue | Select-Object -First 1).FullName) "place the com.naver.nozzle .xapk in runtime\"
    Check "Frida venv"      (Join-Path $root "runtime\frida15-venv\Scripts\python.exe")     "python -m venv runtime\frida15-venv; pip install frida==15.2.2"
    Check "Frida server"    (Join-Path $root "runtime\frida15\frida-server")                "download frida-server/gadget (arm64) 15.2.2 into runtime\frida15\"
}

""
if ($ok) { "runtime prerequisites present." } else { "some items are missing (see above)."; exit 1 }
