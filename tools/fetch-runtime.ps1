<#
.SYNOPSIS
  Download the third-party runtime into runtime\ from the official sources (ASCII-only file).

.DESCRIPTION
  Every download is pinned to one version and checked against a fixed hash; nothing
  is installed system-wide.  Downloads are kept in runtime\.cache and reused.

    (default)   QEMU for Windows        -> runtime\qemu\       (needs 7-Zip to unpack the installer)
                netsimd                 -> runtime\netsimd\    (from the Android Emulator package)
                prebuilt package        -> runtime\            (GitHub release of this repository)
    -Capture    frida-server / gadget   -> runtime\frida15\
                Frida 15.2.2 for Python -> runtime\frida15-venv\ (pip)
    -Phone      Android 14 system image -> runtime\phone\sdk\... (1.5 GB, for clovaphone.ps1)

  Not downloaded (see docs/setup.md): the eMMC dump (img\), the NAVER CLOVA .xapk,
  Python itself and the Android SDK used by clovaphone.ps1.

.EXAMPLE
  .\tools\fetch-runtime.ps1
  .\tools\fetch-runtime.ps1 -Capture -Phone
  .\tools\fetch-runtime.ps1 -Only qemu,netsimd -CacheDir D:\downloads
#>
param(
    [switch]$Capture,
    [switch]$Phone,
    [string[]]$Only = @(),          # any of: qemu, netsimd, prebuilt, frida, phone
    [string]$Tag = "",              # prebuilt release tag, default: the latest release
    [string]$Repo = "nec093/vclova-desk",
    [string]$CacheDir = "",         # default: runtime\.cache; also searched for files downloaded before
    [string]$RuntimeDir = "",       # default: runtime
    [switch]$Force                  # unpack again even when the target exists
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = Split-Path -Parent $PSScriptRoot
if (-not $RuntimeDir) { $RuntimeDir = Join-Path $root "runtime" }
if (-not $CacheDir) { $CacheDir = Join-Path $RuntimeDir ".cache" }
New-Item -ItemType Directory -Force $RuntimeDir, $CacheDir | Out-Null
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$curl = Join-Path $env:SystemRoot "System32\curl.exe"

# "-Only a,b" arrives as one string with powershell -File: split on commas as well
$Only = @($Only | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim().ToLower() } | Where-Object { $_ })
$bad = @($Only | Where-Object { @("qemu", "netsimd", "prebuilt", "frida", "phone") -notcontains $_ })
if ($bad.Count) { throw "unknown component: $($bad -join ', ') (qemu, netsimd, prebuilt, frida, phone)" }
$want = if ($Only.Count) { $Only } else {
    @("qemu", "netsimd", "prebuilt") + $(if ($Capture) { "frida" }) + $(if ($Phone) { "phone" })
}

# ---- pinned sources
$QemuFile = "qemu-w64-setup-20261213.exe"
$QemuUrls = @("https://qemu.weilnetz.de/w64/2026/$QemuFile", "https://qemu.weilnetz.de/w64/$QemuFile")
$QemuSha512 = "ab1bfb3038718415ca20fe1243ed5af6cd5aabd9a20884af003a2398361ce57a238e05377b80a1b0e077886bb26d8dbd162f40b9bd582b0c3b0f2b8cbca73bee"
$EmuFile = "emulator-windows_x64-16970787.zip"     # Android Emulator 37.3.10
$EmuUrls = @("https://dl.google.com/android/repository/$EmuFile")
$EmuSha256 = "d069eab462ea1da4a18e21b0887c4f95ea240ffba26a1760db056a6f1b0c0338"
$NetsimFiles = @("netsimd.exe", "LICENSE", "NOTICE.txt", "source.properties", "concrt140.dll", "libabseil_dll.dll",
    "libandroid-emu-agents.dll", "libandroid-emu-base-logging.dll", "libandroid-emu-curl.dll", "libandroid-emu-metrics.dll",
    "libandroid-emu-protos.dll", "libglib2_windows_msvc-x86_64.dll", "liblibprotobuf.dll", "msvcp140.dll", "msvcp140_1.dll",
    "msvcp140_2.dll", "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "vccorlib140.dll", "vcruntime140.dll",
    "vcruntime140_1.dll", "vcruntime140_threads.dll")
$FridaVer = "15.2.2"
$Frida = @(
    @{ file = "frida-server-$FridaVer-android-arm64.xz"; out = "frida-server"; sha256 = "fc9013d92b04f8c7197005cba485cb5f368ab43c7a9873b1b05b4227fccf8bd2" },
    @{ file = "frida-gadget-$FridaVer-android-arm64.so.xz"; out = "frida-gadget.so"; sha256 = "dbb251150a544e3930e63393cc80f5a8740bfa20ab638670d886e67207b9c6bd" })
