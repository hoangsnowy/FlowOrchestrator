# FlowOrchestrator stress harness

A console host that measures what the unit, integration and regression suites structurally cannot
(CLAUDE.md, *Performance Standards → Measure — do not assert*):

- per-step engine overhead and throughput, as numbers you can put next to Temporal / Dapr Workflow;
- the **trend** of per-iteration cost over long `ForEach` runs — the O(n²) detector;
- signal floods (duplicates, late signals) through the real HTTP endpoint;
- client disconnects at random points of trigger / webhook / signal requests;
- crashes, deploys and multiple replicas sharing SQL Server / PostgreSQL, on Hangfire and on Service Bus.

It is in `FlowOrchestrator.slnx` so CI keeps it compiling, and in **no** test filter, so nothing runs
it implicitly. It is a measurement tool: it reports numbers plus a short list of explicit invariants,
and only those invariants decide PASS / FAIL.

## Running

Always Release, on an otherwise idle machine (no Aspire host, no container churn, no IDE build) —
benchmarking a loaded box publishes noise.

```bash
dotnet build tests/stress/FlowOrchestrator.StressHarness -c Release
dotnet tests/stress/FlowOrchestrator.StressHarness/bin/Release/net11.0/FlowOrchestrator.StressHarness.dll --scenario all
```

or `dotnet run -c Release --project tests/stress/FlowOrchestrator.StressHarness -- --scenario all`.
`--help` prints every option. The common ones:

| Option | Default | Meaning |
|---|---|---|
| `--scenario` | `all` | `throughput`, `foreach-scaling`, `signal-flood`, `client-disconnect`, `crash-recovery`, `multi-replica-correctness`, `long-wait`, `deploy-mid-run`, `cron-schedules`, `store-outage`, or a comma-separated list |
| `--backend` | `inmemory` | `inmemory`, `sqlserver`, `postgresql` (the last two need `--connection-string`) |
| `--runtime` | `inmemory` | `inmemory` (Channel), `hangfire` (Hangfire.SqlServer / Hangfire.PostgreSql / Hangfire.InMemory storage per backend) or `servicebus` (with `--servicebus <connection string>`) |
| `--replicas` | `1` | hosts sharing the backend (needs a SQL backend) |
| `--duration` | — | throughput: run closed-loop for e.g. `60s` instead of a fixed `--runs` |
| `--out` | `artifacts/stress/<utc>` | report directory (git-ignored) |

Exit code: `0` every invariant held, `1` an invariant failed, `2` usage error, `3` a scenario crashed.

## Output

Per scenario, `<scenario>.json` (everything, machine-readable) and `<scenario>.md` (tables + verdicts),
plus `summary.md`. Every file starts with the run metadata: UTC time, git SHA (`-dirty` when tracked
files were modified), backend, runtime, replica count, CPU, cores, memory, OS, .NET version, GC mode,
build configuration and the exact command line. A number without that header is not reproducible.

## How the numbers are taken

The host is a real `WebApplication` on Kestrel (`127.0.0.1:0`) with the dashboard API mapped, in the
`Production` environment, configured exactly like an application would (`AddFlowOrchestrator`,
`UseInMemory` / `UseSqlServer` / `UsePostgreSql`, `UseInMemoryRuntime` / `UseHangfire`). The library
is not modified; all measurement happens through public seams:

| Instrument | Seam | Measures |
|---|---|---|
| Timing decorator | `IFlowOrchestrator` (every runtime calls `RunStepAsync` through it) | wall time of each step execution |
| Handler clock | the harness's `NoOp` handler adds its own time to an `AsyncLocal` box | handler time, subtracted to get **engine overhead** |
| Counting decorators | `IFlowRunStore`, `IFlowRunRuntimeStore`, `IFlowRunControlStore`, `IOutputsRepository`, `IFlowSignalStore`, `IFlowStore` — every member forwarded, including default interface members | round trips, time and **rows returned** per operation |
| Completion tracker | `IFlowEventNotifier` | `run.started` / `run.completed` as `TaskCompletionSource`s — the harness waits on logical events, never polls |
| Execution ledger | written by the `NoOp` handler | how many times each (run, step) handler body ran — the "execute once" check |
| Request tap | outermost middleware | server-side final status per endpoint and every exception that escaped an endpoint |
| Log capture | `ILoggerProvider` (Warning+) | errors a client disconnect must not produce |

**Engine overhead per step** = `RunStepAsync` wall time − handler time. It includes the claim, the
termination check, step start/complete writes, output save, DAG continuation and the dispatch of the
successor — everything FlowOrchestrator adds around user code — and excludes queue time in the
runtime, which shows up in run latency instead. CPU and allocation per step are process-wide (they
include the runtime adapter and Kestrel), and include the harness's own instruments, which are small
and constant across commits.

## Scenarios and how to read them

### throughput

