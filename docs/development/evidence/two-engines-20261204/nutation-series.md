# IAU 1980 nutation reduction diagnostic

## Construction

The 106-term Meridian evaluation runs from the smallest table rows toward the largest with compensated longitude and obliquity sums. The diagnostic partitions that same row order into six 16-term chunks and one 10-term chunk. Each chunk computes two compensated sums. A second compensated fold consumes the partial values in ascending logical chunk order. Direct and parallel execution call the same chunk routine and the same final fold. Each worker writes one private result slot for an epoch and chunk. The candidate and Meridian share argument reduction, harmonic evaluation, position rotation, TT validation, and construction of the model-specific replay record.

The candidate uses the version `diagnostic/iau1980-106-neumaier-chunk16/1`. Meridian replay rejects this identifier. The comparison checks the remaining replay fields against the Meridian record at each epoch.

## Measurements

This is a diagnostic workload. The separate DE440s Earth–Moon benchmark is the author-selected formal workload. The nutation inputs are the complete SHA-256-pinned IERS 1996 Table 5.1, 193 evenly spaced TT epochs spanning approximately 1.92 years around J2000, and the MOD position (2751, −1395, 6200) km. The output contains three TOD coordinates and five angular quantities. The two JSON reports record the table and input hashes, epoch spacing, runtime, CPU identifier, UTC timestamps, per-batch monotonic ticks, and process-wide GC allocations. The host was a Xeon E-2174G with eight visible logical processors running .NET 10.0.14 x64 on Windows. Each series used three warmups and fifteen timed batches.

The pre-implementation Meridian run had a batch P50 of 3.2517 ms. In the comparison run, the candidate agreed with direct Meridian to 15 significant digits at the minimum, 15 at P01, and 17 at the median across 1,544 finite components. The metric caps exact matches at 17. At each worker limit of 1, 2, 4, and 40, the candidate's direct and parallel outputs differed by zero bits.

| Schedule and worker ceiling | Meridian P50 ms | Candidate P50 ms | Candidate throughput / Meridian |
| --- | ---: | ---: | ---: |
| Direct, 1 | 2.7649 | 3.2115 | 0.965 |
| Parallel, 1 | 3.1551 | 3.2385 | 0.111 |
| Parallel, 2 | 39.6353 | 24.1437 | 1.804 |
| Parallel, 4 | 34.0686 | 36.8622 | 0.925 |
| Parallel, 40 | 15.5276 | 31.9906 | 0.557 |

The ratio uses all elapsed ticks. Meridian parallelizes independent epochs, while the candidate schedules epoch/term chunks at the same host worker ceiling. Direct allocation per batch was 52,632 bytes for Meridian and 83,624 bytes for the candidate. The largest single sample in the candidate's one-worker parallel series was 288.4716 ms. That sample contributes to its throughput ratio. Raw P99 values and all observations are in [the comparison](nutation-comparison.json) and [the earlier baseline](nutation-baseline.json).

## Decision and remaining evidence

The compensated tree stays in the validation project. Throughput fell in direct execution and at three of the four parallel ceilings. The two-worker observation alone does not establish a general advantage. The timer covers full transformations and result/provenance allocation. It excludes test comparisons, table registration, and serialization. The series ran sequentially on one machine. Physical DRAM traffic, other hardware, and a formal floating-point error bound were not measured or proved.

From the repository root, the validation command accepts an unused JSON output path for each run.

```sh
dotnet run -c Release --project tests/SPICE.NET.Validation -- --nutation-series-benchmark baseline baseline.json
dotnet run -c Release --project tests/SPICE.NET.Validation -- --nutation-series-benchmark compare comparison.json
```
