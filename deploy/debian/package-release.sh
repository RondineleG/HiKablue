#!/usr/bin/env bash
set -euo pipefail

version=${1:?usage: package-release.sh VERSION NEW_OUTPUT_DIRECTORY}
destination=${2:?usage: package-release.sh VERSION NEW_OUTPUT_DIRECTORY}
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || {
    echo "Invalid release version" >&2
    exit 2
}
mkdir -- "$destination"
destination=$(cd -- "$destination" && pwd)
cd "$(dirname -- "${BASH_SOURCE[0]}")/../.."
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
name="hikablue-$version-linux-amd64"
[[ $(uname -m) = x86_64 ]] || { echo 'Run this build on x86-64' >&2; exit 1; }

CI=true GOTOOLCHAIN=local bash deploy/debian/build-release.sh --version "$version" --output "$stage/$name"
mkdir "$stage/source"
git archive HEAD | tar -x -C "$stage/source"
trivy fs --config '' --ignorefile '' --skip-version-check --include-dev-deps --format cyclonedx \
    --output "$destination/$name.cdx.json" "$stage/source"
python3 tests/release-security/check-sbom.py "$destination/$name.cdx.json" "$stage/source"
tar -C "$stage" --sort=name --numeric-owner --owner=0 --group=0 -czf "$destination/$name.tar.gz" "$name"
(
    cd "$destination"
    sha256sum "$name.tar.gz" "$name.cdx.json" > SHA256SUMS
)
