#!/usr/bin/env bash
# Rehearse a real two-version transition in a private installation root.
set -euo pipefail

if [[ $# != 6 || $2 == "$5" ]]; then
    echo 'Usage: verified-upgrade.sh BASE_DIR BASE_VERSION BASE_SHA NEW_DIR NEW_VERSION NEW_SHA (distinct versions)' >&2
    exit 2
fi
debian=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../../deploy/debian" && pwd)
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
root="$stage/root"

verify_package() {
    local source=$1 version=$2 sha=$3 dest=$4
    local name="hikablue-$version-linux-amd64" file
    [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || {
        echo 'Invalid release version' >&2
        exit 2
    }
    mkdir "$dest"
    # Verify and later unpack the same private copy, even if the download changes.
    for file in "$name.tar.gz" "$name.cdx.json" SHA256SUMS provenance.jsonl sbom-attestation.jsonl; do
        [[ -f "$source/$file" && ! -L "$source/$file" ]] || {
            echo "Missing regular release file: $file" >&2
            exit 1
        }
        cp -P -- "$source/$file" "$dest/"
    done
    bash "$debian/verify-release.sh" "$dest" "$version" "$sha"
    printf 'Verified %s at %s\n' "$version" "$sha"
    cat "$dest/SHA256SUMS"
}

unpack_package() {
    local dest=$1 version=$2 sha=$3
    local tree="$dest/hikablue-$version-linux-amd64"
    tar --no-same-owner -C "$dest" -xzf "$tree.tar.gz"
    if ! cmp -s "$tree/VERSION" <(printf '%s\n' "$version") ||
        ! cmp -s <(grep '^source_sha=' "$tree/BUILD_INFO") <(printf 'source_sha=%s\n' "$sha"); then
        echo "Package metadata mismatch for $version" >&2
        exit 1
    fi
}

check_active() {
    local tree=$1 version=$2
    local current="$root/opt/hikablue/current"
    [[ $(readlink "$current") == "releases/$version" ]]
    diff -qr "$tree" "$current/"
    diff -qr "$tree/systemd" "$root/etc/systemd/system"
}

verify_package "$1" "$2" "$3" "$stage/base"
verify_package "$4" "$5" "$6" "$stage/new"
unpack_package "$stage/base" "$2" "$3"
unpack_package "$stage/new" "$5" "$6"

baseline="$stage/base/hikablue-$2-linux-amd64"
candidate="$stage/new/hikablue-$5-linux-amd64"
bash "$debian/install.sh" --release "$baseline" --root "$root" --no-systemctl
check_active "$baseline" "$2"
printf '# operator edit\n' >"$root/etc/hikablue/engine.env"
bash "$debian/install.sh" --release "$candidate" --root "$root" --no-systemctl
check_active "$candidate" "$5"
[[ $(cat "$root/etc/hikablue/engine.env") == '# operator edit' ]]
bash "$debian/rollback.sh" --root "$root" --no-systemctl
check_active "$baseline" "$2"
[[ $(cat "$root/etc/hikablue/engine.env") == '# operator edit' ]]
echo "PASS: verified staged installation $2 -> $5 -> $2"
