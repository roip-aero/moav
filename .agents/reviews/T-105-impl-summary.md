The 15-minute endurance run is now going in the background. Nothing else CPU-heavy will run alongside it, so its latency figures stay usable.

So far:

| Check | Result |
| --- | --- |
| Harness build and format | pass |
| `--smoke` | exit 0 in 2m31s, with the peak-burst history loss printed as findings |
| Application tests, including 7 process-kill cases | 607 passed |
| Test project format | pass |

Still to do after this run: the full benchmark, BenchmarkDotNet, the 2-hour retention run and the evidence README.

The diagnostic is running and takes about 5 minutes. It will show whether the one-hour series query is what starves the recorder, or whether the recorder can't sustain 300 reports/s on its own as the database grows.

The 15-minute run is going. I'll start the full benchmark when it finishes.

The full benchmark is running and takes roughly 15 to 25 minutes.

The fix is in source. When the 115-minute run finishes, around two hours from now, I'll:

1. Re-run format, smoke, the tests and the benchmark on the final code.
2. Add the retention results.
3. Write the evidence README.
