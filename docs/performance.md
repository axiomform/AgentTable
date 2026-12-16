# CLI performance measurements

## Running the benchmark

Run the optional [benchmark harness](../tests/Agentable.Benchmarks/Program.cs) from the repository root with the .NET 10 SDK. Run [functional checks](verification.md#release-checks) separately.

```powershell
dotnet run --project tests/Agentable.Benchmarks -c Release -- all 3
```

The first argument selects `small`, `medium`, `large`, `many` or `all`. The second is a positive repetition count. The defaults are `all` and 3. Use `small 1` for a quick check of the harness.

## Measurement method

Each scenario creates a temporary workspace with all eight scalar types. Each repetition launches a fresh CLI process for each operation.

| Operation | Work included in the measurement |
|---|---|
| `validate` | Discover and validate every table. |
| `generate` | Load and validate all tables, then stage and publish both output formats. |
| `update` | Run `row update` on the middle data row of the first workbook. Change one integer, validate, serialize, reopen, verify, back up and replace the workbook. |
| `apply100` | Run `row apply` to update the first 100 rows of the same workbook with distinct integers in one JSON batch. Include input parsing, validation, verification, backup and replacement. |

Each CSV row records the scenario, table count, rows per table, columns, operation, run number, elapsed milliseconds and peak working set in MiB. Timings include process startup and file I/O. The harness samples the process's peak working set every 20 ms.

Input creation, result checks and restoration occur outside the timings. The harness verifies table and row counts, checks the reported edits and compares the backup hash with the original. It restores the first workbook after each write and removes the temporary workspace after each scenario.

## Windows baseline on 2026-12-16

Commit `70a73de` recorded these measurements on Windows 11 x64 with a Core i5-12600KF, 64 GiB RAM, .NET SDK 10.0.401 and runtime 10.0.12. Each cell gives the median elapsed time and highest observed peak working set over three runs.

| Case | Tables × rows × columns | Validate | Generate | Update one row |
|---|---|---|---|---|
| `small` | 1 × 1,000 × 20 | 1.18 s / 98.5 MiB | 1.24 s / 102.5 MiB | 1.71 s / 119.2 MiB |
| `medium` | 1 × 10,000 × 30 | 2.37 s / 128.5 MiB | 2.51 s / 164.5 MiB | 5.09 s / 369.5 MiB |
| `large` | 1 × 100,000 × 30 | 9.30 s / 385.9 MiB | 9.35 s / 729.0 MiB | 29.99 s / 2,650.5 MiB |
| `many` | 100 × 100 × 20 | 4.05 s / 106.0 MiB | 4.25 s / 122.4 MiB | 1.27 s / 99.8 MiB |

The `large` update took 25.05 to 43.36 seconds across the three runs. Use these results for local comparisons. Repeat measurements under comparable load before drawing conclusions about regressions.

## Single-row and batch edits on 2026-12-16

With CLI commit `237abe8` and the `apply100` harness, three `medium` runs on the Windows machine above measured one 10,000-row, 30-column scalar workbook. Both write measurements start from the same bytes. The times cover one apply invocation with verification and backup. A separate preview incurs its own verification cost.

| Operation | Median | Range | Highest peak working set |
|---|---:|---:|---:|
| Update one row | 5.06 s | 5.05–5.42 s | 370.5 MiB |
| Apply 100 updates | 5.21 s | 5.19–5.40 s | 378.3 MiB |

## Recording a comparison

Record the date, commit, hardware, operating system, SDK and runtime for each run. Use the same scenarios and repetition count on both revisions. Report the median time and highest observed peak working set for each operation. Note the change under test, any differences in the environment and the spread of results when it affects the conclusion.
