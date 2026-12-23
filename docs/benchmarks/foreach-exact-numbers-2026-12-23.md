# ForEach items keep exact numbers — 2026-12-23

JSON loop items used to turn every number that is not a 64-bit integer into `double`, which rounded large ids and
high-precision amounts. Loop items now use the conversion the Hangfire step envelope already had, which returns
`decimal` when `double` would lose digits. This page records what that costs.

`JsonValueMaterializerBenchmarks`: converting a `ForEach` source of 100 items. BenchmarkDotNet in-process job,
.NET 11, Release. *Before* is the 2.0.1 conversion, kept in the benchmark as the baseline.

| Items | Before | After | Ratio | Allocated before | Allocated after |
|---|---:|---:|---:|---:|---:|
| 100 whole numbers | 1.727 us | 2.213 us | 1.28 | 3.27 KB | 3.3 KB |
| 100 fractional numbers | 3.925 us | 4.975 us | 1.27 | 3.27 KB | 3.3 KB |
| 100 order objects | 40.648 us | 37.940 us | 0.93 | 96.17 KB | 79.02 KB |

That is about 5 ns more per whole number and 10 ns more per fractional number. Objects are faster and allocate 18 %
less, because the conversion no longer goes through LINQ.

The exactness check alone made fractional numbers 3.8 times slower (15.6 us). It is skipped when the number's text is at
most 16 characters: such a number has at most 15 significant digits, which `double` always holds.

```
dotnet run -c Release --project tests/benchmarks/FlowOrchestrator.Benchmarks -- --filter '*JsonValueMaterializerBenchmarks*'
```
