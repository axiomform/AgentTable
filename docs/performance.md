# CLI performance measurements

## Running the benchmark

Run the optional [benchmark harness](../tests/AgentTable.Benchmarks/Program.cs) from the repository root with the .NET 10 SDK. Run [functional checks](verification.md#release-checks) separately.

```powershell
dotnet run --project tests/AgentTable.Benchmarks -c Release -- all 3
```

The first argument selects `small`, `medium`, `large`, `many`, `localization` or `all`. The second is a positive repetition count. The defaults are `all` and 3. Use `small 1` for a quick check of the harness.

## Measurement method

The four scalar scenarios create temporary workspaces with all eight scalar types. Each repetition launches a fresh CLI process for each operation.

| Operation | Work included in the measurement |
|---|---|
| `validate` | Discover and validate every table. |
| `generate` | Load and validate all tables, then stage and publish both output formats. |
| `update` | Run `row update` on the middle data row of the first workbook. Change one integer, validate, serialize, reopen, verify, back up and replace the workbook. |
| `apply100` | Run `row apply` to update the first 100 rows of the same workbook with distinct integers in one JSON batch. Include input parsing, validation, verification, backup and replacement. |

Each CSV row records the scenario, table count, rows per table, columns, operation, run number, elapsed milliseconds and peak working set in MiB. Timings include process startup and file I/O. The harness samples the process's peak working set every 20 ms.

Input creation, result checks and restoration occur outside the timings. The harness verifies table and row counts, checks the reported edits and compares the backup hash with the original. It restores the first workbook after each write and removes the temporary workspace after each scenario.

## Localization on 2026-12-20

Run `dotnet run --project tests/AgentTable.Benchmarks -c Release -- localization 3`. The [fixture](../tests/AgentTable.Benchmarks/LocalizationBenchmark.cs) uses 1,000 quests with three references per row, 1,000 source entries and three translation workbooks. Each child process calls the CLI entry point with an attached .NET metrics listener. The additional CSV column `sourceOpens` counts source XLSX loads through the workbook reader. It excludes dependency hash checks and in-memory verification. The scalar scenarios leave that column empty.

The table gives median elapsed time and highest sampled peak working set across three Windows runs of CLI commit `c1ae0f5` with .NET SDK 10.0.401. The harness checks open counts on every run and restores the original translation bytes between runs.

| Operation | Median | Peak MiB | Source workbooks opened |
|---|---:|---:|---:|
| Resolve 10 quests in Simplified Chinese | 1.17 s | 104.0 | 3 |
| Resolve 1,000 quests in Simplified Chinese | 1.20 s | 108.5 | 3 |
| Summarize three translation locales | 1.21 s | 109.9 | 4 |
| Confirm 100 German translations | 1.39 s | 112.0 | 2 |
| Generate quests and four language bundles | 1.37 s | 110.8 | 5 |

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
