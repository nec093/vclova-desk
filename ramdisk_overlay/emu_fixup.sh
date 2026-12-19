#!/system/bin/sh
# Clova Desk emulator boot-time fixups (run by init from init.emu.rc, post-fs).
# Nothing on the system partition is modified: patched copies live in /dev/emu
# (tmpfs) and are bind-mounted over the originals.

D=/dev/emu
umask 022
# The slow, independent parts run side by side: ( ... ) &, collected by "wait" at the end.

# --- hide the Adreno EGL drivers --------------------------------------------------
# With ro.kernel.qemu=1 the EGL loader and HWUI decide what to do from the mere
# existence of /vendor/lib{,64}/egl:
#   exists  -> qemu.gles=2: load the vendor driver and enable HWUI (needs GLES2)
#   missing -> qemu.gles=0: use /system/lib*/egl/libGLES_android.so (software
#              GLES 1.x) and let apps render on the CPU (Skia) instead of HWUI
# There is no GPU, so the second case is the one that works.  An overlayfs with
# a whiteout for "egl" is mounted over /system/vendor/lib{,64}; every other
# file keeps its real path (/vendor is still a symlink to /system/vendor).
for l in lib lib64; do
    L=/system/vendor/$l
    U=$D/ovl-$l
    [ -d $L/egl ] || continue
    (
    mkdir -p $U/upper $U/work
    # the merged directory takes owner and mode from the upper directory
    chown root:shell $U/upper
    chmod 755 $U/upper
    mknod $U/upper/egl c 0 0
    if mount -t overlay overlay -o lowerdir=$L,upperdir=$U/upper,workdir=$U/work $L; then
        echo "emu_fixup: $L/egl hidden (overlayfs)" > /dev/kmsg
    else
        echo "emu_fixup: overlayfs mount on $L failed" > /dev/kmsg
    fi
    ) &
done

