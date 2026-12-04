#!/usr/bin/env bash
# Sign an approved HiKablue node or TLS server CSR on the issuer host.
set -euo pipefail
umask 077

die() { printf 'hikablue-issue-certificates: %s\n' "$*" >&2; exit 1; }
usage() {
    printf '%s\n' "usage: $0 {node|server} --csr FILE --ca-cert FILE --ca-key FILE --output FILE [--trust-root FILE] [--days DAYS]" \
        'node requires --node-id ID; server requires --dns NAME or --ip ADDRESS (repeatable)'
}

profile=${1:-}
case "$profile" in
    node|server) shift ;;
    --help) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
esac
csr='' ca='' key='' root='' output='' days=90 node_id=''
declare -a names=()
while (($#)); do
    case "$1" in
        --csr|--ca-cert|--ca-key|--trust-root|--output|--days|--node-id|--dns|--ip)
            (($# >= 2)) || die "$1 requires a value"
            case "$1" in
                --csr) csr=$2 ;;
                --ca-cert) ca=$2 ;;
                --ca-key) key=$2 ;;
                --trust-root) root=$2 ;;
                --output) output=$2 ;;
                --days) days=$2 ;;
                --node-id) node_id=$2 ;;
                --dns)
                    [[ "$2" =~ ^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$ && ${#2} -le 253 ]] \
                        || die 'invalid DNS name'
                    names+=("DNS:$2") ;;
                --ip)
                    [[ "$2" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ || "$2" =~ ^[0-9A-Fa-f:.]*:[0-9A-Fa-f:.]*$ ]] \
                        || die 'invalid IP address'
                    names+=("IP:$2") ;;
            esac
            shift 2 ;;
        *) usage >&2; exit 2 ;;
    esac
done

[[ -f "$csr" && -r "$csr" && -f "$ca" && -r "$ca" ]] || die 'readable CSR and issuer certificate are required'
[[ -f "$key" && -r "$key" && -O "$key" ]] || die 'issuer key must be readable and owned by the issuer operator'
case $(stat -Lc %a -- "$key") in 400|600) ;; *) die 'issuer key must have mode 0400 or 0600' ;; esac
[[ -n "$output" && "$output" != */ && ! -e "$output" && ! -L "$output" ]] || die 'output must be a new certificate file'
[[ "$days" =~ ^[1-9][0-9]{0,2}$ ]] && ((days <= 365)) || die 'validity must be between 1 and 365 days'

if [[ "$profile" = node ]]; then
    [[ "$node_id" =~ ^[a-z0-9][a-z0-9-]{0,62}$ && ${#names[@]} -eq 0 ]] || die 'node requires a valid --node-id and no server names'
    subject=$node_id
    san="URI:spiffe://lab.hikablue/node/$node_id"
    usage_name=clientAuth
    purpose=sslclient
else
    [[ -z "$node_id" && ${#names[@]} -gt 0 ]] || die 'server requires at least one --dns or --ip and no node ID'
    # TLS hosts verify the SAN, including hostnames too long for a common name.
    subject='HiKablue TLS server'
    san=$(IFS=,; printf '%s' "${names[*]}")
    usage_name=serverAuth
    purpose=sslserver
fi

verify_args=(-no-CApath -no-CAstore -purpose "$purpose")
if [[ -n "$root" ]]; then
    [[ -f "$root" && -r "$root" ]] || die 'trust root must be readable'
    verify_args+=(-CAfile "$root" -untrusted "$ca")
else
    verify_args+=(-CAfile "$ca")
fi
# Leave one hour of margin between the new leaf and the signing CA.
openssl x509 -in "$ca" -noout -checkend "$((days * 86400 + 3600))" >/dev/null || die 'issuer expires before the requested lifetime'
stage=$(mktemp -d "$(dirname -- "$output")/.hikablue-cert-XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
printf '%s\n' 'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature' \
    "extendedKeyUsage=$usage_name" "subjectAltName=$san" 'subjectKeyIdentifier=hash' \
    'authorityKeyIdentifier=keyid,issuer' >"$stage/extensions"
serial=$(openssl rand -hex 16)
openssl x509 -req -in "$csr" -subj "/CN=$subject" -copy_extensions none \
    -CA "$ca" -CAkey "$key" -set_serial "0x$serial" -sha256 -days "$days" \
    -extfile "$stage/extensions" -out "$stage/certificate.pem"
openssl verify "${verify_args[@]}" "$stage/certificate.pem" >/dev/null
openssl verify "${verify_args[@]}" -attime "$(( $(date +%s) + days * 86400 - 60 ))" \
    "$stage/certificate.pem" >/dev/null
if [[ "$profile" = server ]]; then
    for name in "${names[@]}"; do
        case "$name" in
            DNS:*) openssl verify "${verify_args[@]}" -verify_hostname "${name#DNS:}" "$stage/certificate.pem" >/dev/null ;;
            IP:*) openssl verify "${verify_args[@]}" -verify_ip "${name#IP:}" "$stage/certificate.pem" >/dev/null ;;
        esac
    done
fi
mv --no-clobber --no-target-directory -- "$stage/certificate.pem" "$output"
[[ ! -e "$stage/certificate.pem" ]] || die 'output already exists'
printf 'issued %s certificate at %s\n' "$profile" "$output"
