#!/usr/bin/env bash
# Exercise the CI-built candidate in an isolated temporary installation root.
set -euo pipefail
directory=${1:?usage: install-candidate.sh CANDIDATE_DIRECTORY VERSION}
version=${2:?usage: install-candidate.sh CANDIDATE_DIRECTORY VERSION}
archive="hikablue-$version-linux-amd64"
directory=$(cd -- "$directory" && pwd)
cd "$(dirname -- "${BASH_SOURCE[0]}")/../.."
repo=$PWD
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT

(
    cd "$directory"
    sha256sum --check --strict SHA256SUMS
)
tar -C "$stage" -xzf "$directory/$archive.tar.gz"
[[ $(cat "$stage/$archive/VERSION") = "$version" ]]
bash deploy/debian/install.sh --release "$stage/$archive" --root "$stage/root" --no-systemctl

# Exercise the package transition using a second installation version of
# this candidate. Real systemd upgrades are verified in the dedicated VM.
cp -a "$stage/$archive" "$stage/upgrade"
printf '%s-upgrade\n' "$version" >"$stage/upgrade/VERSION"
bash deploy/debian/install.sh --release "$stage/upgrade" --root "$stage/root" --no-systemctl
[[ $(readlink "$stage/root/opt/hikablue/current") = "releases/$version-upgrade" ]]
bash "$repo/deploy/debian/rollback.sh" --root "$stage/root" --no-systemctl
[[ $(readlink "$stage/root/opt/hikablue/current") = "releases/$version" ]]
