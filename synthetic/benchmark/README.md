# Benchmark workload

Invented workload of `BenchmarkProvider` (origin `demo.benchmark`), from the reproducible fixture in
[verification.md](../../docs/specification/verification.md#workloads). `definition.json` is embedded in the provider and
follows `definition.schema.json`. `BenchmarkOptions.DefinitionPath` replaces it.

| Group | Reports | Signals each | Present each | Reports/s each |
| --- | --- | --- | --- | --- |
| fast | 50 | 25 | 25 | 5 |
| slow | 50 | 75 optional | 25, cycling | 1 |

Sustained, that is 300 reports/s, 7,500 present values/s and 2,500 absent fields/s. The peak profile multiplies the rate by
5 for the first 10 seconds after each start (1,500 reports/s), then returns to sustained.

These are workload settings. No performance has been measured.
