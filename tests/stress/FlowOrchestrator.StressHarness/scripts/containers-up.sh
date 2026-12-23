#!/usr/bin/env bash
# Starts the fo-stress-* database containers (and, with "servicebus", a fresh emulator) and waits until ready.
#   usage: containers-up.sh [servicebus]
source "$(dirname "${BASH_SOURCE[0]}")/env.sh"
# SQL Server gets a memory cap below the container limit: every measurement creates a database, and an
# uncapped server inside a 4 GB container was OOM-killed after ~30 of them.
docker run -d --name fo-stress-mssql -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=$FO_MSSQL_PASSWORD" -e MSSQL_MEMORY_LIMIT_MB=3072 \
  -p "$FO_MSSQL_PORT:1433" --memory 5g mcr.microsoft.com/mssql/server:2022-latest >/dev/null
docker run -d --name fo-stress-pg -e POSTGRES_USER=fostress -e POSTGRES_PASSWORD=fostress -p "$FO_PG_PORT:5432" --memory 2g \
  postgres:18-alpine -c max_connections=500 >/dev/null
until MSYS_NO_PATHCONV=1 docker exec fo-stress-mssql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$FO_MSSQL_PASSWORD" -Q "SELECT 1" >/dev/null 2>&1; do
  sleep 2
done
until MSYS_NO_PATHCONV=1 docker exec fo-stress-pg pg_isready -U fostress >/dev/null 2>&1; do
  sleep 2
done
echo "databases ready"
if [ "${1:-}" = "servicebus" ]; then
  "$FO_SCRIPTS/sb-reset.sh"
fi
