#!/usr/bin/env bash
set -euo pipefail

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
issue="$repo/deploy/debian/issue-certificates.sh"
tmp=$(mktemp -d /tmp/hikablue-certificate-test.XXXXXXXX)
trap 'rm -rf -- "$tmp"' EXIT
umask 077

openssl req -new -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc \
    -days 9 -subj /CN=Isolated-test-root -addext 'basicConstraints=critical,CA:TRUE,pathlen:1' \
    -addext 'keyUsage=critical,keyCertSign,cRLSign' -keyout "$tmp/root.key" -out "$tmp/root.crt" 2>/dev/null
openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc \
    -subj /CN=Isolated-test-issuer -keyout "$tmp/issuer.key" -out "$tmp/issuer.csr" 2>/dev/null
openssl x509 -req -in "$tmp/issuer.csr" -CA "$tmp/root.crt" -CAkey "$tmp/root.key" \
    -set_serial 1 -days 7 -out "$tmp/issuer.crt" \
    -extfile <(printf '%s\n' 'basicConstraints=critical,CA:TRUE,pathlen:0' 'keyUsage=critical,keyCertSign,cRLSign') 2>/dev/null

openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc \
    -subj /CN=untrusted-name -addext 'subjectAltName=DNS:untrusted.invalid' \
    -addext 'basicConstraints=critical,CA:TRUE' -keyout "$tmp/leaf.key" -out "$tmp/leaf.csr" 2>/dev/null
args=(--csr "$tmp/leaf.csr" --ca-cert "$tmp/issuer.crt" --ca-key "$tmp/issuer.key" --trust-root "$tmp/root.crt" --days 1)
verify=(-CAfile "$tmp/root.crt" -untrusted "$tmp/issuer.crt")
"$issue" node "${args[@]}" --node-id isolated-node --output "$tmp/node.crt"
"$issue" node "${args[@]}" --node-id isolated-node --output "$tmp/renewed.crt"
"$issue" server "${args[@]}" --dns control.example.test --ip 127.0.0.1 --ip ::1 --output "$tmp/server.crt"
openssl verify "${verify[@]}" -purpose sslclient "$tmp/node.crt"
openssl verify "${verify[@]}" -purpose sslserver -verify_hostname control.example.test "$tmp/server.crt"
openssl verify "${verify[@]}" -verify_ip 127.0.0.1 "$tmp/server.crt"
openssl verify "${verify[@]}" -verify_ip ::1 "$tmp/server.crt"
for cert in "$tmp/node.crt" "$tmp/renewed.crt"; do
    openssl x509 -in "$cert" -noout -ext subjectAltName | grep -Fx '    URI:spiffe://lab.hikablue/node/isolated-node'
    openssl x509 -in "$cert" -noout -ext basicConstraints | grep -F 'CA:FALSE'
done
[[ $(openssl x509 -in "$tmp/node.crt" -noout -serial) != $(openssl x509 -in "$tmp/renewed.crt" -noout -serial) ]]
openssl verify "${verify[@]}" -purpose sslserver "$tmp/node.crt" >/dev/null 2>&1 && exit 1
openssl verify "${verify[@]}" -verify_hostname untrusted.invalid "$tmp/server.crt" >/dev/null 2>&1 && exit 1
"$issue" server "${args[@]}" --dns control.example.test --output "$tmp/node.crt" >/dev/null 2>&1 && exit 1
"$issue" node "${args[@]}" --node-id 'another/node' --output "$tmp/bad.crt" >/dev/null 2>&1 && exit 1
"$issue" node "${args[@]}" --days 7 --node-id isolated-node --output "$tmp/bad.crt" >/dev/null 2>&1 && exit 1
[[ ! -e "$tmp/bad.crt" ]]
echo 'PASS: server and node certificate issuance, rotation, and SAN enforcement'
