#!/system/bin/sh
# 端末全体の HTTP/HTTPS を PC の MITM プロキシ (manager.ps1 -Mitm, 10.0.3.2:9443/9080) へ透過的に通す。
# 10.0.3.2 (ダミーサーバ等) あては除外。ホスト別のサーバ証明書は信頼済み CA で検証されるので、
# system を信頼するアプリ (curl, OkHttp 等) はそのまま復号・記録される。
#   mitm_ctl.sh on | off | status
TLS=10.0.3.2:9443
HTTP=10.0.3.2:9080
add() {
    iptables -t nat -D OUTPUT -p tcp --dport "$1" ! -d 10.0.3.2 -j DNAT --to-destination "$2" 2>/dev/null
    iptables -t nat -A OUTPUT -p tcp --dport "$1" ! -d 10.0.3.2 -j DNAT --to-destination "$2"
}
del() { iptables -t nat -D OUTPUT -p tcp --dport "$1" ! -d 10.0.3.2 -j DNAT --to-destination "$2" 2>/dev/null; }
case "$1" in
on)  add 443 $TLS; add 80 $HTTP; echo "MITM 透過 ON (443->$TLS, 80->$HTTP)";;
off) del 443 $TLS; del 80 $HTTP; echo "MITM 透過 OFF";;
status) iptables -t nat -L OUTPUT -n 2>/dev/null | grep -iE 'DNAT|dpt:' || echo "(ルールなし)";;
*) echo "usage: mitm_ctl.sh on | off | status"; exit 1;;
esac
