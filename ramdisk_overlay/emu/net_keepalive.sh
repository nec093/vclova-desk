#!/system/bin/sh
# Service emu-net (init.emu.rc), Wi-Fi mode only.
# The management NIC "emuadb0" (10.0.2.15, adb port forward from the host) is
# not known to Android.  netd flushes all routing rules when it starts and
# sends everything that does not belong to an Android network to "unreachable",
# so the rule for the management subnet is (re)installed here.
while :; do
    if [ -e /sys/class/net/emuadb0 ]; then
        ip -4 addr show dev emuadb0 | grep -q "10\.0\.2\.15/" || \
            ip addr add 10.0.2.15/24 broadcast 10.0.2.255 dev emuadb0
        ip link set dev emuadb0 up
        ip rule | grep -q "^9000:" || ip rule add to 10.0.2.0/24 lookup main pref 9000
    fi
    sleep 5
done
