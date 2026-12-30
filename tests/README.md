# Tests

Tests are split into three categories, each with its own project layout, CI cadence, and rules. **Pick the category before you start writing** — putting a test in the wrong bucket is how the suite gets flaky again.

## Categories

| Category | Folder | Project suffix | CI cadence | Rules |
|---|---|---|---|---|
| **Unit** | `tests/unit/` | `*.UnitTests` | Every push & PR (must pass) | Pure NSubstitute mocks; no I/O; no `Task.Delay > 50ms`; no containers; no HTTP. Total wall-clock target: **< 60 s**. |
| **Integration** | `tests/integration/` | `*.IntegrationTests` | Every PR + push to main | Hits real components: a database or the Service Bus emulator via Testcontainers, an ASP.NET Core `TestServer`, Hangfire in-memory. The `SqlServer`, `PostgreSQL`, `ServiceBus` and `Hangfire` projects need Docker. |
| **Regression** | `tests/regression/` | `FlowOrchestrator.RegressionTests` | Nightly (03:00 UTC) + push to `main` + `workflow_dispatch` | Timing-sensitive (cron, polling, timeout) and concurrency stress (64-task gate contests). Has its own `xunit.runner.json` with parallelization disabled. |

Outside the three categories, `tests/upgrade/FlowOrchestrator.UpgradeRehearsal/` rehearses the 1.34 → 2.0
upgrade end to end against the released 1.34.x packages and real databases (Docker). It is a script, not a
test project, and runs before every 2.0 release — see its [README](upgrade/FlowOrchestrator.UpgradeRehearsal/README.md).

`tests/stress/FlowOrchestrator.StressHarness/` runs several replicas as separate processes against real databases and the
Service Bus emulator: deploys with runs in flight, hard kills, signal floods, long loops. It is a console program that CI
compiles and nobody runs implicitly. Run its `scripts/matrix-release.sh` before a release and after a change to the engine's
continuation, loops, recovery or a runtime adapter — see its [README](stress/FlowOrchestrator.StressHarness/README.md).

`tests/unit/FlowOrchestrator.Docs.UnitTests/` reads the documentation. It compiles every `csharp` block, and compares the event ids, metrics,
endpoints, options, webhook inputs and links with the code. When it fails, correct the page. If a sample is a fragment on purpose, write
`<!-- not compiled: reason -->` on the line above it.

## Picker

When you write a new test, pick the project this way:

1. **What component are you testing?** — that gives you the prefix (e.g. `Core`, `InMemory`, `Hangfire`, `ServiceBus`, `Dashboard`, `SqlServer`, `PostgreSQL`, `Testing`).
2. **What kind of test?** — that gives you the suffix and folder:
   - Pure unit (mocks only) → `tests/unit/FlowOrchestrator.{Component}.UnitTests/`
   - Hits real infrastructure → `tests/integration/FlowOrchestrator.{Component}.IntegrationTests/`
   - Timing/concurrency/end-to-end stress → `tests/regression/FlowOrchestrator.RegressionTests/{Subfolder}/`

Examples:

| Test | Goes in |
|---|---|
| `FlowGraphPlanner` DAG evaluation, mocked store | `tests/unit/FlowOrchestrator.Core.UnitTests/Execution/` |
| Dapper query against a real SQL Server container | `tests/integration/FlowOrchestrator.SqlServer.IntegrationTests/` |
| Cron trigger fires after FastForwardAsync | `tests/regression/FlowOrchestrator.RegressionTests/Testing/` |
| 64-task concurrent dispatch claim race | `tests/regression/FlowOrchestrator.RegressionTests/Hosting/` or `/InMemory/` |

## Running locally

```bash
# Fast feedback while developing (≈ 30 s)
dotnet test FlowOrchestrator.UnitTests.slnx

# Before pushing anything that touches storage / dashboard / Hangfire wiring
dotnet test FlowOrchestrator.IntegrationTests.slnx

# Before merging anything that touches scheduling / polling / concurrency
dotnet test FlowOrchestrator.RegressionTests.slnx
```

## Anti-flakiness rules

These rules are **mandatory** — they are the reason the CI used to be flaky and the reason the test suite was reorganized.

1. **Never assert an upper bound on `Stopwatch.Elapsed`.** `Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2))` is the classic source of CI flake. Test correctness, not wall-clock speed.
2. **Never poll on a counter with a wall-clock deadline.** Patterns like `while (counter == 0) await Task.Delay(100)` are flaky on slow runners. Replace with a `TaskCompletionSource` that the handler/store/dispatcher resolves on the logical event you actually care about. Use `tcs.Task.WaitAsync(TimeSpan.FromSeconds(30))` to bound the wait.
3. **Be generous with timeouts.** When you must wait for real I/O or a real timer, default to ≥ 30 s. CI CPU contention is real.
4. **Concurrency stress goes in regression, not unit.** Anything with `Parallel.For`, `Task.WhenAll([...64 tasks])`, or `SemaphoreSlim`-style gate contests belongs in `tests/regression/` so it cannot block PRs while still catching regressions nightly.
5. **Real timers / real DB / real containers go in integration or regression, never unit.** Unit tests that use `Microsoft.AspNetCore.TestHost`, `Testcontainers.*`, or live `PeriodicTimer` are mis-categorized — move them.

## Layout

```
tests/
├── unit/
│   ├── FlowOrchestrator.Core.UnitTests/
│   ├── FlowOrchestrator.Dashboard.UnitTests/
│   ├── FlowOrchestrator.Docs.UnitTests/
│   ├── FlowOrchestrator.Hangfire.UnitTests/
│   ├── FlowOrchestrator.InMemory.UnitTests/
│   ├── FlowOrchestrator.PostgreSQL.UnitTests/
│   ├── FlowOrchestrator.ServiceBus.UnitTests/
│   └── FlowOrchestrator.SqlServer.UnitTests/
├── integration/
│   ├── FlowOrchestrator.Dashboard.IntegrationTests/
│   ├── FlowOrchestrator.Hangfire.IntegrationTests/
│   ├── FlowOrchestrator.InMemory.IntegrationTests/
│   ├── FlowOrchestrator.PostgreSQL.IntegrationTests/
│   ├── FlowOrchestrator.ServiceBus.IntegrationTests/
│   ├── FlowOrchestrator.SqlServer.IntegrationTests/
│   └── FlowOrchestrator.Testing.IntegrationTests/
├── regression/
│   └── FlowOrchestrator.RegressionTests/
│       ├── Execution/    # FlowGraphPlanner edge cases, PollableStepHandler boundaries
│       ├── Expressions/
│       ├── Hangfire/
│       ├── Hosting/      # Recovery concurrency stress
│       ├── InMemory/     # Dispatcher concurrency, periodic timer trigger
│       ├── Storage/
│       └── Testing/      # End-to-end cron, polling, timeout via FlowTestHost
├── benchmarks/           # BenchmarkDotNet; run by hand, results in docs/benchmarks/
├── shared/               # Store contracts that the test projects of all backends run
├── stress/               # FlowOrchestrator.StressHarness, see above
└── upgrade/              # FlowOrchestrator.UpgradeRehearsal, see above
```
