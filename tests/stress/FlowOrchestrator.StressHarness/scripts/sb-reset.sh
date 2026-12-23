#!/usr/bin/env bash
# (Re)creates a FRESH Service Bus emulator and its SQL sidecar, so no message from an earlier run survives —
# leftovers reference databases that no longer exist and throttle every processor. Regenerates the emulator
# Config.json for every harness flow first (needs the Release build of the harness).
source "$(dirname "${BASH_SOURCE[0]}")/env.sh"
dotnet "$FO_DLL" --role sb-config --out "$FO_SB_CONFIG" >/dev/null
docker network create fo-stress-sbnet >/dev/null 2>&1 || true
docker rm -f fo-stress-sb fo-stress-sbsql >/dev/null 2>&1
docker run -d --name fo-stress-sbsql --network fo-stress-sbnet --network-alias sb-sql -e ACCEPT_EULA=Y \
  -e "MSSQL_SA_PASSWORD=$FO_SB_SQL_PASSWORD" -e MSSQL_MEMORY_LIMIT_MB=1536 --memory 2g \
  mcr.microsoft.com/mssql/server:2022-latest >/dev/null
until docker logs fo-stress-sbsql 2>&1 | grep -q "Recovery is complete"; do
  sleep 3
done
docker run -d --name fo-stress-sb --network fo-stress-sbnet -e ACCEPT_EULA=Y -e SQL_SERVER=sb-sql \
  -e "MSSQL_SA_PASSWORD=$FO_SB_SQL_PASSWORD" \
  -v "$(fo_host_path "$FO_SB_CONFIG"):/ServiceBus_Emulator/ConfigFiles/Config.json:ro" \
  -p "$FO_SB_PORT:5672" mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1 >/dev/null
for _ in $(seq 1 100); do
  docker logs fo-stress-sb 2>&1 | grep -q "Successfully Up" && break
  sleep 3
done
docker logs fo-stress-sb 2>&1 | grep -q "Successfully Up" && echo "emulator ready" || { echo "the emulator did not start: docker logs fo-stress-sb" >&2; exit 1; }
