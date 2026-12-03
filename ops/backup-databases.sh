#!/usr/bin/env bash
set -euo pipefail

umask 077
backup_root=/opt/classeng-support/daily-db-backups
project=app
snapshot_name=
qdrant_url=
stage=

cleanup() {
    if [[ -n "$snapshot_name" && -n "$qdrant_url" ]]; then
        curl --fail --silent --show-error --max-time 30 \
            -X DELETE "$qdrant_url/snapshots/$snapshot_name" >/dev/null || true
    fi
    if [[ -n "$stage" && -d "$stage" ]]; then
        rm -rf -- "$stage"
    fi
}
trap cleanup EXIT

mkdir -p "$backup_root"
chmod 700 "$backup_root"
exec 9>"$backup_root/.lock"
flock -n 9 || { echo 'Database backup already running' >&2; exit 1; }

container_id() {
    local service=$1 id
    id=$(docker ps --filter "label=com.docker.compose.project=$project" \
        --filter "label=com.docker.compose.service=$service" --format '{{.ID}}')
    [[ -n "$id" && "$id" != *$'\n'* ]] || {
        echo "Expected one running $service container" >&2
        exit 1
    }
    printf '%s' "$id"
}

postgres=$(container_id postgres)
qdrant=$(container_id qdrant)
qdrant_ip=$(docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$qdrant")
[[ "$qdrant_ip" =~ ^[0-9.]+$ ]] || { echo 'Cannot find Qdrant address' >&2; exit 1; }
qdrant_url="http://$qdrant_ip:6333"

current=none
if [[ -f "$backup_root/current" ]]; then
    current=$(cat "$backup_root/current")
fi
case "$current" in
    none|1) next=0 ;;
    0) next=1 ;;
    *) echo 'Invalid backup rotation state' >&2; exit 1 ;;
esac

stage=$(mktemp -d "$backup_root/.pending.XXXXXXXX")
docker exec "$postgres" sh -c \
    'PGPASSWORD="$POSTGRES_PASSWORD" exec pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc --no-owner --no-acl' \
    >"$stage/postgres.dump"
docker exec -i "$postgres" pg_restore --list <"$stage/postgres.dump" >/dev/null

snapshot_json=$(curl --fail --silent --show-error --max-time 600 \
    -X POST "$qdrant_url/snapshots?wait=true")
snapshot_name=$(python3 -c 'import json,re,sys; response=json.loads(sys.argv[1]); name=response["result"]["name"]; assert response["status"] == "ok" and re.fullmatch(r"[A-Za-z0-9_.-]+", name); print(name)' "$snapshot_json")
curl --fail --silent --show-error --max-time 600 \
    "$qdrant_url/snapshots/$snapshot_name" -o "$stage/qdrant.snapshot"
python3 -c 'import json,os,sys; result=json.loads(sys.argv[1])["result"]; size=os.path.getsize(sys.argv[2]); assert size > 0 and size == result["size"], "Qdrant snapshot size mismatch"' \
    "$snapshot_json" "$stage/qdrant.snapshot"
tar -tf "$stage/qdrant.snapshot" >/dev/null

date -u +'%Y-%m-%dT%H:%M:%SZ' >"$stage/created-at-utc"
(cd "$stage" && sha256sum postgres.dump qdrant.snapshot >SHA256SUMS && sha256sum -c SHA256SUMS >/dev/null)

target="$backup_root/slot$next"
old="$backup_root/.previous-slot$next"
[[ ! -e "$old" ]] || { echo 'Previous rotation cleanup incomplete' >&2; exit 1; }
if [[ -d "$target" ]]; then
    mv -T -- "$target" "$old"
fi
if ! mv -T -- "$stage" "$target"; then
    if [[ -d "$old" ]]; then mv -T -- "$old" "$target"; fi
    exit 1
fi
stage=
printf '%s\n' "$next" >"$backup_root/.current-new"
mv -f -- "$backup_root/.current-new" "$backup_root/current"
if [[ -d "$old" ]]; then rm -rf -- "$old"; fi
echo "Database backup complete: slot$next"
