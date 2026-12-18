#!/system/bin/sh
# Service emu-ap (init.emu.rc): the access point of the virtual Wi-Fi.
# The kernel (kernel/emu/emuhwsim.c) provides a simulated radio "emuap0" whose
# stations are bridged to the NIC emuwl0, i.e. to the PC's network.  This
# script runs the stock wpa_supplicant on it in access point mode: real WPA2
# handshakes, so a wrong passphrase is rejected like on a real router.
#   SSID (hex) and PSK (64 hex digits, empty = open network) come from
#   /dev/emu/ap/{ssid,psk} when /emu/ap_ctl.sh has set them, otherwise from the
#   kernel command line (emuhwsim.ap_ssid=, emuhwsim.ap_psk=; see run.ps1).
D=/dev/emu/ap
P=/sys/module/emuhwsim/parameters
mkdir -p $D
[ -f $D/ssid ] || cat $P/ap_ssid > $D/ssid
[ -f $D/psk ] || cat $P/ap_psk > $D/psk
ssid=$(cat $D/ssid)
psk=$(cat $D/psk)
case "$ssid" in ""|*[!0-9a-fA-F]*) ssid=436c6f7661456d75 ;; esac     # "ClovaEmu"
case "$psk" in *[!0-9a-fA-F]*) psk= ;; esac
[ ${#psk} = 64 ] || psk=
{
    echo "network={"
    echo "	ssid=$ssid"
    echo "	mode=2"
    echo "	frequency=2437"
    if [ -n "$psk" ]; then
        echo "	key_mgmt=WPA-PSK"
        echo "	proto=RSN"
        echo "	pairwise=CCMP"
        echo "	group=CCMP"
        echo "	psk=$psk"
    else
        echo "	key_mgmt=NONE"
    fi
    echo "}"
} > $D/ap.conf
chown -R 1010:1010 $D       # wifi:wifi (wpa_supplicant drops root)
chmod 770 $D
chmod 660 $D/ap.conf $D/ssid $D/psk
while [ ! -e /sys/class/net/emuap0 ]; do sleep 1; done
if [ -n "$psk" ]; then sec=WPA2-PSK; else sec=open; fi
echo "emu: access point: ssid(hex)=$ssid security=$sec" > /dev/kmsg
/system/bin/wpa_supplicant -iemuap0 -Dnl80211 -c$D/ap.conf &
pid=$!
# The Android build of wpa_supplicant does not start a network on its own (the
# framework normally sends the first SCAN / RECONNECT over the control
# interface, and the image has no wpa_cli).  It does start, however, when the
# interface comes back after having been disabled: take it down and up once
# the daemon has claimed it.
up() { [ "$(cat /sys/class/net/emuap0/operstate 2>/dev/null)" = up ]; }
try=0
while [ $try -lt 5 ] && kill -0 $pid 2>/dev/null; do
    n=0
    while [ $n -lt 15 ] && [ $(( $(cat /sys/class/net/emuap0/flags) & 1 )) = 0 ]; do sleep 1; n=$((n + 1)); done
    sleep 2
    ip link set dev emuap0 down
    sleep 1
    ip link set dev emuap0 up
    n=0
    while [ $n -lt 30 ] && ! up; do sleep 1; n=$((n + 1)); done
    if up; then
        echo "emu: access point is up" > /dev/kmsg
        break
    fi
    try=$((try + 1))
done
wait $pid
