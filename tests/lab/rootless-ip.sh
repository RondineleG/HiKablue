#!/usr/bin/env bash
# Namespace operations used by session-e2e-rootless.sh. Delegate every
# link, address and route operation to the installed iproute2 binary.
set -euo pipefail
: "${HK_LAB_DIR:?}" "${HK_LAB_IP:?}"

namespace_pid() {
    local file="$HK_LAB_DIR/$1" pid
    [[ $1 =~ ^[a-zA-Z0-9_-]+$ && -s $file ]] || return 1
    read -r pid <"$file"
    [[ $pid =~ ^[0-9]+$ && -r /proc/$pid/cmdline ]] || return 1
    grep -Fzxq -- "$file" "/proc/$pid/cmdline" || return 1
    echo "$pid"
}

case "$1" in
    netns)
        [[ $3 =~ ^[a-zA-Z0-9_-]+$ ]] || exit 2
        file="$HK_LAB_DIR/$3"
        case "$2" in
            add)
                # Exclusive creation prevents replacing another scope's handle.
                (set -C; : >"$file") || exit 1
                unshare --net bash -ec '
                    echo "$$" >"$1"
                    exec -a "$1" sleep 900
                ' bash "$file" </dev/null >/dev/null 2>&1 &
                for _ in {1..100}; do
                    namespace_pid "$3" >/dev/null && exit 0
                    sleep 0.02
                done
                rm -f "$file"
                exit 1 ;;
            del)
                pid=$(namespace_pid "$3")
                kill "$pid"
                rm "$file"
                exit 0 ;;
            exec)
                pid=$(namespace_pid "$3")
                shift 3
                exec nsenter -t "$pid" -n -- "$@" ;;
            *) exit 2 ;;
        esac ;;
    -n)
        pid=$(namespace_pid "$2")
        shift 2
        exec nsenter -t "$pid" -n -- "$HK_LAB_IP" "$@" ;;
    link)
        if [[ $2 == set && ${4:-} == netns ]]; then
            pid=$(namespace_pid "$5")
            exec "$HK_LAB_IP" link set "$3" netns "$pid"
        fi ;;
esac
exec "$HK_LAB_IP" "$@"
