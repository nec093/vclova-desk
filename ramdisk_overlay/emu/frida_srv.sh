#!/system/bin/sh
# frida-server 15.2.2 を起動/停止する。ネットワーク 0.0.0.0:27042 で待受。
# host からは run.ps1 の hostfwd 経由で 127.0.0.1:27042 に frida -H / add_remote_device で接続する。
# /emu は読み取り専用なので、実行は /data/local/tmp にコピーしてから行う。
SRC=/emu/frida-server
BIN=/data/local/tmp/frida-server
case "$1" in
on)
    [ -f $SRC ] || { echo "no $SRC (ramdisk に未同梱)"; exit 1; }
    pkill -f frida-server 2>/dev/null
    # 終わりきる前に上書きすると「Text file busy」で失敗する
    for i in 1 2 3 4 5 6 7 8 9 10; do pgrep -f frida-server >/dev/null || break; sleep 1; done
    cp $SRC $BIN && chmod 755 $BIN || { echo "copy 失敗"; exit 1; }
    $BIN -l 0.0.0.0:27042 >/data/local/tmp/frida-server.log 2>&1 &
    sleep 2
    v=$($BIN --version 2>/dev/null)
    p=$(pgrep -f frida-server | tr '\n' ' ')
    echo "frida-server $v  pid=$p  listen=0.0.0.0:27042"
    [ -n "$p" ] || { echo "--- log ---"; cat /data/local/tmp/frida-server.log 2>/dev/null; }
    ;;
off)
    pkill -f frida-server 2>/dev/null
    echo "frida-server stopped"
    ;;
status)
    p=$(pgrep -f frida-server | tr '\n' ' ')
    [ -n "$p" ] && echo "running pid=$p" || echo "stopped"
    ;;
*)
    echo "usage: frida_srv.sh on | off | status"
    ;;
esac
