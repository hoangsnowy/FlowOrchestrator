#!/usr/bin/env bash
# Compares throughput and loop scaling of two checkouts on the in-memory store, in about a minute. The builds alternate,
# so a drift of the machine hits both. Store calls and status rows per iteration are deterministic: any difference there is real. Wall
# time is not; judge it by the spread between the rounds of one build.
#
# Prerequisites: a Release build of the harness in both checkouts, and an otherwise idle machine.
#   usage: ab-performance.sh <baseline checkout> [rounds]        the other side is the checkout this script is in
source "$(dirname "${BASH_SOURCE[0]}")/env.sh"
base=$(cd "${1:?usage: ab-performance.sh <baseline checkout> [rounds]}" && pwd) || exit 2
rounds=${2:-2}
rel=tests/stress/FlowOrchestrator.StressHarness/bin/Release/net11.0/FlowOrchestrator.StressHarness.dll
for dir in "$base" "$FO_REPO"; do
  [ -f "$dir/$rel" ] || { echo "no Release build of the harness in $dir" >&2; exit 2; }
done
OUT="$FO_ARTIFACTS/ab"
rm -rf "$OUT"; mkdir -p "$OUT"
for round in $(seq 1 "$rounds"); do
  for side in base this; do
    dir=$FO_REPO; [ "$side" = base ] && dir=$base
    (cd "$dir" && dotnet "$rel" --scenario throughput,foreach-scaling --runs 5000 --sizes 100,500,2000 --limits 1,16,4000 --repeat 3 \
      --out "$OUT/$side-$round") > "$OUT/$side-$round.log" 2>&1 || echo "$side round $round: not clean, see $OUT/$side-$round.log"
  done
done
for side in base this; do
  for round in $(seq 1 "$rounds"); do
    echo "== $side, round $round: limit 1, then 16, then all at once"
    echo "   items | us/iteration | store calls | status rows | KB allocated (per iteration)"
    grep -hE '^\| (100|500|2000) \|' "$OUT/$side-$round/foreach-scaling.md" | cut -d'|' -f2,4,7,8,9
    grep -hE '^\| (Engine overhead|Allocated)' "$OUT/$side-$round/throughput.md"
  done
done
