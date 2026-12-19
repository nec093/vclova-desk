<#
.SYNOPSIS
  Pack the build outputs into the prebuilt release package (maintainers; ASCII-only file).

.DESCRIPTION
  Collects the files that need WSL, the NDK or Mesa to build, so that users can skip
  that build:  kernel\Image, kernel\wlan.ko, ramdisk_overlay\emu\hwcomposer.so,
  ramdisk_overlay\emu\bin\boottune, ramdisk_overlay\emu\gles\**, and empty ext4
  templates for cache / userdata (tools\fsimage.py, made with mke2fs inside WSL).

  Output (dist\):  vclova-desk-prebuilt-<version>.zip and its .sha256
  The zip holds MANIFEST.json (SHA-256 of every file, source commits) and NOTICE.txt.
  Nothing from the device dump and no third-party runtime goes into the package.

.EXAMPLE
  .\tools\package-release.ps1 -Version v0.1.0
#>
param(
    [string]$Version = "",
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
if (-not $Version) { $Version = Invoke-Git describe --tags --always --dirty }
$m = [regex]::Match([System.IO.File]::ReadAllText((Join-Path $root "kernel\build.sh")), 'DESK_COMMIT:-([0-9a-f]{40})')
if (-not $m.Success) { throw "DESK_COMMIT not found in kernel\build.sh" }
$deskCommit = $m.Groups[1].Value

# ---- files (repository-relative, forward slashes)
$files = @("kernel/Image", "kernel/wlan.ko", "ramdisk_overlay/emu/hwcomposer.so", "ramdisk_overlay/emu/bin/boottune")
$gles = Join-Path $root "ramdisk_overlay\emu\gles"
if (-not (Test-Path -LiteralPath $gles)) { throw "not found: $gles (build gles first, docs/build.md)" }
$files += Get-ChildItem -LiteralPath $gles -Recurse -File | ForEach-Object {
    $_.FullName.Substring($root.Length + 1) -replace "\\", "/"
}
foreach ($f in $files) { if (-not (Test-Path -LiteralPath (Join-Path $root $f))) { throw "not found: $f (see docs/build.md)" } }

# ---- empty ext4 templates (same mke2fs options as tools\format_data.py)
$stage = Join-Path $root "work\release"
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $stage "fs") | Out-Null
$templates = @()
foreach ($t in @(@("cache", $CacheMB), @("userdata", $UserdataMB))) {
    $name = "fs/$($t[0])-$($t[1]).fsimg"
    $out = Join-Path $stage $name
    $wslArgs = @("python3", (To-WslPath (Join-Path $root "tools\fsimage.py")), "make", (To-WslPath $out), $t[0], ([int64]$t[1] * 1MB))
    if ($WslDistro) { & wsl.exe -d $WslDistro -- @wslArgs } else { & wsl.exe -- @wslArgs }
    if ($LASTEXITCODE -ne 0) { throw "fsimage.py make failed for $($t[0])" }
    $templates += $name
}

# ---- manifest + notice
$entries = @()
foreach ($f in $files) { $entries += @{ path = $f; src = (Join-Path $root $f) } }
foreach ($f in $templates) { $entries += @{ path = $f; src = (Join-Path $stage $f) } }
$manifest = [ordered]@{
    name = "vclova-desk-prebuilt"; version = $Version; commit = $commit
    kernel_source = [ordered]@{ upstream = "https://github.com/clovadevice/desk"; commit = $deskCommit; patches = "kernel/emu, kernel/build.sh" }
    fs_templates = [ordered]@{ cache_mb = $CacheMB; userdata_mb = $UserdataMB }
    files = @($entries | ForEach-Object {
        [ordered]@{ path = $_.path; size = (Get-Item -LiteralPath $_.src).Length; sha256 = (Get-FileHash -LiteralPath $_.src -Algorithm SHA256).Hash.ToLower() }
    })
}
$enc = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $stage "MANIFEST.json"), ($manifest | ConvertTo-Json -Depth 5), $enc)
$notice = @"
vclova-desk prebuilt package $Version (source commit $commit)

These binaries were built from the vclova-desk repository at the commit above.
No data from the Clova Desk itself is included; the eMMC dump is still required.

kernel/Image, kernel/wlan.ko
  Linux kernel 3.18 (GPL-2.0-only).  Corresponding source:
  https://github.com/clovadevice/desk at commit $deskCommit, with the patches and
  drivers in kernel/emu and the build script kernel/build.sh of vclova-desk.

ramdisk_overlay/emu/gles/*/libEGL_mesa.so.1, libglapi.so.0, swrast_dri.so
  Mesa 19.3.5 (MIT license), https://archive.mesa3d.org/
  Patches: gles/patch_mesa.sh of vclova-desk.

ramdisk_overlay/emu/gles/*/libGLES_mesa_shim.so, ramdisk_overlay/emu/hwcomposer.so,
ramdisk_overlay/emu/bin/boottune, fs/*.fsimg
  vclova-desk (MIT license, see LICENSE in the repository).
"@
[System.IO.File]::WriteAllText((Join-Path $stage "NOTICE.txt"), ($notice -replace "`r?`n", "`r`n"), $enc)
$entries += @{ path = "MANIFEST.json"; src = (Join-Path $stage "MANIFEST.json") }
$entries += @{ path = "NOTICE.txt"; src = (Join-Path $stage "NOTICE.txt") }

# ---- zip (entry names with forward slashes)
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force $dist | Out-Null
$zipName = "vclova-desk-prebuilt-$Version.zip"
$zipPath = Join-Path $dist $zipName
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($e in $entries) {
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $e.src, $e.path, [System.IO.Compression.CompressionLevel]::Optimal)
    }
}
finally { $zip.Dispose() }
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLower()
[System.IO.File]::WriteAllText("$zipPath.sha256", "$hash  $zipName`n", $enc)

""
"package : $zipPath ($([math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)) MB)"
"sha256  : $hash"
"files   : $($entries.Count)"
if ($dirty) { Write-Warning "built from a working tree with uncommitted changes" }
"next    : attach the .zip and .zip.sha256 to the GitHub release $Version (docs/release.md)"
