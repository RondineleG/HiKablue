#!/usr/bin/env bash
# Run the restart laboratory without privilege on the host. All capabilities
# belong to a fresh user namespace and its private network namespaces.
set -euo pipefail
umask 077
cd "$(dirname "$0")/../.."
case ${1:-} in
    --engine-restart) run=(tests/lab/session-e2e.sh --engine-restart) ;;
    --safety) run=(tests/lab/session-e2e-safety.test.sh) ;;
    *) echo "usage: $0 --engine-restart|--safety" >&2; exit 2 ;;
esac

# ip netns normally needs a shared mount under /run/netns. Instead keep
# each namespace alive with a process and enter it via /proc/PID/ns/net.
HK_LAB_IP=$(command -v ip)
HK_LAB_DIR=$(mktemp -d)
export HK_LAB_DIR HK_LAB_IP HIKABLUE_LAB_NO_SUDO=1
trap 'rm -f "$HK_LAB_DIR/ip"; rmdir "$HK_LAB_DIR"' EXIT
ln -s "$PWD/tests/lab/rootless-ip.sh" "$HK_LAB_DIR/ip"
export PATH="$HK_LAB_DIR:$PATH"
# No external route exists here. Loopback and lab HTTP must stay local.
unset HTTP_PROXY HTTPS_PROXY ALL_PROXY http_proxy https_proxy all_proxy
unshare --map-current-user --net --keep-caps bash -ec '
    ip link set lo up
    exec bash "$@"
' bash "${run[@]}"
