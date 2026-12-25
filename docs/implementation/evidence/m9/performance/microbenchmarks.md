```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.10251)
Intel Core Ultra 7 265 2.40GHz, 1 CPU, 20 logical and 20 physical cores
.NET SDK 10.0.405
  [Host] : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3

Toolchain=InProcessEmitToolchain  

```
| Method                                                             | Mean      | Error     | StdDev    | Gen0    | Gen1    | Gen2    | Allocated |
|------------------------------------------------------------------- |----------:|----------:|----------:|--------:|--------:|--------:|----------:|
| &#39;Validate, extract and publish a 25-signal report&#39;                 |  30.12 μs |  0.507 μs |  0.424 μs |  2.3193 |  0.6104 |       - |  36.44 KB |
| &#39;Validate, extract and publish a 75-signal report with 25 present&#39; |  38.09 μs |  1.241 μs |  3.522 μs |  2.6855 |  0.6714 |       - |  41.59 KB |
| &#39;Serialize a 500-observation SignalBatch&#39;                          | 522.52 μs | 18.348 μs | 54.100 μs | 20.5078 | 12.6953 | 12.6953 | 337.79 KB |
| &#39;Deserialize a 500-observation SignalBatch&#39;                        | 583.32 μs |  5.677 μs |  5.032 μs | 38.0859 | 13.6719 |       - | 594.86 KB |
