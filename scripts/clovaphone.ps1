# Virtual smartphone (Android Emulator / AVD) that runs the real NAVER CLOVA app.  Keep this file ASCII-only.
#   clovaphone.ps1            start the phone on the netsimd of the Clova Desk, install the app when missing, open it
#   clovaphone.ps1 -Pair      the same, and put the Clova Desk into pairing mode (the first setup screen) without a reboot.
#                             An already configured Desk is set up again; its data is not wiped beforehand.
#   clovaphone.ps1 -Stop      shut the phone down
#   clovaphone.ps1 -Wipe      start with an empty phone (removes the NAVER login and the app)
# Needs: the Clova Desk running with -Bluetooth netsim (default), the Android SDK (emulator, platform-tools),
#        runtime\phone\sdk\...\x86_64 (system image "Android 14 Google APIs x86_64", runs arm64 apps by translation)
#        and the .xapk of com.naver.nozzle in runtime\.
param(
    [switch]$Pair,
    [switch]$Stop,
    [switch]$Wipe,
    [switch]$Headless,              # no phone window (tests)
    [int]$Port = 5580,              # console port, adb = port + 1.  5554 / 5555 would clash with the Desk's adb forward
    [int]$MemoryMB = 4096,
    [string]$Sdk = ""               # default: ANDROID_HOME, else %LOCALAPPDATA%\Android\Sdk
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$package = "com.naver.nozzle"
$serial = "emulator-$Port"

if (-not $Sdk) { $Sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA "Android\Sdk" } }
$emulator = Join-Path $Sdk "emulator\emulator.exe"
$adb = Join-Path $Sdk "platform-tools\adb.exe"
foreach ($f in $emulator, $adb) { if (-not (Test-Path -LiteralPath $f)) { throw "not found: $f (install the Android SDK or pass -Sdk)" } }

# adb writes progress to stderr, which Windows PowerShell would turn into a terminating error
function Invoke-Adb {
    $ErrorActionPreference = "Continue"
    & $adb -s $serial @args 2>&1 | ForEach-Object { "$_" }
}
function Test-Phone { (Invoke-Adb get-state | Select-Object -First 1) -eq "device" }

if ($Stop) {
    if (Test-Phone) { Invoke-Adb emu kill | Out-Null; "phone: stopping" } else { "phone: not running" }
    exit 0
}

$work = Join-Path $root "work"
$phone = Join-Path $root "runtime\phone"
$sysdir = Join-Path $phone "sdk\system-images\android-34\google_apis\x86_64"
if (-not (Test-Path -LiteralPath (Join-Path $sysdir "system.img"))) {
    throw "system image not found: $sysdir  (unpack x86_64-34_r14.zip of Google's SDK repository there)"
}