`--concurrency` runs of a `--steps`-step linear no-op flow kept in flight (closed loop), after
`--warmup-runs` discarded runs. Reports runs/s and steps/s per replica, engine overhead p50/p95/p99,
trigger→completed latency, CPU µs and bytes allocated per step, and store round trips per step by
operation. `--bare` drops the store decorators to measure the undecorated engine (store columns are
then omitted). Invariants: every run terminal and `Succeeded`, every step executed exactly once,
one `run.completed` per run, no Error logs.

### foreach-scaling — the O(n²) detector

`prepare → ForEach(items){ c0 → … } → done` for every size in `--sizes` (100…2000) and every
`ConcurrencyLimit` in `--limits` (1, 16), `--repeat` times each, **each run on a fresh host** so rows
from an earlier run cannot inflate a later one (one discarded warm-up run first).

- **Pass criterion (the statistical test):** the median per-iteration cost (wall ÷ items) at the
  largest size is at most `--flat-ratio` (default 1.3×) the median at the smallest size.
- Alongside it, an OLS fit of `log(wall) = a + k·log(items)` over every run, with the 95 % CI on
  `k`. `k ≈ 1` is linear in run size (flat per-iteration cost), `k ≈ 2` is O(n²). If the CI excludes 1
  the growth is real, not noise — use it to judge a borderline ratio.
- `late/early iteration gap`: mean time between consecutive iteration starts in the last quarter of
  a run ÷ the first quarter of the same run. A within-run view of the same trend.
- **Status rows per iteration**: rows returned by `GetStepStatusesAsync` ÷ items. This one is
  deterministic — independent of machine speed — and is the clearest O(n)-per-step signal: on
  InMemory a status-map copy is cheap enough to hide in wall time for a while, but if rows per
  iteration double when the run doubles, every step completion is reading the whole run.

A flat trend is the pass condition. A rising one is a bug even when every other assertion is green.

### signal-flood

For each K in `--parked`: K runs parked in `WaitForSignal`, then K × (1 + `--duplicates`) signals
through `POST /flows/api/runs/{id}/signals/go` in random order with `--concurrency` in flight, then
one late signal per run after it resumed. A discarded small level runs first as warm-up.
Resume latency = request that was answered *delivered* was sent → first instruction of the step
after the wait. The per-call cost of `IFlowSignalStore.DeliverSignalAsync` is fitted against K: an
exponent near 0 means a delivery is independent of other parked runs, near 1 means it scans them all.
Invariants: every run resumed, exactly one *delivered* answer per run, the post-wait step ran exactly
once, late signals never *delivered*, no 5xx, no Error logs.

### client-disconnect

`--requests` trigger (manual endpoint) and webhook requests with a `--body-kib` body written in 4 KiB
chunks, `--abort-fraction` of them abandoned by the client at a random point: **mid-upload** (the
connection is reset before a random chunk), **after-upload** (cancelled a random 0–window µs after the
last byte, while the server is working), or on a **timer** (uniform in a window calibrated to 1.5 ×
the p90 of 30 un-aborted requests). Every abandoned request is retried with the same
`Idempotency-Key`, as a well-behaved client would. Then one signal per run, with the same abort
plans and retries. Invariants: no request id answered 200 without a stored run (lost), no request id
with two runs (duplicated), the answered run id is the stored one, every run finished, every step
executed once, **no exception escaped an endpoint** (request tap) and **no Error-level log entry**
(CLAUDE.md: an aborted request must not surface as an error).

### Multi-process scenarios

Replicas are child processes of the harness (`--role worker`) sharing one database (SQL Server or
PostgreSQL) and one runtime (Hangfire — Hangfire.SqlServer or Hangfire.PostgreSql job storage, the
latter referenced by the harness only — or Service Bus). Handlers write a durable start/end ledger
(`StressLedger` / `stress_ledger`), and an engine decorator records every built-in `WaitForSignal`
invocation, so invariants are checked against what actually executed.

- **crash-recovery** — runs paced over `--duration`, `--kills` hard kills (`Process.Kill`) each followed
  by a restart. Invariants: no run left Running, every interrupted step ran again, no step ran again after its
  completion was recorded, no run lost once the client re-delivers its trigger. A step whose handler had ended
  but whose completion was not recorded yet runs again (at-least-once); it is counted, not failed.
- **multi-replica-correctness** — parallel branches, a ForEach whose body polls, a WaitForSignal released
  through a random replica, a step that fails once and is retried through the API, a per-minute cron.
- **long-wait** — `WaitForSignal` with `--park-interval` (default 20 s) so a parked step is re-invoked
  many times; hard-kill + restart of every replica, rolling deploy of a compatible v2 manifest, signals
  8 s before / after a 60 s `timeoutSeconds`. Runs with the InMemory runtime too (single replica).
