#!/usr/bin/env bash
# Prepare a new physical standby as the PostgreSQL service user.
set -euo pipefail
umask 077

die() { printf 'hikablue-bootstrap-postgres-replica: %s\n' "$*" >&2; exit 1; }
usage() {
    printf '%s\n' "usage: $0 --host HOST [--port PORT] --user ROLE --ca-cert FILE --passfile FILE --data-dir DIR [--slot SLOT]"
}

host='' port=5432 user='' ca='' passfile='' target='' slot=''
while (($#)); do
    case "$1" in
        --help) usage; exit 0 ;;
        --host|--port|--user|--ca-cert|--passfile|--data-dir|--slot)
            (($# >= 2)) || die "$1 requires a value"
            case "$1" in
                --host) host=$2 ;;
                --port) port=$2 ;;
                --user) user=$2 ;;
                --ca-cert) ca=$2 ;;
                --passfile) passfile=$2 ;;
                --data-dir) target=$2 ;;
                --slot) slot=$2 ;;
            esac
            shift 2 ;;
        *) usage >&2; exit 2 ;;
    esac
done

((EUID != 0)) || die 'run as the PostgreSQL service user'
[[ "$host" =~ ^[A-Za-z0-9][-A-Za-z0-9.:]{0,252}$ ]] || die 'expected one DNS name or IP address for --host'
[[ "$port" =~ ^[0-9]{1,5}$ ]] && ((10#$port >= 1 && 10#$port <= 65535)) || die 'invalid port'
[[ "$user" =~ ^[a-z_][a-z0-9_]{0,62}$ ]] || die 'invalid replication role'
[[ -z "$slot" || "$slot" =~ ^[a-z0-9_]{1,63}$ ]] || die 'invalid replication slot'
[[ "$target" = /* && ! -e "$target" && ! -L "$target" && "$target" != */ ]] || die 'data directory must be a new absolute path'
parent=$(realpath -e -- "$(dirname -- "$target")") || die 'data directory parent must exist'
target="$parent/${target##*/}"
[[ -r "$ca" && -f "$ca" ]] || die 'CA certificate must be readable'
ca=$(realpath -e -- "$ca")
[[ -r "$passfile" && -f "$passfile" && ! -L "$passfile" && -O "$passfile" ]] || die 'passfile must be owned by the service user and readable'
passfile=$(realpath -e -- "$passfile")
[[ $(stat -c %a -- "$passfile") = 600 ]] || die 'passfile must have mode 0600'
[[ ! "$ca$passfile" =~ [[:cntrl:]] ]] || die 'credential paths contain control characters'

basebackup=$(command -v pg_basebackup) || die 'pg_basebackup is required'
verifybackup=$(command -v pg_verifybackup) || die 'pg_verifybackup is required'
stage=$(mktemp -d "$parent/.hikablue-replica-XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
mkdir -m 0700 -- "$stage/archive" "$stage/data"

connection_value() {
    local value=${1//\\/\\\\}
    printf "'%s'" "${value//\'/\\\'}"
}
conn="host=$host port=$port user=$user connect_timeout=10 sslmode=verify-full gssencmode=disable"
conn+=" sslrootcert=$(connection_value "$ca") passfile=$(connection_value "$passfile")"
backup_args=(--dbname="$conn" --pgdata="$stage/archive" --format=tar --wal-method=stream --no-password)
if [[ -n "$slot" ]]; then
    backup_args+=(--slot="$slot")
fi
# Use only the explicitly configured connection parameters and passfile.
env -i PATH="$PATH" "$basebackup" "${backup_args[@]}"
shopt -s nullglob
archives=("$stage/archive/"*.tar)
[[ ${#archives[@]} -eq 2 && -f "$stage/archive/base.tar" && -f "$stage/archive/pg_wal.tar" ]] \
    || die 'expected base and WAL archives for a cluster without additional tablespaces'

tar --extract --file="$stage/archive/base.tar" --directory="$stage/data" --no-same-owner
[[ ! -s "$stage/data/tablespace_map" && ! -L "$stage/data/pg_wal" ]] || die 'unsupported tablespace or WAL layout'
install -d -m 0700 -- "$stage/data/pg_wal"
tar --extract --file="$stage/archive/pg_wal.tar" --directory="$stage/data/pg_wal" --no-same-owner
install -m 0600 "$stage/archive/backup_manifest" "$stage/data/backup_manifest"
"$verifybackup" "$stage/data"

# Start with explicit standby connection settings. Copied ALTER SYSTEM
# settings can refer to primary-only commands, paths, and credentials.
rm -f -- "$stage/data/postgresql.auto.conf" "$stage/data/recovery.signal" "$stage/data/standby.signal"
config_value=${conn//\\/\\\\}
config_value=${config_value//\'/\'\'}
printf "primary_conninfo = '%s'\n" "$config_value" >"$stage/data/postgresql.auto.conf"
if [[ -n "$slot" ]]; then
    printf "primary_slot_name = '%s'\n" "$slot" >>"$stage/data/postgresql.auto.conf"
fi
touch "$stage/data/standby.signal"
chmod 0700 "$stage/data"
mv --no-clobber --no-target-directory -- "$stage/data" "$target"
[[ ! -e "$stage/data" ]] || die 'data directory already exists'
printf 'verified standby data at %s\n' "$target"
