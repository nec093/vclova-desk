#!/bin/bash
# One-time setup: certificates for the emulator's dummy Clova servers (WSL or Git Bash, needs openssl).
#   work/certs/ca.crt, ca.key       private CA (valid from 2020, so a slow guest clock does not matter)
#   work/certs/server.pfx           server certificate for the manager's dummy server (password "emu")
#   ramdisk_overlay/emu/ca/<hash>.0 the CA in the format of Android's system trust store
# The server certificate names: 10.0.3.2 (the PC as seen from the virtual Wi-Fi), 127.0.0.1, localhost and the real
# Clova host names, so that either URLs by IP or the original host names (with a hosts entry) work.
set -euo pipefail
# Git Bash (Git for Windows) would rewrite "-subj /CN=..." into a Windows path: keep those arguments as they are
# (file paths are still converted; the variable has no effect elsewhere)
export MSYS2_ARG_CONV_EXCL="/CN="
# repo root (this script lives in tools/).
BASE="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$BASE/work/certs"
mkdir -p "$OUT" "$BASE/ramdisk_overlay/emu/ca"
T=$(mktemp -d)
cd "$T"
touch index.txt; echo 01 > serial.txt
cat > ca.cnf <<EOC
[ca]
default_ca = CA_default
[CA_default]
dir = .
database = ./index.txt
new_certs_dir = .
serial = ./serial.txt
default_md = sha256
policy = policy_any
unique_subject = no
copy_extensions = none
[policy_any]
commonName = supplied
EOC
cat > ca_ext.cnf <<EOC
basicConstraints = critical,CA:TRUE
keyUsage = critical,keyCertSign,cRLSign
subjectKeyIdentifier = hash
EOC
cat > srv_ext.cnf <<EOC
subjectAltName = IP:10.0.3.2,IP:127.0.0.1,DNS:localhost,DNS:auth.clova.ai,DNS:prod-ni-cic.clova.ai,DNS:clova-authgw.line-apps.com,DNS:clova-cic.line-apps.com
basicConstraints = CA:FALSE
keyUsage = digitalSignature,keyEncipherment
extendedKeyUsage = serverAuth
authorityKeyIdentifier = keyid
EOC
openssl genrsa -out ca.key 2048 2>/dev/null
openssl req -new -key ca.key -subj "/CN=Clova Emulator CA" -out ca.csr
openssl ca -config ca.cnf -batch -selfsign -keyfile ca.key -in ca.csr -out ca.crt -startdate 20200101000000Z -enddate 20400101000000Z -extfile ca_ext.cnf 2>/dev/null
openssl genrsa -out server.key 2048 2>/dev/null
openssl req -new -key server.key -subj "/CN=clova-emulator" -out server.csr
openssl ca -config ca.cnf -batch -cert ca.crt -keyfile ca.key -in server.csr -out server.crt -startdate 20200101000000Z -enddate 20380101000000Z -extfile srv_ext.cnf 2>/dev/null
openssl pkcs12 -export -out server.pfx -inkey server.key -in server.crt -certfile ca.crt -passout pass:emu
H=$(openssl x509 -subject_hash_old -noout -in ca.crt)
openssl x509 -in ca.crt -out "$BASE/ramdisk_overlay/emu/ca/$H.0" -outform PEM
cp ca.crt ca.key server.pfx "$OUT/"
openssl verify -CAfile ca.crt server.crt
echo "CA hash: $H"
openssl x509 -in server.crt -noout -subject -dates -ext subjectAltName