# --- GLES 2.0 / 3.x software renderer (Mesa softpipe) ---------------------------------
# Android's built-in software renderer (libGLES_android.so) only does GLES 1.x, so the system WebView
# (Chromium 52, which needs a GLES 2.0 context) cannot draw.  With androidboot.emu_gles=mesa (run.ps1
# -Gles mesa) an overlayfs is mounted over /system/lib{,64}/egl: Mesa's EGL (libEGL_mesa.so.1, the
# software DRI driver swrast_dri.so, libglapi.so.0) is added, and libGLES_android.so - the one file
# Android's EGL loader opens in this configuration - is replaced by a small library that hands every
# process to Mesa except SurfaceFlinger and the boot animation (they draw into windows, which the Mesa
# build does not support yet) and processes started while the property emu.gles is "agl".  The original
# renderer stays available as libGLES_agl.so.  The files come from /emu/gles (gles\ in the project).
# Nothing on the system partition is modified.
if [ "$(getprop ro.boot.emu_gles)" = mesa ]; then
    for l in lib lib64; do
        S=/emu/gles/$l
        T=/system/$l/egl
        U=$D/gles-$l
        [ -f $S/libEGL_mesa.so.1 ] && [ -f $S/libGLES_mesa_shim.so ] && [ -f $T/libGLES_android.so ] || continue
        (
        mkdir -p $U/upper $U/work
        cp $T/libGLES_android.so $U/upper/libGLES_agl.so
        cp $S/libEGL_mesa.so.1 $S/libglapi.so.0 $S/swrast_dri.so $U/upper/
        cp $S/libGLES_mesa_shim.so $U/upper/libGLES_android.so
        chmod 644 $U/upper/*
        chcon u:object_r:system_file:s0 $U/upper/*
        chown root:shell $U/upper
        chmod 755 $U/upper
        if mount -t overlay overlay -o lowerdir=$T,upperdir=$U/upper,workdir=$U/work $T; then
            setprop emu.gles.mesa 1
            echo "emu_fixup: GLES: Mesa softpipe added to $T" > /dev/kmsg
        else
            echo "emu_fixup: GLES: overlayfs mount on $T failed" > /dev/kmsg
        fi
        ) &
    done
fi

# --- SurfaceFlinger::getHdrCapabilities() -------------------------------------
# The Qualcomm build asks the "display.qservice" binder service (registered by
# the real hwcomposer HAL) and dereferences it without a NULL check.  Without
# hwcomposer SurfaceFlinger segfaults as soon as system_server queries HDR
# capabilities.  Replace the function body with "return NO_ERROR" (the caller
# already passes a default-constructed HdrCapabilities), which is what stock
# AOSP does for HWC1 devices.
SF=/system/lib64/libsurfaceflinger.so
OFF=215796      # file offset 0x34af4 (vaddr 0x4aaf4)
(
cur=$(od -An -tx1 -j $OFF -N 8 $SF 2>/dev/null)
case "$cur" in
*"fc 6f bb a9 f8 5f 01 a9"*)
    # Android's dd has conv= disabled, so build the patched copy by concatenation:
    # [0, OFF) + "mov w0, wzr ; ret" + [OFF+8, end)
    {
        dd if=$SF bs=$OFF count=1 2>/dev/null
        printf '\340\003\037\052\300\003\137\326'
        tail -c +$((OFF + 9)) $SF
    } > $D/libsurfaceflinger.so
    new=$(od -An -tx1 -j $OFF -N 16 $D/libsurfaceflinger.so 2>/dev/null)
    case "$new" in
    *"e0 03 1f 2a c0 03 5f d6 f6 57 02 a9"*)
        chmod 644 $D/libsurfaceflinger.so
        chcon u:object_r:system_file:s0 $D/libsurfaceflinger.so
        mount -o bind $D/libsurfaceflinger.so $SF
        echo "emu_fixup: patched SurfaceFlinger getHdrCapabilities" > /dev/kmsg
        ;;
    *)
        rm -f $D/libsurfaceflinger.so
        echo "emu_fixup: failed to build patched libsurfaceflinger.so ($new)" > /dev/kmsg
        ;;
    esac
    ;;
*)
    echo "emu_fixup: libsurfaceflinger.so signature mismatch, not patched ($cur)" > /dev/kmsg
    ;;
esac
) &

# --- screen composition -----------------------------------------------------------
# The Qualcomm hwcomposer needs the MDSS display hardware.  /emu/hwcomposer.so (hwc\ in the
# project) takes its place: it blends SurfaceFlinger's layers on several threads, where the
# GLES 1.x software renderer has only one.  androidboot.emu_hwc=off (or a missing file): no
# hwcomposer at all, SurfaceFlinger composes with GLES into the fbdev HAL.
HWC=/system/lib64/hw/hwcomposer.msm8953.so
if [ -f /emu/hwcomposer.so ] && [ "$(getprop ro.boot.emu_hwc)" != off ] &&
   mount -o bind /emu/hwcomposer.so $HWC; then
    echo "emu_fixup: multi-threaded hwcomposer" > /dev/kmsg
else
    mount -o bind /dev/null $HWC
    echo "emu_fixup: no hwcomposer, GLES composition" > /dev/kmsg
fi

# --- logcat to the host ---------------------------------------------------------
# /dev/hvc0 is the virtio console that run.ps1 connects to work\logcat.log.
if [ -c /dev/hvc0 ]; then
    setprop emu.logcat 1
fi

# --- audio ----------------------------------------------------------------------
# The kernel's "emusnd" card (kernel/emu/emusnd.c) is a normal ALSA PCM device
# whose data is relayed to the host (service emusnd-out / emusnd-in).  The only
# tinyalsa based HAL in the image that does not need Qualcomm hardware is the
# AOSP USB audio HAL, so it is used as the "primary" HAL, together with a
# minimal audio policy configuration that points Speaker / Built-In Mic at
# ALSA card 0, device 0.
if [ -c /dev/emusnd_out ] && [ -f /system/lib/hw/audio.usb.default.so ]; then
    for l in lib lib64; do
        H=/system/$l/hw
        if [ -f $H/audio.usb.default.so ] && [ -f $H/audio.primary.default.so ]; then
            mount -o bind $H/audio.usb.default.so $H/audio.primary.default.so
        fi
    done
    mount -o bind /emu/audio_policy_configuration.xml /system/etc/audio_policy_configuration.xml
    setprop emu.audio 1
    echo "emu_fixup: audio routed to emusnd" > /dev/kmsg
fi

# --- private CA for the dummy Clova servers ----------------------------------------
# /emu/ca/<hash>.0 (made by the first-run setup, src/manager/setup.cs) is added to the system trust store: an overlayfs on
# /system/etc/security/cacerts, so the partition itself stays untouched.
CA=/system/etc/security/cacerts
if [ -d $CA ] && ls /emu/ca/*.0 > /dev/null 2>&1; then
    U=$D/ovl-ca
    mkdir -p $U/upper $U/work
    chmod 755 $U/upper
    cp /emu/ca/*.0 $U/upper/
    chmod 644 $U/upper/*.0
    chcon u:object_r:system_file:s0 $U/upper/*.0 2>/dev/null
    if mount -t overlay overlay -o lowerdir=$CA,upperdir=$U/upper,workdir=$U/work $CA; then
        echo "emu_fixup: private CA added to the trust store" > /dev/kmsg
    else
        echo "emu_fixup: overlayfs mount on $CA failed" > /dev/kmsg
    fi
fi

# --- Bluetooth --------------------------------------------------------------------
# kernel/emu/emubt.c provides the HCI channels of the Bluetooth chip (/dev/smd3,
# /dev/smd2) and passes HCI on to a virtual controller on the PC (netsimd /
# RootCanal, reached over the management NIC below) or, without one, answers
# itself.  When Bluetooth is switched on, the vendor library starts the stock
# init service "hciattach" (/system/etc/init.qcom.bt.sh), which runs
# hci_qcomm_init to download the NVM / firmware patch into the chip and then
# sets bluetooth.status=on.  There is no chip to patch (the tool gives up after
# its first vendor command and the stack then times out), so this one tool is
# replaced by a no-op that reports success.  The stock script and the Bluetooth
# stack itself run unchanged.
if [ -c /dev/smd3 ] && [ -f /system/bin/hci_qcomm_init ]; then
    printf '#!/system/bin/sh\nexit 0\n' > $D/hci_qcomm_init
    chmod 755 $D/hci_qcomm_init
    chcon u:object_r:system_file:s0 $D/hci_qcomm_init
    if mount -o bind $D/hci_qcomm_init /system/bin/hci_qcomm_init; then
        echo "emu_fixup: Bluetooth firmware download replaced by a no-op" > /dev/kmsg
    fi
fi

# --- network / Wi-Fi --------------------------------------------------------------
# run.ps1 gives the guest two virtio NICs, told apart by their MAC address:
#   52:54:00:c1:0a:00  management NIC (QEMU forwards host 127.0.0.1:5555 to adbd;
#                      the Bluetooth driver reaches the PC's 127.0.0.1 through it)
#   52:54:00:c1:0a:01  LAN side of the virtual Wi-Fi access point.  The kernel
#                      (kernel/emu/emuhwsim.c, on mac80211_hwsim) simulates an
#                      access point radio "emuap0" and, once Android has loaded
#                      wlan.ko, a station radio "wlan0"; whatever the access point
#                      receives from wlan0 goes out through this NIC.  The access
#                      point daemon is /emu/ap_run.sh (SSID / WPA2 passphrase).
# Android's Ethernet service takes every interface called ethN and, as long as
# Ethernet is up, ConnectivityService disconnects Wi-Fi again.  In the default
# mode both NICs are therefore renamed: Android only sees Wi-Fi, and adb keeps
# working over a statically configured interface that Android ignores (service
# emu-net keeps the address and the routing rule in place).
#   androidboot.emu_net=eth  (run.ps1 -Network eth): wired network like before,
#                            Wi-Fi cannot be switched on
ADB_MAC=52:54:00:c1:0a:00
WIFI_MAC=52:54:00:c1:0a:01
mode=$(getprop ro.boot.emu_net)
mg=
wl=
for d in /sys/class/net/eth*; do
    [ -e $d/address ] || continue
    case "$(cat $d/address)" in
    $ADB_MAC) mg=${d##*/} ;;
    $WIFI_MAC) wl=${d##*/} ;;
    esac
done
if [ -n "$wl" ]; then
    ip link set dev $wl name emuwl0
    echo 1 > /proc/sys/net/ipv6/conf/emuwl0/disable_ipv6
fi
KO=/system/lib/modules/pronto/pronto_wlan.ko    # /system/lib/modules/wlan.ko is a symlink to it
if [ -n "$wl" ] && [ -f /emu/wlan.ko ] && [ -f $KO ] && [ "$mode" != eth ]; then
    # Android (libhardware_legacy) insmod's /system/lib/modules/wlan.ko when
    # Wi-Fi is switched on and expects a module called "wlan".
    mount -o bind /emu/wlan.ko $KO
    if [ -n "$mg" ]; then
        ip link set dev $mg name emuadb0
        echo 1 > /proc/sys/net/ipv6/conf/emuadb0/disable_ipv6
        ip addr add 10.0.2.15/24 broadcast 10.0.2.255 dev emuadb0
        ip link set dev emuadb0 up
    fi
    setprop emu.net wifi
    echo "emu_fixup: network: Wi-Fi (wlan0 -> access point emuap0 -> emuwl0), management on emuadb0" > /dev/kmsg
else
    # wired mode: the management NIC must be the only ethN
    if [ -n "$mg" ] && [ "$mg" != eth0 ]; then
        ip link set dev $mg name eth0
    fi
    setprop emu.net eth
    echo "emu_fixup: network: Ethernet (eth0)" > /dev/kmsg
fi

wait
