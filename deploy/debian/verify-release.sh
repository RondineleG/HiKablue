#!/usr/bin/env bash
# Verify the detached attestations and package bytes before installation.
set -euo pipefail

directory=${1:?usage: verify-release.sh DIRECTORY VERSION EXPECTED_SOURCE_SHA}
version=${2:?usage: verify-release.sh DIRECTORY VERSION EXPECTED_SOURCE_SHA}
source_sha=${3:?usage: verify-release.sh DIRECTORY VERSION EXPECTED_SOURCE_SHA}
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ && "$source_sha" =~ ^[0-9a-f]{40}$ ]] || {
    echo 'Invalid release version or source SHA' >&2
    exit 2
}

cd -- "$directory"
name="hikablue-$version-linux-amd64"
archive="$name.tar.gz"
sbom="$name.cdx.json"
repo=RondineleG/HiKablue
trust=(--repo "$repo" --signer-workflow "$repo/.github/workflows/release.yml"
       --source-ref refs/heads/main --source-digest "$source_sha" --deny-self-hosted-runners)
for file in "$archive" "$sbom" SHA256SUMS provenance.jsonl sbom-attestation.jsonl; do
    [[ -f "$file" && ! -L "$file" ]] || { echo "Missing regular release file: $file" >&2; exit 1; }
done
for artifact in "$archive" "$sbom" SHA256SUMS; do
    gh attestation verify "$artifact" --bundle provenance.jsonl "${trust[@]}"
done
gh attestation verify "$archive" --bundle sbom-attestation.jsonl "${trust[@]}" \
    --predicate-type https://cyclonedx.org/bom

expected=$(sha256sum "$archive" "$sbom")
[[ $(cat SHA256SUMS) = "$expected" ]] || { echo 'Checksum comparison failed' >&2; exit 1; }
echo "Verified $archive and its dependency inventory"
