#!/bin/bash
# 大文字小文字だけが違う同名ファイル (上流 3.18 には両方ある) がリポジトリで欠けていないか調べる
cd ~/clova-desk-emu/desk/kernel/msm-3.18 || exit 1
pairs="
include/uapi/linux/netfilter/xt_CONNMARK.h include/uapi/linux/netfilter/xt_connmark.h
include/uapi/linux/netfilter/xt_DSCP.h include/uapi/linux/netfilter/xt_dscp.h
include/uapi/linux/netfilter/xt_MARK.h include/uapi/linux/netfilter/xt_mark.h
include/uapi/linux/netfilter/xt_RATEEST.h include/uapi/linux/netfilter/xt_rateest.h
include/uapi/linux/netfilter/xt_TCPMSS.h include/uapi/linux/netfilter/xt_tcpmss.h
include/uapi/linux/netfilter_ipv4/ipt_ECN.h include/uapi/linux/netfilter_ipv4/ipt_ecn.h
include/uapi/linux/netfilter_ipv4/ipt_TTL.h include/uapi/linux/netfilter_ipv4/ipt_ttl.h
include/uapi/linux/netfilter_ipv6/ip6t_HL.h include/uapi/linux/netfilter_ipv6/ip6t_hl.h
net/netfilter/xt_DSCP.c net/netfilter/xt_dscp.c
net/netfilter/xt_HL.c net/netfilter/xt_hl.c
net/netfilter/xt_RATEEST.c net/netfilter/xt_rateest.c
net/netfilter/xt_TCPMSS.c net/netfilter/xt_tcpmss.c
"
for f in $pairs; do
  if [ -e "$f" ]; then echo "  yes $(wc -c < "$f") $f"; else echo "  NO      $f"; fi
done
echo "--- users of the lowercase headers"
grep -rlE 'xt_connmark\.h|xt_mark\.h|xt_dscp\.h|xt_tcpmss\.h|xt_rateest\.h|ipt_ecn\.h|ipt_ttl\.h|ip6t_hl\.h' --include='*.c' --include='*.h' net include | head -20
echo "--- git: other case-colliding paths recorded in the index?"
git ls-files | tr 'A-Z' 'a-z' | sort | uniq -d | head
echo "--- content of the surviving variants"
for f in include/uapi/linux/netfilter/xt_CONNMARK.h include/uapi/linux/netfilter/xt_MARK.h include/uapi/linux/netfilter/xt_DSCP.h include/uapi/linux/netfilter/xt_TCPMSS.h include/uapi/linux/netfilter/xt_RATEEST.h; do
  echo "##### $f"; grep -v '^$' "$f" | head -40
done
