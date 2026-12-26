#!/usr/bin/env bash
# Local cryptographic fixture with a test CLI shim. No attestations are published.
set -euo pipefail
cd "$(dirname -- "${BASH_SOURCE[0]}")/../.."
verifier=$PWD/deploy/debian/verify-release.sh
upgrade=$PWD/tests/release-security/verified-upgrade.sh
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
umask 077
mkdir "$fixture/tools"
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$fixture/private.pem"
openssl pkey -in "$fixture/private.pem" -pubout -out "$fixture/public.pem"
export RELEASE_FIXTURE="$fixture"
base_sha=0123456789abcdef0123456789abcdef01234567
new_sha=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa

cat >"$fixture/tools/gh" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
test "$1 $2" = 'attestation verify'
subject=$3
shift 3
test "$1" = '--bundle'
bundle=$2
shift 2
sha=$(cat "$bundle")
[[ "$sha" =~ ^[a-f0-9]{40}$ ]]
expected="--repo RondineleG/HiKablue --signer-workflow RondineleG/HiKablue/.github/workflows/release.yml --source-ref refs/heads/main --source-digest $sha --deny-self-hosted-runners"
if [[ "$bundle" == sbom-attestation.jsonl ]]; then
    expected+=" --predicate-type https://cyclonedx.org/bom"
fi
test "$*" = "$expected"
openssl dgst -sha256 -verify "$RELEASE_FIXTURE/public.pem" \
    -signature "$RELEASE_FIXTURE/$sha.$bundle.$subject.sig" "$subject"
STUB
chmod 0700 "$fixture/tools/gh"
export PATH="$fixture/tools:$PATH"

make_package() (
    directory=$1 version=$2 sha=$3 embedded_sha=$4
    mkdir -p "$directory"
    cd "$directory"
    name=hikablue-$version-linux-amd64
    archive=$name.tar.gz
    sbom=$name.cdx.json
    mkdir -p "$name"/{bin,control,config,systemd}
    printf '%s\n' "${5:-$version}" >"$name/VERSION"
    printf 'source_sha=%s\n' "$embedded_sha" >"$name/BUILD_INFO"
    touch "$name"/bin/vpn-{engine,cli,agent} "$name"/bin/hikablue-{engine,agent,control}-service \
        "$name"/bin/hikablue-{backup-postgres,restore-postgres,provision-credentials} \
        "$name"/control/VpnControl.dll "$name"/config/{engine,agent,control}.env.sample
    for unit in engine agent control; do
        printf '# %s\n' "$version" >"$name/systemd/hikablue-$unit.service"
    done
    tar -czf "$archive" "$name"
    printf '{"bomFormat":"CycloneDX","specVersion":"1.6"}\n' > "$sbom"
    sha256sum "$archive" "$sbom" > SHA256SUMS
    printf '%s\n' "$sha" > provenance.jsonl
    printf '%s\n' "$sha" > sbom-attestation.jsonl

    for file in "$archive" "$sbom" SHA256SUMS; do
        openssl dgst -sha256 -sign "$fixture/private.pem" -out "$fixture/$sha.provenance.jsonl.$file.sig" "$file"
    done
    openssl dgst -sha256 -sign "$fixture/private.pem" -out "$fixture/$sha.sbom-attestation.jsonl.$archive.sig" "$archive"
)

reject() {
    local reason=$1
    shift
    if bash "$@" >"$fixture/log" 2>&1; then
        echo "Unexpected acceptance: $reason" >&2
        exit 1
    fi
    if grep -q '^installed release' "$fixture/log"; then
        echo "Installed files before rejecting: $reason" >&2
        exit 1
    fi
}

base=("$fixture/base" 1.2.3 "$base_sha")
next=("$fixture/new" 1.2.4 "$new_sha")
make_package "${base[@]}" "$base_sha"
make_package "${next[@]}" "$new_sha"
bash "$verifier" "${base[@]}" >/dev/null
bash "$upgrade" "${base[@]}" "${next[@]}"
reject 'same version' "$upgrade" "${base[@]}" "${base[@]}"
reject 'wrong source' "$verifier" "$fixture/base" 1.2.3 "$new_sha"
reject 'wrong candidate source' "$upgrade" "${base[@]}" "$fixture/new" 1.2.4 "$base_sha"
mv "$fixture/base/provenance.jsonl" "$fixture/provenance.saved"
reject 'unsigned package' "$verifier" "${base[@]}"
reject 'unsigned baseline' "$upgrade" "${base[@]}" "${next[@]}"
mv "$fixture/provenance.saved" "$fixture/base/provenance.jsonl"
printf 'tampered contents\n' >> "$fixture/new/hikablue-1.2.4-linux-amd64.tar.gz"
reject 'tampered package' "$verifier" "${next[@]}"
reject 'tampered candidate' "$upgrade" "${base[@]}" "${next[@]}"
make_package "${next[@]}" "$base_sha"
reject 'incorrect embedded source' "$upgrade" "${base[@]}" "${next[@]}"
grep -q 'Package metadata mismatch' "$fixture/log"
make_package "${next[@]}" "$new_sha" 1.2.5
reject 'incorrect embedded version' "$upgrade" "${base[@]}" "${next[@]}"
grep -q 'Package metadata mismatch' "$fixture/log"
echo 'PASS: rejected identical versions, unsigned, wrong-source, tampered and inconsistent packages'
