#!/usr/bin/env bash
# Run only in the dedicated disposable runner used for the WireGuard matrix.
set -euo pipefail
# Only the distribution archive supplies these Ubuntu 24.04 prerequisites.
# Keep the runner's signing policy and leave its other sources untouched.
sources=/etc/apt/sources.list.d/ubuntu.sources
test -s "$sources"
apt=(sudo apt-get -o "Dir::Etc::sourcelist=$sources" -o Dir::Etc::sourceparts=-)
"${apt[@]}" update
"${apt[@]}" install -y --no-install-recommends wireguard-tools nftables dnsmasq-base dnsutils iperf3
if [ ! -x /usr/lib/postgresql/16/bin/initdb ]; then
    "${apt[@]}" install -y --no-install-recommends postgresql-16
fi
