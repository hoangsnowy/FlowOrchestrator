# ForEach: a loop body that a deploy changed

When a deploy changes the body of a loop that a run is inside, the engine has to find the steps that the started
iterations miss. A loop records the version of its body when it fans out; the engine compares it on every completion in
the loop and takes a separate path when it differs. This page records what that costs a loop that did not change, and one
that did.

## A loop that did not change

Stress harness, `foreach-scaling` (`prepare → ForEach(items){ c0 → c1 } → done`), in-memory store and runtime, .NET 11,
Release, Core Ultra 7 255H. `main` is `6042589`. Two alternating runs per build, three repetitions each; the time columns
show the median of each run. Store calls are deterministic, wall time is not.

| ConcurrencyLimit | Items | store calls / iteration, `main` | this change | µs / iteration, `main` | this change |
|---:|---:|---:|---:|---:|---:|
| 1 | 100 | 30.6 | 30.6 | 189 / 213 | 217 / 201 |
| 1 | 500 | 30.1 | 30.1 | 141 / 198 | 156 / 146 |
| 1 | 2000 | 30.0 | 30.0 | 97 / 113 | 98 / 127 |
| 16 | 100 | 36.6 | 36.6 | 136 / 136 | 129 / 138 |
| 16 | 500 | 37.3 | 37.3 | 84 / 85 | 79 / 86 |
| 16 | 2000 | 37.5 | 37.5 | 81 / 78 | 69 / 81 |
| 4000 (all at once) | 100 | 28.6 | 28.6 | 227 / 230 | 233 / 217 |
| 4000 (all at once) | 500 | 28.1 | 28.1 | 195 / 213 | 198 / 244 |
| 4000 (all at once) | 2000 | 28.0 | 28.0 | 207 / 219 | 225 / 218 |

Status rows read per iteration are the same too (8.0, 15.5 and 9.0 at 2000 items). The version is in the loop's output,
which the engine reads on every completion anyway. Fanning a loop out costs one more output read, once per loop.

## A loop that changed halfway

The engine over the in-memory store, one worker, `ForEach(items){ a → b }`. After half of the loop a new version adds
`n` after `b`, and finishes the loop alone. The columns count from that point.

| ConcurrencyLimit | Items | store calls / step | status rows read / step | µs / step |
|---:|---:|---:|---:|---:|
| 1 | 100 | 15.0 | 93 | 252 |
| 1 | 500 | 15.0 | 443 | 479 |
| 1 | 2000 | 15.0 | 1,755 | 957 |
| 16 | 100 | 14.8 | 103 | 87 |
| 16 | 500 | 15.0 | 451 | 146 |
| 16 | 2000 | 15.0 | 1,763 | 666 |

Each iteration that ends reads the run's status map and its dispatch ledger once, so the cost of the rest of the loop is
O(iterations × steps in the run). That is what an exact count of the iterations at work takes when nothing about the older
iterations can be assumed. It applies only to runs that were inside the loop during the deploy, and to loops that 2.0.1 or
earlier started, which have no recorded version.
