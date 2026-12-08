#!/usr/bin/env bash
# Local cryptographic fixture with a test CLI shim. No attestations are published.
set -euo pipefail
cd "$(dirname -- "${BASH_SOURCE[0]}")/../.."
verifier=$PWD/deploy/debian/verify-release.sh
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
umask 077
mkdir "$fixture/tools"
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$fixture/private.pem"
openssl pkey -in "$fixture/private.pem" -pubout -out "$fixture/public.pem"
export RELEASE_FIXTURE="$fixture"
export RELEASE_TEST_SHA=0123456789abcdef0123456789abcdef01234567

cat >"$fixture/tools/gh" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
test "$1 $2" = 'attestation verify'
subject=$3
shift 3
test "$1" = '--bundle'
bundle=$2
shift 2
test "$*" = "--repo RondineleG/HiKablue --signer-workflow RondineleG/HiKablue/.github/workflows/release.yml --source-ref refs/heads/main --source-digest $RELEASE_TEST_SHA --deny-self-hosted-runners" ||
    test "$*" = "--repo RondineleG/HiKablue --signer-workflow RondineleG/HiKablue/.github/workflows/release.yml --source-ref refs/heads/main --source-digest $RELEASE_TEST_SHA --deny-self-hosted-runners --predicate-type https://cyclonedx.org/bom"
test -s "$bundle"
openssl dgst -sha256 -verify "$RELEASE_FIXTURE/public.pem" \
    -signature "$RELEASE_FIXTURE/$bundle.$subject.sig" "$subject"
STUB
chmod 0700 "$fixture/tools/gh"
export PATH="$fixture/tools:$PATH"

(
    cd "$fixture"
    archive=hikablue-1.2.3-linux-amd64.tar.gz
    sbom=hikablue-1.2.3-linux-amd64.cdx.json
    printf 'synthetic package\n' > "$archive"
    printf '{"bomFormat":"CycloneDX","specVersion":"1.6"}\n' > "$sbom"
    sha256sum "$archive" "$sbom" > SHA256SUMS
    printf 'synthetic provenance fixture\n' > provenance.jsonl
    printf 'synthetic SBOM attestation fixture\n' > sbom-attestation.jsonl

    for file in "$archive" "$sbom" SHA256SUMS; do
        openssl dgst -sha256 -sign private.pem -out "provenance.jsonl.$file.sig" "$file"
    done
    openssl dgst -sha256 -sign private.pem -out "sbom-attestation.jsonl.$archive.sig" "$archive"

    bash "$verifier" . 1.2.3 "$RELEASE_TEST_SHA" >/dev/null
    if bash "$verifier" . 1.2.3 aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa >/dev/null 2>&1; then
        echo 'Verifier accepted the wrong source SHA' >&2
        exit 1
    fi
    mv provenance.jsonl provenance.saved
    if bash "$verifier" . 1.2.3 "$RELEASE_TEST_SHA" >/dev/null 2>&1; then
        echo 'Verifier accepted an unsigned package' >&2
        exit 1
    fi
    mv provenance.saved provenance.jsonl
    printf 'tampered contents\n' >> "$archive"
    if bash "$verifier" . 1.2.3 "$RELEASE_TEST_SHA" >/dev/null 2>&1; then
        echo 'Verifier accepted a tampered package' >&2
        exit 1
    fi
)
echo 'PASS: valid fixture accepted and unsigned, wrong-source, and tampered fixtures rejected'
