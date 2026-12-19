<#
.SYNOPSIS
  Start the LINE Clova Desk (IF-S700N) emulator.

.DESCRIPTION
  NOTE: keep this file ASCII-only. Windows PowerShell 5.1 reads BOM-less files
  as ANSI, and multi-byte comments can swallow the following line.
  (Japanese documentation: README.md)

  Boots, on QEMU's generic ARM64 "virt" machine, the kernel rebuilt from the
  Clova Desk kernel source (kernel\Image) with the disk assembled from the
  real eMMC dump (images\emmc.img).

  - Screen : QEMU window (ramfb, 1024x600); -Display vnc shows it inside the new manager instead
  - Touch  : left click / drag in the window (right click = BACK, middle = HOME)
  - Serial : this terminal (root shell). Ctrl+A then X quits QEMU.
  - Audio  : played on the default Windows output device (VClovaDesk.exe --audio-bridge).
             -Mic also feeds the default recording device to the guest microphone.
  - Logcat : written live to work\logcat.log and shown in a separate window
             (tools\logview.ps1; -NoLogWindow to disable)
  - Wi-Fi  : simulated access point (mac80211_hwsim).  SSID / WPA2 passphrase: -ApSsid,
             -ApPassword, or work\wifi_ap.txt (line 1 SSID, line 2 passphrase; written by the
             manager).  Default: open network "ClovaEmu".
  - Bluetooth: HCI goes to netsimd (runtime\netsimd\netsimd.exe, the Android Emulator's virtual
             controller with RootCanal inside; started here when nothing listens on its port).
             Other virtual devices on the same netsimd share the "air" (LE and Classic).
  - Clova servers: the authorization / CIC servers are pointed at the manager's dummy server
             (https://10.0.3.2:8443/ = the PC's port 8443); see -DummyServerUrl.
  - Network: Android's traffic is captured to work\net.pcap (Wireshark, or the manager's
             network log tab)
  - GUI    : VClovaDesk.exe (live screen, start / stop, switches, logs, root shell)

.EXAMPLE
  .\scripts\run.ps1
  .\scripts\run.ps1 -Headless -SerialLog work\serial.log
