#!/usr/bin/env bash
# The correctness scenarios of the release gate, about 75 minutes: PostgreSQL + Hangfire, SQL Server + Hangfire and
# SQL Server + Service Bus (emulator) run side by side; within a lane one scenario follows the other.
#
# Not for performance numbers: the lanes share the machine. Use ab-performance.sh for those.
# Prerequisites: Release build of the harness, Docker, and no other stress run (container names and ports are fixed).
#   usage: matrix-release.sh [pg] [ms] [sb]        default: all three lanes. Exit code 1 when a scenario failed.
source "$(dirname "${BASH_SOURCE[0]}")/env.sh"
OUT="$FO_ARTIFACTS/release"
rm -rf "$OUT"; mkdir -p "$OUT"
"$FO_SCRIPTS/teardown.sh" # leftovers of an earlier run would count against the memory check
mb=$(fo_free_mb)
if [ "$mb" -lt "$FO_MIN_FREE_MB" ]; then
  echo "Only $mb MB of memory free; the matrix wants $FO_MIN_FREE_MB. Close something, or lower FO_MIN_FREE_MB." >&2
  exit 2
fi

run() { # <label> <harness arguments...>
  local label=$1 start=$SECONDS rc
  shift
  (cd "$FO_REPO" && dotnet "$FO_DLL" "$@" --out "$OUT/$label") > "$OUT/$label.log" 2>&1
  rc=$?
  printf '%-22s exit %d %5ds  %s\n' "$label" "$rc" "$((SECONDS - start))" \
    "$(grep -E '^   (PASS|FAIL|SKIPPED)' "$OUT/$label.log" | sed 's/ → .*//; s/^ *//' | tr '\n' ' ')" | tee -a "$OUT/results.txt"
}

hangfire_lane() { # <pg|ms> <connection arguments...>
  local lane=$1
  shift
  local hf=("$@" --runtime hangfire)
  run "$lane-deploy-surge" --scenario deploy-mid-run "${hf[@]}" --replicas 2 --scenario-runs 10 --surge
  run "$lane-deploy-rolling" --scenario deploy-mid-run "${hf[@]}" --replicas 2 --scenario-runs 10
  run "$lane-deploy-inproc" --scenario deploy-mid-run "$@" --runtime inmemory --scenario-runs 2
  run "$lane-pinned-surge" --scenario deploy-mid-run "${hf[@]}" --replicas 2 --scenario-runs 10 --surge --pinned
  run "$lane-pinned-rolling" --scenario deploy-mid-run "${hf[@]}" --replicas 2 --scenario-runs 10 --pinned
  run "$lane-pinned-inproc" --scenario deploy-mid-run "$@" --runtime inmemory --scenario-runs 2 --pinned
  run "$lane-multi" --scenario multi-replica-correctness "${hf[@]}" --replicas 3 --scenario-runs 1000 --concurrency 64
  run "$lane-long-wait" --scenario long-wait "${hf[@]}" --replicas 2 --scenario-runs 20 --park-interval 20s
  run "$lane-crash" --scenario crash-recovery "${hf[@]}" --replicas 3 --scenario-runs 600 --kills 6 --duration 40s --hangfire-invisibility 60s
  run "$lane-outage" --scenario store-outage "${hf[@]}" --replicas 3 --hangfire-invisibility 60s
  run "$lane-flood" --scenario signal-flood,client-disconnect "${hf[@]}" --parked 100,1000 --requests 600 --settle-timeout 90
  run "$lane-cron" --scenario cron-schedules "${hf[@]}" --replicas 3
}

servicebus_lane() {
  # The emulator throttles its namespace after about 1,000 operations and then stalls every sender for some seconds, so
  # this lane drives fewer runs and waits longer. A fresh emulator per scenario: leftovers would throttle the next one.
  local sb=(--backend sqlserver --connection-string "$FO_MSSQL_CS" --runtime servicebus --servicebus "$FO_SB_CS")
  run sb-deploy-surge --scenario deploy-mid-run "${sb[@]}" --replicas 2 --scenario-runs 3 --surge
  "$FO_SCRIPTS/sb-reset.sh"; run sb-deploy-rolling --scenario deploy-mid-run "${sb[@]}" --replicas 2 --scenario-runs 3
  "$FO_SCRIPTS/sb-reset.sh"; run sb-pinned-surge --scenario deploy-mid-run "${sb[@]}" --replicas 2 --scenario-runs 3 --surge --pinned
  "$FO_SCRIPTS/sb-reset.sh"; run sb-multi --scenario multi-replica-correctness "${sb[@]}" --replicas 3 --scenario-runs 200 --concurrency 64
  "$FO_SCRIPTS/sb-reset.sh"; run sb-long-wait --scenario long-wait "${sb[@]}" --replicas 2 --scenario-runs 20 --park-interval 20s
  "$FO_SCRIPTS/sb-reset.sh"; run sb-crash --scenario crash-recovery "${sb[@]}" --replicas 3 --scenario-runs 600 --kills 6 --duration 40s
  "$FO_SCRIPTS/sb-reset.sh"; run sb-outage --scenario store-outage "${sb[@]}" --replicas 3 --scenario-runs 60
  "$FO_SCRIPTS/sb-reset.sh"; run sb-flood --scenario signal-flood,client-disconnect "${sb[@]}" --parked 100,300 --requests 200 --concurrency 16 --settle-timeout 600
  "$FO_SCRIPTS/sb-reset.sh"; run sb-cron --scenario cron-schedules "${sb[@]}" --replicas 3
}

lanes=("$@")
[ ${#lanes[@]} -eq 0 ] && lanes=(pg ms sb)
case " ${lanes[*]} " in *" sb "*) "$FO_SCRIPTS/containers-up.sh" servicebus ;; *) "$FO_SCRIPTS/containers-up.sh" ;; esac || exit 2

for lane in "${lanes[@]}"; do
  case $lane in
    pg) hangfire_lane pg --backend postgresql --connection-string "$FO_PG_CS" & ;;
    ms) hangfire_lane ms --backend sqlserver --connection-string "$FO_MSSQL_CS" & ;;
    sb) servicebus_lane & ;;
    *) echo "unknown lane: $lane" >&2 ;;
  esac
  sleep 3
done
wait
"$FO_SCRIPTS/teardown.sh"

failed=$(grep -vc ' exit 0 ' "$OUT/results.txt")
echo "$(wc -l < "$OUT/results.txt" | tr -d ' ') scenario runs, $failed not clean. Reports: $OUT"
[ "$failed" -eq 0 ]
