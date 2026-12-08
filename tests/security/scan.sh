#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname -- "${BASH_SOURCE[0]}")/../.."
snapshot=$(mktemp -d)
trap 'rm -rf -- "$snapshot"' EXIT
mkdir "$snapshot/source"
git archive HEAD | tar -x -C "$snapshot/source"

# Use only committed files. Disable repository-controlled scanner suppressions.
if ! trivy fs --config '' --ignorefile '' --secret-config '' --skip-version-check \
    --scanners secret --exit-code 7 --format json \
    --output "$snapshot/secrets.json" "$snapshot/source" 2>"$snapshot/secret.log"; then
    # Reports may contain credential material. Never print them or upload them.
    echo 'Secret scan blocked. Investigate the tracked tree and rotate any exposed credential.' >&2
    exit 1
fi
if ! trivy fs --config '' --ignorefile '' --skip-version-check \
    --scanners vuln --pkg-types library --format json \
    --output "$snapshot/dependencies.json" "$snapshot/source" 2>"$snapshot/dependency.log"; then
    echo 'Dependency scan did not complete. Check scanner availability and advisory database access.' >&2
    exit 1
fi
python3 tests/security/policy.py "$snapshot/dependencies.json" tests/security/exceptions.json
