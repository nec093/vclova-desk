<#
.SYNOPSIS
  Make the release package VClovaDesk-<version>-win64.zip (maintainers; ASCII-only file).

.DESCRIPTION
  The package is what users download: they unpack it and start VClovaDesk.exe, which sets up
  the rest (QEMU, netsimd, the images from their own dump).  It holds
    VClovaDesk.exe                         built from src\manager (scripts\build.ps1)
    kernel\Image, kernel\wlan.ko           built in WSL (docs/build.md)
    ramdisk_overlay\ (+ emu\gles, emu\hwcomposer.so, emu\bin\boottune built with the NDK)
    images\template\*.fsimg                empty ext4 for cache / userdata (mke2fs inside WSL)
    scripts\, tools\, docs\, README.md, LICENSE, runtime\README.md, img\README.md
    MANIFEST.json (SHA-256 of the binaries, source commits), NOTICE.txt (licenses, corresponding source)
  Not included: sources (they are on GitHub), third-party runtime, device data, certificates.

  Output (dist\): the zip and its .sha256.  The version is the one in src\manager\app.cs.

.EXAMPLE
  .\scripts\package-release.ps1
#>
param(
    [int]$CacheMB = 256,
    [int]$UserdataMB = 8192,
    [string]$WslDistro = "",
    [switch]$AllowDirty
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

function Invoke-Git { $r = & git -C $root @args; if ($LASTEXITCODE -ne 0) { throw "git $args failed" }; $r }
function To-WslPath([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p)
    "/mnt/" + $full.Substring(0, 1).ToLower() + ($full.Substring(2) -replace "\\", "/")
}

$commit = Invoke-Git rev-parse HEAD
$dirty = Invoke-Git status --porcelain --untracked-files=no
if ($dirty -and -not $AllowDirty) { throw "the working tree has uncommitted changes: commit first (or -AllowDirty)" }
$m = [regex]::Match([System.IO.File]::ReadAllText((Join-Path $root "src\manager\app.cs")), 'const string Version = "([^"]+)"')
if (-not $m.Success) { throw "Version not found in src\manager\app.cs" }
$version = "v" + $m.Groups[1].Value
$m = [regex]::Match([System.IO.File]::ReadAllText((Join-Path $root "kernel\build.sh")), 'DESK_COMMIT:-([0-9a-f]{40})')
if (-not $m.Success) { throw "DESK_COMMIT not found in kernel\build.sh" }
$deskCommit = $m.Groups[1].Value

# ---- the exe
& (Join-Path $PSScriptRoot "build.ps1") | Out-Host

# ---- binaries built outside this script (repository-relative, forward slashes)
$binaries = @("kernel/Image", "kernel/wlan.ko", "ramdisk_overlay/emu/hwcomposer.so", "ramdisk_overlay/emu/bin/boottune")
$gles = Join-Path $root "ramdisk_overlay\emu\gles"
if (-not (Test-Path -LiteralPath $gles)) { throw "not found: $gles (build gles first, docs/build.md)" }
$binaries += Get-ChildItem -LiteralPath $gles -Recurse -File | ForEach-Object { $_.FullName.Substring($root.Length + 1) -replace "\\", "/" }
foreach ($f in $binaries) { if (-not (Test-Path -LiteralPath (Join-Path $root $f))) { throw "not found: $f (see docs/build.md)" } }

# ---- empty ext4 templates (same mke2fs options as tools\format_data.py)
$stage = Join-Path $root "work\release"
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $stage "images\template") | Out-Null
$src = @{}
foreach ($f in $binaries) { $src[$f] = Join-Path $root $f }
foreach ($t in @(@("cache", $CacheMB), @("userdata", $UserdataMB))) {
    $name = "images/template/$($t[0])-$($t[1]).fsimg"
    $out = Join-Path $stage ($name -replace "/", "\")
    $wslArgs = @("python3", (To-WslPath (Join-Path $root "tools\fsimage.py")), "make", (To-WslPath $out), $t[0], ([int64]$t[1] * 1MB))
    if ($WslDistro) { & wsl.exe -d $WslDistro -- @wslArgs } else { & wsl.exe -- @wslArgs }
    if ($LASTEXITCODE -ne 0) { throw "fsimage.py make failed for $($t[0])" }
    $binaries += $name
    $src[$name] = $out
}

# ---- files from the repository that the package needs (not the sources)
$keep = '^(README\.md|LICENSE|docs/.*|scripts/.*|tools/.*|ramdisk_overlay/.*|runtime/README\.md|img/README\.md)$'
$drop = '^scripts/package-release\.ps1$'
$tracked = @(Invoke-Git ls-files --cached --others --exclude-standard | Where-Object { Test-Path -LiteralPath (Join-Path $root $_) } | Where-Object { $_ -match $keep -and $_ -notmatch $drop })

# ---- manifest + notice
$manifest = [ordered]@{
    name = "VClovaDesk"; version = $version; commit = $commit
    kernel_source = [ordered]@{ upstream = "https://github.com/clovadevice/desk"; commit = $deskCommit; patches = "kernel/emu, kernel/build.sh" }
    fs_templates = [ordered]@{ cache_mb = $CacheMB; userdata_mb = $UserdataMB }
    exe = [ordered]@{ path = "VClovaDesk.exe"; sha256 = (Get-FileHash -LiteralPath (Join-Path $root "VClovaDesk.exe") -Algorithm SHA256).Hash.ToLower() }
    binaries = @($binaries | ForEach-Object {
        [ordered]@{ path = $_; size = (Get-Item -LiteralPath $src[$_]).Length; sha256 = (Get-FileHash -LiteralPath $src[$_] -Algorithm SHA256).Hash.ToLower() }
    })
}
$enc = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $stage "MANIFEST.json"), ($manifest | ConvertTo-Json -Depth 5), $enc)
$notice = @"
VClovaDesk $version (source commit $commit)
https://github.com/nec093/vclova-desk

