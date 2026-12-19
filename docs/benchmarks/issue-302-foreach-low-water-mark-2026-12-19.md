# #302 — ForEach settled-iteration count from a low-water mark — 2026-12-19

On every iteration settle of a bounded `ForEach`, `AdvanceLoopAsync` asks
`IFlowRunRuntimeStore.CountSettledIterationsAsync` how many iterations have settled. Every built-in store
answered by walking all of the loop's rows (InMemory: every step key of the run; SQL Server / PostgreSQL: a
range read over `{loop}.%`). That is O(n) per settle, so O(n²) per loop. The #189 frontier work made every
other per-completion read flat, which left this call as the one remaining linear term. The stress harness's
`foreach-scaling` measured it on InMemory, where it failed the flat-cost invariant (2 000 vs 100 iterations
≤ 1.3×) with ratios of 1.7–2.3× (exponent k ≈ 1.25). A `dotnet-trace` CPU profile put the count at 37 % of
active CPU at 1 000 iterations and 61 % at 4 000.

The fix: each store keeps a per-loop low-water mark `W` (every iteration below it is settled). A count
point-reads only the iterations from `W` to the first one that has not started, which costs
O(limit · |body|) per settle in steady state. The store falls back to the exact range count past a 512-key
budget and before it reports every iteration settled. The walk is in `src/Shared/LoopSettlementWalk.cs`; its
correctness rules are in the CHANGELOG entry.

## Setup

- `ForEachContinuationBenchmarks.RunToCompletion`: a whole `prepare → ForEach(items){ c0 → c1 } → done` run
  through the real engine on the in-memory store, with a FIFO in-process dispatcher
  (`tests/benchmarks/FlowOrchestrator.Benchmarks/Support/ForEachRunDriver.cs`).
- BenchmarkDotNet in-process job (`InProcessHostRuntimeConfig`): 1 launch, 2 warm-up, 8 measured
  iterations, `[MemoryDiagnoser]`. Intel Core Ultra 7 255H, .NET 11.0.0, Release.
- **Before** = `origin/main` `1ca4107`; **after** = `fix/302-foreach-low-water-mark`. Same benchmark
  parameters on both.
- **Noise caveat:** both columns were measured while the stress-harness matrix (SQL Server + Hangfire
  multi-replica) and a SQL Server integration suite were running on the same machine. Absolute times carry
  that contention; the two columns ran back to back under comparable load. Judge the *trend* in n.

```
dotnet run -c Release --project tests/benchmarks/FlowOrchestrator.Benchmarks -- --filter '*ForEachContinuationBenchmarks*'
dotnet run -c Release --project tests/benchmarks/FlowOrchestrator.Benchmarks -- --store-reads
```

## Whole run

| Items | Limit | Before mean | Before alloc | After mean | After alloc | Speed-up |
|---:|---:|---:|---:|---:|---:|---:|
| 100 | 1 | 2.119 ms | 1.87 MB | 1.628 ms | 1.92 MB | 1.3× |
| 500 | 1 | 20.557 ms | 9.25 MB | 8.578 ms | 9.49 MB | 2.4× |
| 2 000 | 1 | 278.004 ms | 35.42 MB | 39.100 ms | 36.44 MB | 7.1× |
| 100 | 16 | 2.225 ms | 2.29 MB | 2.074 ms | 2.53 MB | 1.1× |
| 500 | 16 | 20.178 ms | 11.62 MB | 11.725 ms | 12.97 MB | 1.7× |
| 2 000 | 16 | 267.325 ms | 46.75 MB | 51.274 ms | 52.02 MB | 5.2× |

Per iteration, 2 000 compared with 100 (the harness's flat-cost invariant):

| Limit | Before µs / iteration | After µs / iteration |
|---:|---|---|
| 1 | 21.2 → 139.0 (**6.6×**) | 16.3 → 19.6 (**1.20×**) |
| 16 | 22.3 → 133.7 (**6.0×**) | 20.7 → 25.6 (**1.24×**) |

Allocation per iteration is flat on both branches. The walk adds 2–11 % at 2 000 iterations, because the
in-memory store composes one `{loop}.{i}.{child}` key string per probed body child: O(limit · |body|)
short strings per settle, where the old count allocated nothing but cost O(n) CPU.

## Time inside `CountSettledIterationsAsync`, per run (`--store-reads`)

The row counts are deterministic and identical on both branches: 4.0 status rows per completion at limit 1
and 7.7 at limit 16. Only the time spent inside the count changes.

| Items | Limit 1 before | Limit 1 after | Limit 16 before | Limit 16 after |
|---:|---:|---:|---:|---:|
| 100 | 4.0 ms | 3.1 ms | 1.5 ms | 0.5 ms |
| 250 | 15.2 ms | 2.2 ms | 10.5 ms | 1.6 ms |
| 500 | 74.3 ms | 1.6 ms | 47.5 ms | 4.2 ms |
| 1 000 | 290.9 ms | 3.3 ms | 143.2 ms | 12.5 ms |
| 2 000 | 768.4 ms | 5.3 ms | 377.4 ms | 11.6 ms |

Before, the total grew quadratically (×2 items → ×2.6–4 time). After, it grows roughly linearly, which
means constant per settle. The small totals are timer-resolution noisy.

## SQL Server / PostgreSQL

These numbers have not been benchmarked yet. The same walk replaces the server-side range read (the
remarks in the stores record 3.3 ms over 2 000 loop rows on SQL Server and 5 ms on PostgreSQL, paid once per
settle) with key seeks over O(limit · |body|) keys in one to three round trips, plus one extra round trip to
read the mark and one conditional update when it advances. In the stress harness's `p2-ms-hf-perf` run, SQL
Server + Hangfire was already flat at n ≤ 1 000, because Hangfire dispatch latency of about 150 ms per
iteration masks the range read. The stress-harness `foreach-scaling` re-run against both databases is the
pending confirmation.