- **deploy-mid-run** — thirteen manifest changes deployed while runs are in flight: append, insert, rename and
  remove a step, a new `runAfter`, a new entry step, remove a parked wait, remove / rename / replace a loop, a
  step added to the body of a loop that is running, and a step type whose handler is gone. Invariants: every run does what `docs/articles/versioning.md`
  says, finishes, and runs no step twice. The default deploy restarts one replica at a time. **`--surge`** starts the
  new replicas before it stops the old ones, the default in Kubernetes: no startup recovery runs after the old version
  stopped, so a bug in the overlap shows. Run both. **`--pinned`** pins the flows (`UseManifestPinning`): every run must
  finish on the steps of v1, whatever v2 changed; runs that need the missing handler must be listed as blocked, and
  finish after a third deploy that has it again.
- **cron-schedules** — once per tick, cron change and pause / resume through the dashboard API, graceful
  and hard restarts just before a tick (double-fire check). Takes about 28 minutes.
- **store-outage** — the scenario's database is taken away three times for 12 s while the replicas run steps, and no
  replica is restarted, so only the running hosts can finish the runs. Other runs wait for a signal, which is sent as the
  database goes. Invariants: no run left Running, every signal wakes its run, the cron flow
  keeps firing, no tick completes two runs. After that every connection is cut several times a second for 12 s while runs are
  triggered: no step may fail because of it, and every trigger that got an answer has its run. Workers are expected to log Errors here. The other lanes' databases are not touched.

Every multi-process scenario ends by stopping its replicas, and also fails when a worker logged an Error or did not
shut down by itself. The one line that the engine logs for a step which the scenario makes fail does not count. A replica that dies on shutdown can leave a storage lock behind that stalls the others for minutes
while every other number still looks right.

**A new scenario or variant must fail on the code that has the bug it is meant to catch.** Run it on that commit first.
The `loop-body-*` variants passed on a broken build until `--surge` existed.

**Service Bus:** the emulator cannot create entities, so generate its config first —
`--role sb-config --out <dir>/Config.json` — then start `mcr.microsoft.com/azure-messaging/servicebus-emulator`
with that file mounted at `/ServiceBus_Emulator/ConfigFiles/Config.json` (plus its SQL Server sidecar), and run
with `--runtime servicebus --servicebus "Endpoint=sb://localhost:<port>;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true"`.
Use a **fresh emulator per run**: messages left over from an interrupted run reference databases that no
longer exist and throttle every processor. Emulator 2.x requires the namespace name `sbemulatorns` and caps
duplicate detection at 5 min; the cron queue's window is set to 20 s so the restart double-fire case is
reachable with a per-minute cron.

**A real Service Bus namespace** (Standard or Premium; Basic has no topics): put the connection string into a file and
pass `--servicebus @<file>`. The arguments are written into every report and into the command lines of the workers, and
the key must not be. The runtime creates its topic, subscriptions and cron queue there. Delete `flow-steps` and
`flow-cron-triggers` after each scenario, for the same reason as above. A namespace finds what the emulator hides: it
takes seconds instead of milliseconds until a host has started, and its clock is not that of the hosts.

**Container memory:** give SQL Server a cap (`MSSQL_MEMORY_LIMIT_MB`) below the container limit — every
measurement creates a database, and an uncapped server inside a 4 GB container was OOM-killed after ~30.

## Scripts (`scripts/`)

Bash (Git Bash on Windows, or Linux). Everything resolves from the script location; ports, passwords and connection
strings come from environment variables documented at the top of `scripts/env.sh`. Containers are named `fo-stress-*`,
so run one matrix at a time. The scripts touch no other container.

```bash
dotnet build tests/stress/FlowOrchestrator.StressHarness -c Release
S=tests/stress/FlowOrchestrator.StressHarness/scripts
$S/matrix-release.sh                     # every correctness scenario on three setups, about 60 min
$S/matrix-release.sh pg                  # one lane: pg, ms or sb
$S/ab-performance.sh ../baseline         # this checkout against another one, about a minute
```

| Script | Does |
|---|---|
| `matrix-release.sh` | The release gate. PostgreSQL + Hangfire, SQL Server + Hangfire and SQL Server + Service Bus run side by side; exit code 1 when any scenario failed. Its timings mean nothing, because the lanes share the machine. |
| `ab-performance.sh` | Throughput and loop scaling of two checkouts, alternating. Compare the store calls per iteration first: they are deterministic. |
| `containers-up.sh [servicebus]` | Starts the database containers, memory-capped (and a fresh emulator with `servicebus`), and waits until they are ready. |
| `sb-reset.sh` | Regenerates the emulator `Config.json` (`--role sb-config`) and recreates the emulator and its SQL Server from scratch. |
| `teardown.sh` | Removes every `fo-stress-*` container and network, and orphaned workers. |

A concurrent Testcontainers suite once OOM-killed the SQL Server container mid-run. Discard and repeat any run that
overlapped an infrastructure failure; the reports mark a host stall themselves.

## Anti-flakiness

The harness follows the repo rules even though it is not a test: it waits on logical events
(`run.completed`, waiter registrations, `RunStepAsync` completions, server idle) with a generous
`--settle-timeout` (default 300 s), and never asserts an upper bound on elapsed time. Timing numbers
are reported, not asserted; the only timing-derived verdict is the foreach-scaling *ratio*, which
divides out absolute speed.
