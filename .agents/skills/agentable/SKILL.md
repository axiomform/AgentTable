---
name: agentable
description: Use the Agentable CLI to inspect, validate, edit, repair or migrate XML and XLSX configuration tables and generate their proto3 and ProtoJSON outputs. Use for Agentable workspaces identified by paired Name.table.xml and Name.xlsx files or an explicit Agentable request.
---

# Agentable

Identify the user's workspace and preserve its instructions. Keep this skill outside configuration directories. Resolve `-w`, input files and generation paths against the process working directory. Use `--json`, check the exit code and inspect `success` and `diagnostics`. Help and version are plain text. If working from the Agentable source tree without an installed tool, build in Release and invoke `dotnet src/Agentable.Cli/bin/Release/net10.0/agentable.dll` in place of `agentable`.

## Inspect the data

The examples use PowerShell. Substitute the actual directory, table, key and field paths.

```powershell
$work = './Config'
agentable -w $work --json schema list
agentable -w $work --json schema show Item
agentable -w $work --json schema types
agentable -w $work --json row get Item --key 1001 --with-source
$page = agentable -w $work --json row list Item --where tradable=true --select 'id,sell_price' --limit 50 | ConvertFrom-Json
if (!$page.success) { throw ($page.diagnostics | ConvertTo-Json) }
$page.data
```

- XML defines the key, constraints, defaults and type names. Use `schema types` for shared definitions. Cross-table relationships require independent evidence. A successful validation cannot establish that every referenced game ID exists.
- Use `row count` for totals. Repeated `--where path=value` filters are exact and conjunctive. A list returns `data.rows`, `total`, `offset`, `limit`, `hasMore` and `revision`. While `hasMore`, advance the offset by the number of rows received and pass the first revision to `--if-match`. Restart from fresh data on `CONFLICT`.
- `--select` returns literal path keys. Quote paths such as `'drops[0].count'`. A missing array element projects to null. `--with-source` wraps each row in `sourceRow`, `values` and `defaulted`. For a single key, `row get --with-source` also supplies `data.revision` for `--if-match`. Leave inherited defaults blank unless the user wants an explicit value.

## Edit one workbook

Use `row add`, `row update` or an explicitly requested `row delete` for a single key. Prefer precise leaf assignments such as `--set 'drops[0].count=3'`. A whole object replaces omitted members with blanks and a whole array clears surplus slots. Treat input as literals. Compute requested values before invoking the CLI.

For multiple edits, build one UTF-8 JSON batch per table. Use the XML names, short enum symbols, decimal strings for every `long` and `ulong` (including keys) and native JSON numbers for other numeric types. Use each typed key once. Include the key in an add's `set`. An update cannot change the key. A delete takes only `op` and `key` and removes owned detail rows.

```powershell
$edits = '{"operations":[{"op":"update","key":1001,"set":{"sell_price":"120"}},{"op":"update","key":1002,"set":{"sell_price":"240"}}]}'
$preview = $edits | agentable -w $work --json row apply Item --stdin --dry-run --if-match $page.data.revision | ConvertFrom-Json
if (!$preview.success) { throw ($preview.diagnostics | ConvertTo-Json) }
$preview.data.changes
```

Use `--file ./edits.json` for a saved batch. If a query supplied the inputs, pass its revision when previewing. Review affected keys, before and after values and deletions. For preview-only requests, stop here. For authorized writes apply the same payload with the preview's input revision. A revision checks source bytes only. It does not bind the payload.

```powershell
$saved = $edits | agentable -w $work --json row apply Item --stdin --if-match $preview.data.revision | ConvertFrom-Json
if (!$saved.success) { throw ($saved.diagnostics | ConvertTo-Json) }
$saved.data.backup
agentable -w $work --json validate --table Item --all-errors
```

Check the write result before reporting success. Preserve the backup path. On a lock or conflict, inspect the current file and re-evaluate the change before retrying. Avoid writing the XLSX directly.

## Repair invalid rows

Run `validate --table Item --all-errors --json` with the workspace option. Normal queries and edits validate the input. For a reported invalid cell, copy its exact `location` and `actual` to `row repair Item --location 'Data!D4' --expect 3 --value 2 --dry-run`. Check the intended value against the schema and user request. A null `actual` requires resolving the source problem separately. Never evaluate a formula or infer missing precision.

All errors must be resolved together. For multiple cells, pass `{"repairs":[{"location":"Data!D4","expect":"3","value":"2"}]}` to `row repair Item --stdin`. All three properties are strings. Preserve spaces, leading zeros and empty strings. Preview and conditionally apply as above.

## Schema changes and generation

- For a new table, use `schema create` with explicit fields, then `xlsx create`. Inspect `--help` for array layouts. Keep table XML and its workbook together.
- Before changing XML, inspect `xlsx diff <table>`. If an untracked workbook matches the original schema, preview and apply `xlsx sync <table> --adopt` first. Preserve field numbers. Reserve a removed name and number together.
- Validate edited XML with `schema validate`. Check `xlsx diff` again and supply every mapping explicitly. Preview `xlsx sync` with `--dry-run`. Check removed values, fills, conversions and order. Use `--rename old=new` for a rename and `--drop` only for authorized removal. Move arrays between sheet and column layouts in a separate `--relayout` migration. Review every workbook affected by shared definitions.
- Apply authorized migrations with `--if-match` and verify the results. Run workspace-wide `validate --all-errors` before generation. Use the requested `generate --proto-out <directory> --json-out <directory>` destinations. The CLI leaves unrelated and stale generated files in place.