#>
param(
    [int]$Cpus = 4,                 # the real MSM8953 has 8, but 4 boot twice as fast: every TLB flush stops all virtual CPUs
    [int]$MemoryMB = 3072,
    [int]$AdbPort = 5555,
    [switch]$Headless,              # no window (serial / manager only)
    [ValidateSet("window", "vnc")]
    [string]$Display = "window",    # window: QEMU's own window; vnc: no window, the screen is served on
                                    # 127.0.0.1:$VncPort for VClovaDesk.exe
    [int]$VncPort = 5957,           # 5900 or higher
    [string]$SerialLog = "",        # write serial output to this file (for background runs)
    [int]$SerialTcpPort = 0,        # with -SerialLog: also expose the serial console on 127.0.0.1:<port>
    [int]$QmpPort = 4557,           # QMP control socket on 127.0.0.1:<port> (manager, tools\screenshot.py); 0 = none
    [string]$NetLog = "",           # packet capture of Android's network (default: work\net.pcap; "none" = off)
    [string]$LogcatLog = "",        # Android logcat is streamed to this file (default: work\logcat.log)
    [switch]$NoLogWindow,           # do not open the live log viewer window(s)
    [int]$AudioPort = 4558,         # guest playback PCM on 127.0.0.1:<port>, microphone on <port>+1
    [switch]$NoAudio,               # do not start the host audio bridge
    [switch]$Mic,                   # let the guest hear the default Windows recording device
    [ValidateSet("wifi", "eth")]
    [string]$Network = "wifi",      # wifi: Android uses the virtual Wi-Fi; eth: wired eth0, no Wi-Fi
    [string]$ApSsid = "",           # SSID of the virtual access point (default: work\wifi_ap.txt, else "ClovaEmu")
    [string]$ApPassword = "",       # WPA2 passphrase, 8-63 characters (default: work\wifi_ap.txt, else open network)
    [ValidateSet("netsim", "builtin", "off")]
    [string]$Bluetooth = "netsim",  # netsim: controller = netsimd on the PC; builtin: controller without radio in the kernel;
                                    # off: Android starts without its Bluetooth service
    [int]$NetsimHciPort = 6402,     # netsimd: HCI (H4 over TCP) on 127.0.0.1:<port>
    [int]$NetsimHttpPort = 7681,    # netsimd: HTTP API (http://127.0.0.1:<port>/v1/devices)
    [string]$DummyServerUrl = "https://10.0.3.2:8443/",   # the Clova software (authorization + CIC) is pointed here at boot unless
                                                         # settings exist already; the manager runs the server. "" = built-in (real) servers
    [switch]$NoBluetooth,           # same as -Bluetooth off
    [ValidateSet("stock", "mesa")]
    [string]$Gles = "mesa",         # mesa: Mesa softpipe mounted over the built-in renderer at boot (GLES 1.x / 2.0 / 3.x;
                                    #       WebView needs it; see gles\README.md)
                                    # stock: Android's built-in software renderer only (GLES 1.x; WebView stays white)
    [ValidateSet("", "data", "full")]
    [string]$Wipe = "",             # factory reset at this boot: data = userdata + cache (ART cache kept), full = everything
    [string]$Disk = "",             # default: images\emmc.img
    [string]$ExtraAppend = "",      # appended to the kernel command line
    [string[]]$ExtraQemuArgs = @(),
    [switch]$Snapshot               # discard disk writes (boot from the same state every time)
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$qemu = Join-Path $root "runtime\qemu\qemu-system-aarch64.exe"
$kernel = Join-Path $root "kernel\Image"
$ramdisk = Join-Path $root "images\ramdisk-emu.cpio.gz"
if (-not $Disk) { $Disk = Join-Path $root "images\emmc.img" }
if (-not $LogcatLog) {
    New-Item -ItemType Directory -Force (Join-Path $root "work") | Out-Null
    $LogcatLog = Join-Path $root "work\logcat.log"
}
if (-not $NetLog) { $NetLog = Join-Path $root "work\net.pcap" }

foreach ($f in @($qemu, $kernel, $ramdisk, $Disk)) {
    if (-not (Test-Path -LiteralPath $f)) { throw "not found: $f  (see README.md for setup)" }
}

# ro.kernel.qemu tells Android that there is no GPU: the EGL loader (atoi) and HWUI (getInt)
# then use the software GLES 1.x renderer and CPU drawing.  SystemServer additionally skips the
# Bluetooth service when the value is exactly the string "1", which makes BluetoothAdapter null
# and crashes the Clova setup app.  "01" is still 1 for the two numeric checks but not for that
# string comparison, so the Bluetooth service exists.  The chip is kernel\emu\emubt.c, which
# passes HCI to netsimd on the PC (emubt.host=) or answers itself (no radio, nothing is ever found).
if ($NoBluetooth) { $Bluetooth = "off" }
$qemuArg = if ($Bluetooth -eq "off") { "qemu=1" } else { "qemu=01" }

function Test-Listening([int]$Port) {
    [bool](Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue)
}

# Bluetooth controller on the PC.  netsimd is started unless something with devices already
# listens on the HCI port (an Android Studio emulator's netsimd, for example, which is then shared).
# It ends by itself a few seconds after its last device has gone, so nothing has to stop it.
$btAppend = ""
$netsimHold = $null
if ($Bluetooth -eq "netsim") {
    $netsimd = Join-Path $root "runtime\netsimd\netsimd.exe"
    if (Test-Listening $NetsimHciPort) {
        # A netsimd without devices is one of ours on its way out (previous run): let it finish
        # and start a fresh one, so that the addresses below are the same on every start.
        $idle = $false
        try {
            $devs = @((Invoke-RestMethod -Uri "http://127.0.0.1:$NetsimHttpPort/v1/devices" -TimeoutSec 3).devices)
            $idle = (@($devs | Where-Object { $_ -and -not $_.builtin }).Count -eq 0)
        } catch { }
        if ($idle) { for ($i = 0; $i -lt 80 -and (Test-Listening $NetsimHciPort); $i++) { Start-Sleep -Milliseconds 250 } }
    }
    if (-not (Test-Listening $NetsimHciPort)) {
        if (Test-Path -LiteralPath $netsimd) {
            $nsLog = Join-Path $root "work\netsimd.log"
            Start-Process -FilePath $netsimd -WindowStyle Hidden -RedirectStandardError $nsLog `
                -RedirectStandardOutput (Join-Path $root "work\netsimd.out") -ArgumentList @(
                    "--logtostderr", "--hci-port", "$NetsimHciPort", "--http-port", "$NetsimHttpPort",
                    "--startup-timeout", "60000", "--idle-shutdown-timeout", "5000") | Out-Null
            for ($i = 0; $i -lt 40 -and -not (Test-Listening $NetsimHciPort); $i++) { Start-Sleep -Milliseconds 250 }
            # netsimd numbers its Bluetooth chips from 0 and derives the device address from the
            # number, so the first device would be 00:00:00:00:00:00 - which Bluetooth stacks take
            # for "no address".  Number 0 is taken by this connection that never says anything (a
            # controller that was never reset is invisible); the Clova Desk becomes
            # 01:00:00:00:00:00.  It also keeps netsimd alive for as long as this script runs.
            try {
                $netsimHold = New-Object System.Net.Sockets.TcpClient
                $netsimHold.Connect("127.0.0.1", $NetsimHciPort)
                Start-Sleep -Milliseconds 300
            } catch { Write-Warning "cannot connect to netsimd on 127.0.0.1:$NetsimHciPort" }
        }
        else { Write-Warning "runtime\netsimd\netsimd.exe not found: Bluetooth uses the built-in controller unless something listens on 127.0.0.1:$NetsimHciPort" }
    }
    # 10.0.2.2 is the PC's 127.0.0.1 as seen through QEMU's user network (management NIC)
    $btAppend = "emubt.host=10.0.2.2:$NetsimHciPort"
}

# Virtual Wi-Fi access point: the guest gets the SSID and the WPA2 PSK hex encoded.
if (-not $ApSsid) {
    $apFile = Join-Path $root "work\wifi_ap.txt"
    if (Test-Path -LiteralPath $apFile) {
        $apLines = @(Get-Content -LiteralPath $apFile -Encoding UTF8)
        if ($apLines.Count -ge 1) { $ApSsid = $apLines[0] }
        if ($apLines.Count -ge 2) { $ApPassword = $apLines[1] }
    }
}
if (-not $ApSsid) { $ApSsid = "ClovaEmu"; $ApPassword = "" }
$utf8 = New-Object System.Text.UTF8Encoding($false)
$ssidBytes = $utf8.GetBytes($ApSsid)
if ($ssidBytes.Length -gt 32) { throw "the SSID is longer than 32 bytes" }
$apPskHex = ""
if ($ApPassword) {
    if ($ApPassword.Length -lt 8 -or $ApPassword.Length -gt 63) { throw "the Wi-Fi passphrase must have 8 to 63 characters" }
    # WPA2 PSK = PBKDF2-HMAC-SHA1(passphrase, SSID, 4096 rounds, 32 bytes)
    $hmac = New-Object System.Security.Cryptography.HMACSHA1 (, $utf8.GetBytes($ApPassword))
    $psk = New-Object byte[] 40
    foreach ($blk in 1, 2) {
        $u = $hmac.ComputeHash([byte[]]($ssidBytes + [byte[]](0, 0, 0, $blk)))
        $x = [byte[]]$u.Clone()
        for ($i = 1; $i -lt 4096; $i++) {
            $u = $hmac.ComputeHash($u)
            for ($j = 0; $j -lt 20; $j++) { $x[$j] = $x[$j] -bxor $u[$j] }
        }
        [Array]::Copy($x, 0, $psk, ($blk - 1) * 20, 20)
    }
    $apPskHex = -join ($psk[0..31] | ForEach-Object { $_.ToString("x2") })
}
$apAppend = "emuhwsim.ap_ssid=" + (-join ($ssidBytes | ForEach-Object { $_.ToString("x2") }))
if ($apPskHex) { $apAppend += " emuhwsim.ap_psk=$apPskHex" }

# Factory reset: one-shot request, see ramdisk_overlay\emu\wipe.sh
$wipeAppend = ""
if ($Wipe) {
    $wipeAppend = "androidboot.emu_wipe=" + [Guid]::NewGuid().ToString("N").Substring(0, 12)
    if ($Wipe -eq "full") { $wipeAppend += ",full" }
}

# Derived from the real boot.img command line, adapted to QEMU virt
$append = @(
    "console=ttyAMA0,115200"
    "earlycon=pl011,0x09000000"
    "androidboot.console=ttyAMA0"
    "androidboot.hardware=qcom"                         # same init.qcom.rc / fstab.qcom as the device
    "androidboot.bootdevice=a000000.virtio_mmio"        # /dev/block/bootdevice -> the virtio disk
    "androidboot.serialno=CLOVAEMU0001"
    "buildvariant=user"
    $qemuArg                                            # ro.kernel.qemu: software GLES, no HWUI (see above)
    "emu_selinux_permissive"                            # see kernel\emu\apply.py
    "androidboot.emu_net=$Network"                      # see ramdisk_overlay\emu_fixup.sh
    "androidboot.emu_gles=$Gles"                        # ramdisk_overlay\emu_fixup.sh (GLES section)
    $apAppend                                           # kernel\emu\emuhwsim.c, ramdisk_overlay\emu\ap_run.sh
    $btAppend                                           # kernel\emu\emubt.c
    $wipeAppend
    $(if ($DummyServerUrl) { "androidboot.emu_server=$DummyServerUrl" })
    "loglevel=7"
    $ExtraAppend
) -ne "" -join " "

$driveOpts = "if=none,id=emmc,format=raw,file=" + ($Disk -replace ",", ",,")
if ($Snapshot) { $driveOpts += ",snapshot=on" }

$qargs = @(
    "-machine", "virt,gic-version=2"
    "-cpu", "cortex-a53"
    "-accel", "tcg,thread=multi,tb-size=1024"
    "-smp", "$Cpus"
    "-m", "$MemoryMB"
    "-kernel", $kernel
    "-initrd", $ramdisk
    "-append", $append
    # eMMC: virtio-mmio-bus.0 = a000000.virtio_mmio (matches androidboot.bootdevice)
    "-drive", $driveOpts
    "-device", "virtio-blk-device,drive=emmc,bus=virtio-mmio-bus.0"
    # network (the guest tells the two NICs apart by MAC, see ramdisk_overlay\emu_fixup.sh):
    #   net0 management NIC, adb port forward, Bluetooth HCI to netsimd (in -Network eth mode
    #        also Android's eth0)
    #   wifi LAN side of the virtual Wi-Fi access point (kernel\emu\emuhwsim.c).
    #        Link down (QMP set_link wifinic off) = the access point is out of range.
    "-netdev", "user,id=net0,hostfwd=tcp:127.0.0.1:${AdbPort}-:5555,hostfwd=tcp:127.0.0.1:27042-:27042"
    "-device", "virtio-net-device,netdev=net0,bus=virtio-mmio-bus.1,mac=52:54:00:c1:0a:00"
    "-netdev", "user,id=wifi,net=10.0.3.0/24"
    "-device", "virtio-net-device,netdev=wifi,id=wifinic,bus=virtio-mmio-bus.6,mac=52:54:00:c1:0a:01"
    "-device", "virtio-rng-device,bus=virtio-mmio-bus.2"
    # input: tablet (presented as a touch screen by the kernel) and keyboard
    "-device", "virtio-tablet-device,bus=virtio-mmio-bus.3"
    "-device", "virtio-keyboard-device,bus=virtio-mmio-bus.4"
    # logcat: virtio console /dev/hvc0 in the guest (service logcat-emu in init.emu.rc) -> host file
    "-device", "virtio-serial-device,bus=virtio-mmio-bus.5"
    "-chardev", ("file,id=logcat,path=" + ($LogcatLog -replace ",", ",,"))
    "-device", "virtconsole,chardev=logcat"
    # audio: the guest's emusnd sound card is relayed over these two ports (raw S16LE 48 kHz stereo)
    "-chardev", "socket,id=aout,host=127.0.0.1,port=$AudioPort,server=on,wait=off"
    "-device", "virtserialport,chardev=aout,name=emu.audio.out"
    "-chardev", "socket,id=ain,host=127.0.0.1,port=$($AudioPort + 1),server=on,wait=off"
    "-device", "virtserialport,chardev=ain,name=emu.audio.in"
    # network log: every frame of the NIC Android uses, first 2 KiB each (pcap)
    $(if ($NetLog -ne "none") { "-object"; "filter-dump,id=netlog,netdev=$(if ($Network -eq 'wifi') { 'wifi' } else { 'net0' }),maxlen=2048,file=" + ($NetLog -replace ",", ",,") })
    # screen: ramfb (the kernel's emufb driver registers its framebuffer with it)
    "-device", "ramfb"
    "-no-reboot"
)
$window = -not $Headless -and $Display -eq "window"
if ($Headless) { $qargs += @("-display", "none") }
elseif ($Display -eq "vnc") {
    # The VNC server checks the screen less and less often while nothing changes (first change after a
    # pause up to 0.5 s late).  egl-headless next to it keeps the refresh timer at 30 ms.
    if ($VncPort -lt 5900) { throw "-VncPort must be 5900 or higher" }
    $qargs += @("-display", "egl-headless", "-vnc", "127.0.0.1:$($VncPort - 5900)")
}
else { $qargs += @("-display", "sdl,window-close=on,show-cursor=on") }   # host cursor stays visible (the guest sees a touch screen and draws no pointer)

if ($SerialLog -and $SerialTcpPort) {
    $qargs += @("-chardev", "socket,id=ser0,host=127.0.0.1,port=$SerialTcpPort,server=on,wait=off,logfile=$($SerialLog -replace ',', ',,'),logappend=off",
                "-serial", "chardev:ser0", "-monitor", "none")
}
elseif ($SerialLog) { $qargs += @("-serial", "file:$SerialLog", "-monitor", "none") }
else { $qargs += @("-serial", "mon:stdio") }

if ($QmpPort) { $qargs += @("-qmp", "tcp:127.0.0.1:$QmpPort,server=on,wait=off") }

# Audio bridge and the SDL start helper are part of VClovaDesk.exe (scripts\build.ps1)
$exe = Join-Path $root "VClovaDesk.exe"
if (-not (Test-Path -LiteralPath $exe)) { $exe = $null }

# SDL window: QEMU can deadlock (window "not responding", boot stops at "virtio_input ... touch
# mode enabled") when the guest activates the tablet while the mouse is inside the focused
# window.  Start paused (-S); VClovaDesk.exe --qemu-kick activates the pointer through QMP, where it is
# safe, and then lets the guest run.  Details in src\manager\audio.cs (QemuKick).
if ($window -and $QmpPort -and $exe) {
    $qargs += "-S"
    Start-Process -FilePath $exe -ArgumentList @("--qemu-kick", "--port", "$QmpPort", "--log", "`"$(Join-Path $root 'work\qemu_kick.log')`"")
}
elseif ($window) { Write-Warning "no QMP port or no VClovaDesk.exe: the window may freeze at boot if the mouse is over it (src\manager\audio.cs)" }

$qargs += $ExtraQemuArgs

if (-not $NoLogWindow) {
    $viewer = Join-Path $root "tools\logview.ps1"
    $logs = @(@("logcat", $LogcatLog))
    if ($SerialLog) { $logs += , @("serial", $SerialLog) }     # otherwise the serial console is this terminal
    foreach ($l in $logs) {
        Start-Process powershell.exe -ArgumentList @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$viewer`"",
            "-Log", $l[0], "-File", "`"$($l[1])`"")
    }
}

if (-not $NoAudio) {
    if ($exe) {
        $bridge = @("--audio-bridge", "--port", "$AudioPort", "--parent-pid", "$PID", "--log", "`"$(Join-Path $root 'work\audio_bridge.log')`"")
        if ($Mic) { $bridge += "--mic" }
        Start-Process -FilePath $exe -ArgumentList $bridge
    } else { Write-Warning "VClovaDesk.exe not found: no audio (build it with scripts\build.ps1)" }
}

Write-Host "QEMU: $qemu"
Write-Host "log : $LogcatLog"
Write-Host "net : $NetLog"
Write-Host "wifi: access point `"$ApSsid`" ($(if ($apPskHex) { 'WPA2-PSK' } else { 'open' }))"
Write-Host "bt  : $(if ($btAppend) { "netsimd on 127.0.0.1:$NetsimHciPort" } else { $Bluetooth })"
if ($Wipe) { Write-Host "wipe: factory reset at this boot ($Wipe)" }
& $qemu @qargs
$code = $LASTEXITCODE
if ($netsimHold) { $netsimHold.Close() }
exit $code
