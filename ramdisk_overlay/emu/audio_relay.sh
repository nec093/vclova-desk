#!/system/bin/sh
# Relay raw PCM (S16_LE, 48 kHz, stereo) between the emusnd sound card and a
# virtio-serial port that QEMU connects to a TCP socket on the host.
#   audio_relay.sh out : /dev/emusnd_out -> port "emu.audio.out"  (playback)
#   audio_relay.sh in  : port "emu.audio.in" -> /dev/emusnd_in    (microphone)
dir=$1
dev=
for p in /sys/class/virtio-ports/*; do
    if [ "$(cat $p/name 2>/dev/null)" = "emu.audio.$dir" ]; then
        dev=/dev/${p##*/}
    fi
done
if [ -z "$dev" ] || [ ! -c "$dev" ]; then
    echo "audio_relay: no virtio port emu.audio.$dir" > /dev/kmsg
    exec sleep 86400
fi
echo "audio_relay: $dir via $dev" > /dev/kmsg
while :; do
    case "$dir" in
    out) cat /dev/emusnd_out > $dev ;;   # blocks while the host side is not connected
    in)  cat $dev > /dev/emusnd_in ;;    # returns at once while the host side is not connected
    esac
    sleep 2
done