# ---- the virtual phone
if (-not (Test-Phone)) {
    # The emulator must use the netsimd of the Clova Desk: only devices on the same netsimd see each other.
    $ini = Join-Path $env:TEMP "netsim.ini"
    $grpc = $null
    if (Test-Path -LiteralPath $ini) {
        $m = [regex]::Match([System.IO.File]::ReadAllText($ini), '(?m)^grpc\.port=(\d+)')
        if ($m.Success) { $grpc = [int]$m.Groups[1].Value }
    }
    if (-not $grpc -or -not (Get-NetTCPConnection -State Listen -LocalPort $grpc -ErrorAction SilentlyContinue)) {
        throw "netsimd is not running: start the Clova Desk first (Bluetooth = netsim)"
    }

    $avdHome = Join-Path $phone "avd"
    $avd = Join-Path $avdHome "clova_phone.avd"
    if (-not (Test-Path -LiteralPath (Join-Path $avd "config.ini"))) {
        New-Item -ItemType Directory -Force $avd | Out-Null
        $enc = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText((Join-Path $avdHome "clova_phone.ini"),
            "avd.ini.encoding=UTF-8`npath=$avd`ntarget=android-34`n", $enc)
        [System.IO.File]::WriteAllText((Join-Path $avd "config.ini"), (@(
            "AvdId=clova_phone", "avd.ini.displayname=Clova phone", "avd.ini.encoding=UTF-8",
            "PlayStore.enabled=no", "abi.type=x86_64", "hw.cpu.arch=x86_64", "hw.cpu.ncore=4",
            "tag.id=google_apis", "tag.display=Google APIs", "target=android-34",
            "image.sysdir.1=$sysdir\",
            "hw.ramSize=$MemoryMB", "vm.heapSize=512", "disk.dataPartition.size=8G",
            "hw.lcd.width=1080", "hw.lcd.height=2160", "hw.lcd.density=420", "hw.initialOrientation=portrait",
            "hw.gpu.enabled=yes", "hw.gpu.mode=auto", "hw.keyboard=yes", "hw.mainKeys=no",
            "hw.gps=yes", "hw.audioInput=no", "hw.camera.back=none", "hw.camera.front=none",
            "showDeviceFrame=no", "fastboot.forceColdBoot=yes") -join "`n") + "`n", $enc)
    }

    # a cold boot every time: a snapshot would restore a Bluetooth stack that netsimd does not know
    $opts = @("-avd", "clova_phone", "-sysdir", "`"$sysdir`"", "-port", "$Port", "-no-snapshot", "-no-boot-anim", "-no-metrics",
        "-packet-streamer-endpoint", "localhost:$grpc")
    if ($Headless) { $opts += "-no-window" }
    if ($Wipe) { $opts += "-wipe-data" }
    $env:ANDROID_AVD_HOME = $avdHome
    $p = Start-Process -FilePath $emulator -ArgumentList $opts -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $work "phone.log") -RedirectStandardError (Join-Path $work "phone.err.log")
    "phone: starting ($serial, netsimd localhost:$grpc)"
    $until = (Get-Date).AddMinutes(6)
    while ((Invoke-Adb shell getprop sys.boot_completed | Select-Object -Last 1) -ne "1") {
        if ($p.HasExited) { throw "the Android Emulator ended (exit code $($p.ExitCode)), see work\phone.log" }
        if ((Get-Date) -gt $until) { throw "the phone did not finish booting, see work\phone.log" }
        Start-Sleep -Seconds 2
    }
    "phone: booted"
}

# ---- the Clova Desk: pairing mode
if ($Pair) {
    $src = [System.IO.File]::ReadAllText((Join-Path $root "src\manager\core.cs"), [System.Text.Encoding]::UTF8)
    $src += "`nnamespace ClovaEmu { public static class DeskShell { public static string Run(string c, int t) { return Emu.SerialRun(c, t); } } }"
    Add-Type -TypeDefinition $src -Language CSharp -ReferencedAssemblies System.Web.Extensions, System.Numerics, System.Security, System.IO.Compression
    # The app asks NAVER for the authorization code in the name of the client id that the Desk reports over
    # Bluetooth, so the Desk must report its own one (ai.clova.cdk.service, DevInfo.DESK_KO_CLOVA_CLIENT_ID) and not
    # the placeholder that server_ctl.sh writes for the dummy server.  The service has to be restarted to notice.
    $clientId = "80b20025d7aaf44a20f193851fe00354"
    $pref = "/data/data/ai.clova.cdk.service/shared_prefs/Server.xml"
    # Pointed at the dummy server (-DummyServerUrl)?  Then the Desk asks it for its token during the setup.
    $dummy = ([ClovaEmu.DeskShell]::Run("grep -c 10.0.3.2 $pref 2>/dev/null", 15) -match '(?m)^[1-9]')
    if ($dummy -and -not (Get-NetTCPConnection -State Listen -LocalPort 8443 -ErrorAction SilentlyContinue)) {
        Write-Warning "the Desk uses the dummy server, which is not running (port 8443): start it in VClovaDesk.exe first"
    }
    # sed -i makes a new file owned by root: give it back to the Clova service (uid system), as server_ctl.sh writes it,
    # otherwise the service cannot read it and falls back to the real (discontinued) auth.clova.ai
    $own = "chown 1000:1000 $pref; chmod 660 $pref; chcon u:object_r:system_app_data_file:s0 $pref"
    [ClovaEmu.DeskShell]::Run("if grep -q emu-client $pref; then sed -i s/emu-client/$clientId/ $pref; $own; kill `$(pidof ai.clova.cdk.service); sleep 5; fi", 40) | Out-Null
    # The wizard fails (error 3) when the network that the app sends is already saved on the Desk: forget the current AP
    $ap = Join-Path $root "work\wifi_ap.txt"
    $ssid = if (Test-Path -LiteralPath $ap) { @(Get-Content -LiteralPath $ap -Encoding UTF8)[0] } else { "ClovaEmu" }
    $hex = -join ([System.Text.Encoding]::UTF8.GetBytes($ssid) | ForEach-Object { $_.ToString("x2") })
    [ClovaEmu.DeskShell]::Run("sh /emu/ap_ctl.sh forget $hex", 150) | Out-Null
    # "launch_app?status=0" is how the system opens the wizard after the first boot; a plain start does not advertise
    [ClovaEmu.DeskShell]::Run("am force-stop ai.clova.app.friendssetupwizard; am start -a android.intent.action.VIEW -d 'clovasetup://launch_app?status=0'", 40) | Out-Null
    $until = (Get-Date).AddSeconds(90)
    while ([ClovaEmu.DeskShell]::Run("dumpsys bluetooth_manager | grep -c 'Service 000001e0'", 30) -notmatch '(?m)^\s*[1-9]') {
        if ((Get-Date) -gt $until) { throw "the Clova Desk did not enter pairing mode (is its Bluetooth on?)" }
        Start-Sleep -Seconds 1
    }
    "desk: pairing mode"
}

# ---- the app: only the parts of the .xapk that this phone needs, unmodified
if (-not (Invoke-Adb shell pm path $package | Where-Object { $_ -like "package:*" })) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $want = "$package.apk", "config.arm64_v8a.apk", "config.xxhdpi.apk", "config.ko.apk", "config.ja.apk", "config.en.apk"
    $dir = Join-Path $phone "apk"
    New-Item -ItemType Directory -Force $dir | Out-Null
    $xapk = $null
    foreach ($f in Get-ChildItem -LiteralPath (Join-Path $root "runtime") -Filter *.xapk) {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($f.FullName)
        try {
            if (-not $zip.GetEntry("$package.apk")) { continue }
            $xapk = $f.Name
            foreach ($n in $want) {
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($n), (Join-Path $dir $n), $true)
            }
        } finally { $zip.Dispose() }
        break
    }
    if (-not $xapk) { throw "no .xapk with $package in $root" }
    "app: installing"
    $out = Invoke-Adb install-multiple -r @($want | ForEach-Object { Join-Path $dir $_ })
    if (-not ($out | Where-Object { $_ -match "^Success" })) { throw "installation failed: $($out -join ' / ')" }
}

# The app searches with classic discovery, which needs the permissions and the location switch.
foreach ($perm in "ACCESS_FINE_LOCATION", "ACCESS_COARSE_LOCATION", "BLUETOOTH_SCAN", "BLUETOOTH_CONNECT") {
    Invoke-Adb shell pm grant $package "android.permission.$perm" | Out-Null
}
Invoke-Adb shell cmd location set-location-enabled true | Out-Null
Invoke-Adb shell svc bluetooth enable | Out-Null
Invoke-Adb shell am start -n "$package/.launcher.IntroActivity" | Out-Null
"app: opened"