$SysFile = "x86_64-34_r14.zip"                     # Android 14, Google APIs, x86_64
$SysUrls = @("https://dl.google.com/android/repository/sys-img/google_apis/$SysFile")
$SysSha256 = "783a40134baf4f3012d4464fbe1571b1612a0dbd2e7a44d14bd8328923443833"

# ---- helpers
function Test-Hash($path, $algo, $hash) {
    (Test-Path -LiteralPath $path) -and ((Get-FileHash -LiteralPath $path -Algorithm $algo).Hash.ToLower() -eq $hash)
}
function Get-Pinned($file, [string[]]$urls, $algo, $hash) {
    $dst = Join-Path $CacheDir $file
    if (Test-Hash $dst $algo $hash) { "  cached  $file"; return }
    $part = "$dst.part"
    foreach ($u in $urls) {
        "  get     $u"
        & $curl -fL --retry 3 -C - -o $part $u
        if ($LASTEXITCODE -eq 0) { break }
        Remove-Item -LiteralPath $part -ErrorAction SilentlyContinue
    }
    if (-not (Test-Hash $part $algo $hash)) {
        Remove-Item -LiteralPath $part -ErrorAction SilentlyContinue
        throw "download failed or $algo mismatch: $file"
    }
    Move-Item -LiteralPath $part -Destination $dst -Force
    "  ok      $file ($algo verified)"
}
function Test-Done($path, $label) {
    if ((Test-Path -LiteralPath $path) -and -not $Force) { "  present $label (-Force to unpack again)"; return $true }
    $false
}
function Find-7Zip {
    $c = Get-Command 7z.exe -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    foreach ($d in $env:ProgramFiles, ${env:ProgramFiles(x86)}) {
        if ($d -and (Test-Path -LiteralPath (Join-Path $d "7-Zip\7z.exe"))) { return (Join-Path $d "7-Zip\7z.exe") }
    }
    $null
}
function Reset-Dir($dir) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Force $dir | Out-Null
}
function Publish-Dir($tmp, $dir) {
    # unpack into <dir>.tmp first: an interrupted run must not leave a half-filled target behind
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    Move-Item -LiteralPath $tmp -Destination $dir
}
function Expand-Entries($zipPath, $prefix, $dest, [string[]]$names) {
    # names: only these files directly under prefix; otherwise everything under prefix
    $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    $n = 0
    try {
        foreach ($e in $zip.Entries) {
            if (-not $e.FullName.StartsWith($prefix) -or $e.FullName.EndsWith("/")) { continue }
            $rel = $e.FullName.Substring($prefix.Length)
            if ($names -and ($names -notcontains $rel)) { continue }
            $out = Join-Path $dest ($rel -replace "/", "\")
            New-Item -ItemType Directory -Force (Split-Path -Parent $out) | Out-Null
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($e, $out, $true)
            $n++
        }
    }
    finally { $zip.Dispose() }
    if ($names -and $n -ne $names.Count) { throw "expected $($names.Count) files under $prefix in $zipPath, found $n" }
    $n
}
function Find-Python {
    $c = Get-Command python.exe -ErrorAction SilentlyContinue
    if (-not $c -or $c.Source -like "*\WindowsApps\*") { throw "Python 3 for Windows is needed (https://www.python.org/)" }
    $c.Source
}

# ---- components
if ($want -contains "qemu") {
    "== QEMU"
    $dir = Join-Path $RuntimeDir "qemu"
    if (-not (Test-Done (Join-Path $dir "qemu-system-aarch64.exe") "runtime\qemu")) {
        Get-Pinned $QemuFile $QemuUrls SHA512 $QemuSha512
        $7z = Find-7Zip
        if (-not $7z) {
            throw ("7-Zip is needed to unpack the QEMU installer without installing it (https://www.7-zip.org/).`n" +
                "Or run $(Join-Path $CacheDir $QemuFile) yourself and choose $dir as the destination folder.")
        }
        $tmp = "$dir.tmp"
        Reset-Dir $tmp
        & $7z x -y -bso0 -bsp0 "-o$tmp" (Join-Path $CacheDir $QemuFile)
        if ($LASTEXITCODE -ne 0) { throw "7-Zip failed on $QemuFile" }
        Get-ChildItem -LiteralPath $tmp -Force | Where-Object { $_.Name -like '$*' } | Remove-Item -Recurse -Force
        if (-not (Test-Path -LiteralPath (Join-Path $tmp "qemu-system-aarch64.exe"))) { throw "qemu-system-aarch64.exe not found after unpacking" }
        Publish-Dir $tmp $dir
        "  done    runtime\qemu"
    }
}

if ($want -contains "netsimd") {
    "== netsimd"
    $dir = Join-Path $RuntimeDir "netsimd"
    if (-not (Test-Done (Join-Path $dir "netsimd.exe") "runtime\netsimd")) {
        Get-Pinned $EmuFile $EmuUrls SHA256 $EmuSha256
        $tmp = "$dir.tmp"
        Reset-Dir $tmp
        $n = Expand-Entries (Join-Path $CacheDir $EmuFile) "emulator/" $tmp $NetsimFiles
        Publish-Dir $tmp $dir
        "  done    runtime\netsimd ($n files)"
    }
}

if ($want -contains "frida") {
    "== Frida $FridaVer"
    $dir = Join-Path $RuntimeDir "frida15"
    New-Item -ItemType Directory -Force $dir | Out-Null
    $py = Find-Python
    foreach ($f in $Frida) {
        $out = Join-Path $dir $f.out
        if (Test-Done $out "runtime\frida15\$($f.out)") { continue }
        Get-Pinned $f.file @("https://github.com/frida/frida/releases/download/$FridaVer/$($f.file)") SHA256 $f.sha256
        & $py -I -c "import lzma,shutil,sys; shutil.copyfileobj(lzma.open(sys.argv[1]), open(sys.argv[2], 'wb'))" (Join-Path $CacheDir $f.file) "$out.part"
        if ($LASTEXITCODE -ne 0) { throw "unpacking $($f.file) failed" }
        Move-Item -LiteralPath "$out.part" -Destination $out -Force
        "  done    runtime\frida15\$($f.out)"
    }
    $venv = Join-Path $RuntimeDir "frida15-venv"
    $vpy = Join-Path $venv "Scripts\python.exe"
    if (-not (Test-Done $vpy "runtime\frida15-venv")) {
        & $py -m venv $venv
        if ($LASTEXITCODE -ne 0) { throw "python -m venv failed" }
        & $vpy -m pip install --disable-pip-version-check -q "frida==$FridaVer"
        if ($LASTEXITCODE -ne 0) {
            Remove-Item -LiteralPath $venv -Recurse -Force -ErrorAction SilentlyContinue
            throw "pip install frida==$FridaVer failed"
        }
        "  done    runtime\frida15-venv (frida $FridaVer)"
    }
}

if ($want -contains "phone") {
    "== Android system image"
    $dir = Join-Path $RuntimeDir "phone\sdk\system-images\android-34\google_apis\x86_64"
    if (-not (Test-Done (Join-Path $dir "system.img") "runtime\phone\sdk\...\x86_64")) {
        Get-Pinned $SysFile $SysUrls SHA256 $SysSha256
        # the archive holds files over 4 GB (ZIP64), which ZipArchive of .NET Framework cannot read: use tar.exe
        $tmp = "$dir.tmp"
        Reset-Dir $tmp
        & (Join-Path $env:SystemRoot "System32\tar.exe") -xf (Join-Path $CacheDir $SysFile) -C $tmp
        if ($LASTEXITCODE -ne 0) { throw "unpacking $SysFile failed" }
        Publish-Dir (Join-Path $tmp "x86_64") $dir
        Remove-Item -LiteralPath $tmp -Recurse -Force
        "  done    runtime\phone\sdk\...\x86_64 ($((Get-ChildItem -LiteralPath $dir -Recurse -File).Count) files)"
    }
}

if ($want -contains "prebuilt") {
    "== prebuilt package ($Repo)"
    $api = if ($Tag) { "https://api.github.com/repos/$Repo/releases/tags/$Tag" } else { "https://api.github.com/repos/$Repo/releases/latest" }
    $rel = $null
    try { $rel = Invoke-RestMethod -Uri $api -Headers @{ "User-Agent" = "vclova-desk-fetch" } }
    catch { Write-Warning "no release found ($api): build kernel and libraries with WSL instead (docs/build.md)" }
    if ($rel) {
        $zipAsset = $rel.assets | Where-Object { $_.name -like "vclova-desk-prebuilt-*.zip" } | Select-Object -First 1
        $shaAsset = $rel.assets | Where-Object { $_.name -eq "$($zipAsset.name).sha256" } | Select-Object -First 1
        if (-not $zipAsset -or -not $shaAsset) { throw "release $($rel.tag_name) has no prebuilt package with .sha256" }
        $zipPath = Join-Path $RuntimeDir $zipAsset.name
        $shaPath = "$zipPath.sha256"
        & $curl -fsSL -o $shaPath $shaAsset.browser_download_url
        if ($LASTEXITCODE -ne 0) { throw "download failed: $($shaAsset.name)" }
        $hash = ([System.IO.File]::ReadAllText($shaPath).Trim() -split "\s+")[0].ToLower()
        if (Test-Hash $zipPath SHA256 $hash) { "  cached  $($zipAsset.name)" }
        else {
            "  get     $($zipAsset.browser_download_url)"
            & $curl -fL --retry 3 -o $zipPath $zipAsset.browser_download_url
            if ($LASTEXITCODE -ne 0 -or -not (Test-Hash $zipPath SHA256 $hash)) { throw "download failed or SHA-256 mismatch: $($zipAsset.name)" }
            "  ok      $($zipAsset.name) (SHA256 verified, release $($rel.tag_name))"
        }
    }
}

""
"done. check with:  tools\check-deps.ps1 -All    then build the images with:  .\setup.ps1"
