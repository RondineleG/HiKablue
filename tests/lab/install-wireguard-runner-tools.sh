#!/usr/bin/env bash
# Run only in the dedicated disposable runner used for the WireGuard matrix.
set -euo pipefail
sudo apt-get update
sudo apt-get install -y --no-install-recommends wireguard-tools nftables dnsmasq-base dnsutils iperf3
if [ ! -x /usr/lib/postgresql/16/bin/initdb ]; then
    sudo apt-get install -y --no-install-recommends postgresql-16
fi
