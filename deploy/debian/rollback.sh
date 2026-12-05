#!/usr/bin/env bash
# rollback.sh — switch /opt/hikablue/current back to the release recorded
# as previous by install.sh and restore its systemd units.
set -euo pipefail

root="/"
no_systemctl=0
while [ "$#" -gt 0 ]; do
    case "$1" in
        --root)
            [ "$#" -ge 2 ] || { echo "--root requires a directory" >&2; exit 2; }
            root=$2
            shift
            ;;
        --no-systemctl) no_systemctl=1 ;;
        *) echo "usage: $0 [--root DIR] [--no-systemctl]" >&2; exit 2 ;;
    esac
    shift
done

if [ "$root" = "/" ]; then
    root=""
    real_system=1
else
    real_system=0
fi
if [ "$real_system" -eq 1 ] && [ "$(id -u)" -ne 0 ]; then
    echo "run as root for a real rollback, or use --root for staged/offline validation" >&2
    exit 1
fi

base="$root/opt/hikablue"
current="$base/current"
previous="$base/previous"
[ -L "$current" ] || { echo "no current release symlink at $current" >&2; exit 1; }
[ -L "$previous" ] || { echo "no previous release symlink at $previous" >&2; exit 1; }
current_target=$(readlink "$current")
previous_target=$(readlink "$previous")
[ -d "$base/$previous_target" ] || { echo "previous release is missing: $base/$previous_target" >&2; exit 1; }

systemd_dir="$root/etc/systemd/system"
staged_units=$(mktemp -d "$systemd_dir/.hikablue-rollback.XXXXXX")
trap 'rm -rf -- "$staged_units"' EXIT
units=(hikablue-engine.service hikablue-agent.service hikablue-control.service)
optional_units=(hikablue-wireguard.service hikablue-client.service hikablue-backup.service hikablue-backup.timer)
for unit in "${optional_units[@]}"; do
    if [ -f "$base/$previous_target/systemd/$unit" ]; then
        units+=("$unit")
    fi
done
for unit in "${units[@]}"; do
    source="$base/$previous_target/systemd/$unit"
    if [ ! -f "$source" ]; then
        echo "previous release is missing systemd unit: $unit" >&2
        exit 1
    fi
    destination="$systemd_dir/$unit"
    if [ -d "$destination" ] && [ ! -L "$destination" ]; then
        echo "systemd unit destination is a directory: $destination" >&2
        exit 1
    fi
    install -m 0644 "$source" "$staged_units/$unit"
done

new_link="$base/.rollback.$$"
ln -sfn "$previous_target" "$new_link"
trap 'rm -rf -- "$staged_units"; rm -f -- "$new_link"' EXIT
for unit in "${units[@]}"; do
    mv -T -- "$staged_units/$unit" "$systemd_dir/$unit"
done
for unit in "${optional_units[@]}"; do
    if [ ! -f "$base/$previous_target/systemd/$unit" ] &&
        [ -f "$base/$current_target/systemd/$unit" ] &&
        cmp -s "$base/$current_target/systemd/$unit" "$systemd_dir/$unit"; then
        rm -- "$systemd_dir/$unit"
    fi
done
mv -T -- "$new_link" "$current"
ln -sfn "$current_target" "$previous"

if [ "$real_system" -eq 1 ] && [ "$no_systemctl" -eq 0 ] && command -v systemctl >/dev/null 2>&1; then
    systemctl daemon-reload
fi

echo "rolled back current -> $previous_target"
echo "restart services explicitly after checking configuration"
