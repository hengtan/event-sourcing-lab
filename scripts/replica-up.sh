#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

compose=(docker compose -f infra/docker-compose.yml --env-file "${LAB_ENV_FILE:-.env}")

"${compose[@]}" --profile saga up -d --wait postgres
"${compose[@]}" exec -T postgres bash -c '
  grep -q "^host replication all all scram-sha-256" "$PGDATA/pg_hba.conf" \
    || echo "host replication all all scram-sha-256" >> "$PGDATA/pg_hba.conf"
  psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d postgres -qc "SELECT pg_reload_conf()" >/dev/null'
"${compose[@]}" --profile saga --profile replica up -d --wait postgres-replica

"${compose[@]}" exec -T postgres psql -U "${POSTGRES_USER:-lab}" -d postgres -c \
  "SELECT client_addr, state, pg_wal_lsn_diff(pg_current_wal_lsn(), replay_lsn) AS lag_bytes FROM pg_stat_replication"