VClovaDesk.exe, scripts, tools, ramdisk_overlay, images/template/*.fsimg,
ramdisk_overlay/emu/gles/*/libGLES_mesa_shim.so, ramdisk_overlay/emu/hwcomposer.so,
ramdisk_overlay/emu/bin/boottune
  vclova-desk, MIT license (LICENSE).  Sources: the repository above at the commit above.

kernel/Image, kernel/wlan.ko
  Linux kernel 3.18, GPL-2.0-only.  Corresponding source:
  https://github.com/clovadevice/desk at commit $deskCommit, with the patches and
  drivers in kernel/emu and the build script kernel/build.sh of the repository above.

ramdisk_overlay/emu/gles/*/libEGL_mesa.so.1, libglapi.so.0, swrast_dri.so
  Mesa 19.3.5, MIT license, https://archive.mesa3d.org/  (patches: gles/patch_mesa.sh)

Not included: QEMU, netsimd, Frida and the Android system image (downloaded from their
official sources at setup), and any data of the Clova Desk itself (the eMMC dump is yours).
"@
[System.IO.File]::WriteAllText((Join-Path $stage "NOTICE.txt"), ($notice -replace "`r?`n", "`r`n"), $enc)

$entries = New-Object System.Collections.ArrayList
foreach ($f in $tracked) { [void]$entries.Add(@($f, (Join-Path $root $f))) }
foreach ($f in $binaries) { [void]$entries.Add(@($f, $src[$f])) }
foreach ($f in "VClovaDesk.exe") { [void]$entries.Add(@($f, (Join-Path $root $f))) }
foreach ($f in "MANIFEST.json", "NOTICE.txt") { [void]$entries.Add(@($f, (Join-Path $stage $f))) }

# ---- zip: everything under VClovaDesk\ (entry names with forward slashes)
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force $dist | Out-Null
$zipName = "VClovaDesk-$version-win64.zip"
$zipPath = Join-Path $dist $zipName
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($e in $entries) {
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $e[1], "VClovaDesk/" + $e[0], [System.IO.Compression.CompressionLevel]::Optimal)
    }
}
finally { $zip.Dispose() }
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLower()
[System.IO.File]::WriteAllText("$zipPath.sha256", "$hash  $zipName`n", $enc)

""
"package : $zipPath ($([math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)) MB, $($entries.Count) files)"
"sha256  : $hash"
if ($dirty) { Write-Warning "built from a working tree with uncommitted changes" }
"next    : attach the .zip and .zip.sha256 to the GitHub release $version (docs/release.md)"
