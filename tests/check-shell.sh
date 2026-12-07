#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

if ! command -v shellcheck >/dev/null; then
    echo "shellcheck not installed — lint cannot run" >&2
    exit 1
fi

scripts=$(mktemp)
trap 'rm -f -- "$scripts"' EXIT
git ls-files -z -- '*.sh' 'deploy/debian/service-scripts/hikablue-*' > "$scripts"
mapfile -d '' -t tracked < "$scripts"

for script in "${tracked[@]}"; do
    case "$(head -n 1 -- "$script")" in
        *bash*) bash -n -- "$script" ;;
        *) sh -n -- "$script" ;;
    esac
done
shellcheck -S warning -- "${tracked[@]}"
