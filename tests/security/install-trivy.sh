#!/usr/bin/env bash
set -euo pipefail

destination=${1:?usage: install-trivy.sh DESTINATION_DIRECTORY}
version=0.77.0
checksum=c9504e6ff8184b91e8e7266c84ad8538f76347f1e5488e07cb083855883cd9a6
archive=$(mktemp)
trap 'rm -f -- "$archive"' EXIT

curl --fail --silent --show-error --location --retry 3 --max-time 120 \
    "https://github.com/aquasecurity/trivy/releases/download/v$version/trivy_${version}_Linux-64bit.tar.gz" \
    --output "$archive"
printf '%s  %s\n' "$checksum" "$archive" | sha256sum --check --status
mkdir -p -- "$destination"
tar -xzf "$archive" --directory "$destination" trivy
