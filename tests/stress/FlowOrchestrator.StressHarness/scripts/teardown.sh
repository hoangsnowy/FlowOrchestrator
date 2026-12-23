#!/usr/bin/env bash
# Removes every fo-stress-* container and network and any orphaned worker replica.
source "$(dirname "${BASH_SOURCE[0]}")/env.sh"
fo_kill_workers
docker rm -f fo-stress-mssql fo-stress-pg fo-stress-sb fo-stress-sbsql >/dev/null 2>&1
docker network rm fo-stress-sbnet >/dev/null 2>&1 || true
