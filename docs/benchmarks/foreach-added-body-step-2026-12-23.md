# ForEach: finding a body step a deploy added

A step added to a loop body while a run is inside the loop was never dispatched in the iterations that had already
started. The engine now looks for such a step when a completion in a loop neither enqueued work, nor admitted an
iteration, nor settled the loop. This page records what that check costs a loop whose body did not change.

## Setup

Stress harness, `foreach-scaling` (`prepare → ForEach(items){ c0 → c1 } → done`), in-memory store and runtime,
.NET 11, Release, Core Ultra 7 255H. `main` is `6042589`. Two alternating runs per build, three repetitions each; the
table shows the median of each run. Store calls are deterministic, wall time is not.

## Result

| ConcurrencyLimit | Items | store calls / iteration, `main` | store calls / iteration, this change | µs / iteration, `main` | µs / iteration, this change |
|---:|---:|---:|---:|---:|---:|
| 1 | 100 | 30.6 | 30.6 | 174 / 175 | 207 / 194 |
| 1 | 500 | 30.1 | 30.1 | 135 / 133 | 139 / 137 |
| 1 | 2000 | 30.0 | 30.0 | 104 / 90 | 100 / 113 |
| 16 | 100 | 36.6 | 36.6 | 134 / 137 | 150 / 124 |
| 16 | 500 | 37.3 | 37.3 | 80 / 85 | 81 / 121 |
| 16 | 2000 | 37.5 | 37.5 | 78 / 82 | 85 / 91 |
| 4000 (all at once) | 100 | 28.6 | 29.6 | 207 / 243 | 225 / 216 |
| 4000 (all at once) | 500 | 28.1 | 29.1 | 213 / 192 | 197 / 204 |
| 4000 (all at once) | 2000 | 28.0 | 29.0 | 207 / 213 | 244 / 218 |

- **Bounded loops** make no extra store call: a completion there enqueues the next step or admits the next iteration.
- **A loop that starts every iteration at once** pays one ledger point lookup per iteration, whatever its length. All
  first steps finish before the second ones start, so the last iteration is regularly seen with nothing running; the
  lookup tells "queued" from "never dispatched".
- **Status rows read per iteration are unchanged** (8.0, 15.5 and 9.0 at 2000 items), and the cost per iteration does
  not grow with the number of items.

## After a deploy that adds a step

An iteration that misses the step is found by scanning the loop once per iteration that settles, so the catch-up costs
O(missing iterations × steps in the run). It happens once per run that was inside the loop during the deploy.
