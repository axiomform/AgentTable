---
name: agenttable
description: Use the AgentTable CLI to inspect, validate, edit, repair or migrate XML and XLSX configuration tables, manage fields, shared types and validation rules, restore schema backups, configure agenttable.yaml and generate target-specific proto3 and ProtoJSON. Use for AgentTable workspaces with paired Name.table.xml and Name.xlsx files or an explicit AgentTable request.
---

# AgentTable

Identify the user's workspace and preserve its instructions. Keep this skill outside configuration directories. Resolve CLI paths against the process working directory and YAML paths against the workspace root. Use `--json`, check the exit code and inspect `success` and `diagnostics`. Help and version are plain text. If working from the AgentTable source tree without an installed tool, build in Release and invoke `dotnet src/AgentTable.Cli/bin/Release/net10.0/agenttable.dll` in place of `agenttable`.

## Inspect the data

The examples use PowerShell. Substitute the actual directory, table, key and field paths.

```powershell
$work = './Config'
agenttable -w $work --json workspace show
agenttable -w $work --json schema list
agenttable -w $work --json schema show Item
agenttable -w $work --json schema types
agenttable -w $work --json schema rules
agenttable -w $work --json row get Item --key 1001 --with-source
$page = agenttable -w $work --json row list Item --where tradable=true --select 'id,sell_price' --limit 50 | ConvertFrom-Json
if (!$page.success) { throw ($page.diagnostics | ConvertTo-Json) }
$page.data
```

- XML defines the key, constraints, defaults and type names. Inspect `schema show` for declared `ref` targets and table rules, `schema types` for shared members and `schema rules` for workspace uniqueness. Only declared relationships are checked by the tool. Do not infer foreign keys from names.
- Use `row count` for totals. Repeated `--where path=value` filters are exact and conjunctive. A list returns `data.rows`, `total`, `offset`, `limit`, `hasMore` and `revision`. While `hasMore`, advance the offset by the number of rows received and pass the first revision to `--if-match`. Restart from fresh data on `CONFLICT`.
- `--select` returns literal path keys. Quote paths such as `'drops[0].count'`. Full rows omit absent optional fields. A selected missing field or array element projects to null. `--with-source` wraps each row in `sourceRow`, `values` and `defaulted`. For a single key, `row get --with-source` also supplies `data.revision` for `--if-match`. Leave inherited defaults blank unless the user wants an explicit value.

## Resolve references and review translations

- Inspect `schema show` for `display`, `kind`, `locale`, `ref` and `sourceMaxLength`. A business reference to the source catalog stores the key. Keep that key stable across wording changes. An ordinary table can declare a literal string display without a catalog.
- Use `row get Quest --key 42 --select 'rewards[0].item_id' --with-source --resolve --locale zh-Hans`. Read stored values in `values` and displays in `resolved`. Repeat `--locale` for additional languages. A draft retains its state and a missing translation has null text. Check `row refs Language --key item.wolf_fang.name` for direct physical uses and XML defaults. Check external callers separately before deleting keys.
- Page through resolved queries, reverse uses and `text list --locale zh-Hans --status Missing,Invalid,Changed,Unconfirmed` with `--if-view-match` set to the first `viewRevision`. Recheck that view before deriving edits. Use the separate workbook `revision` for writes. On conflict refresh the affected inputs.
- Review each key, context, template parameters, current text and `sourceRevision`. Preserve escaped braces and parameter names. Use ordinary row edits for source wording or drafts. Never assign `source_revision` or `confirmation` directly. Only confirm a translation that has been reviewed.
- For authorized translations, supply one UTF-8 batch to `text apply --locale zh-Hans --file ./translations.json --dry-run`. Each operation needs `op`, `key` and the reviewed `sourceRevision`. An `add` needs new `text`, an `update` needs exact `expect` and new `text`, and a `confirm` needs only the reviewed `expect` in addition to the common properties. Review changes and apply the identical payload with `--if-match` set to the preview's `revision`. Keep the backup path.
- Check `text status` and `text validate --target client --all-errors`. Use `--enabled` or `--locale <tag>` for every source key including drafts. Use `xlsx preview Quest --locale zh-Hans --out ./review` for an inspection copy outside the workspace and generated directories.

## Edit one workbook

Use `row add`, `row update` or an explicitly requested `row delete` for a single key. Prefer precise leaf assignments such as `--set 'drops[0].count=3'`. A whole object replaces omitted members with blanks and a whole array clears surplus slots. Treat input as literals. Compute requested values before invoking the CLI.

To blank an optional or defaulted scalar or enum use `row update Item --key 1001 --clear skill_id` or the update member `"clear":["skill_id"]`. Combine with `set` only on disjoint paths. Missing optional values skip value constraints. Explicit zero and false are present. Clearing a defaulted cell restores its XML default. JSON null is invalid.

For multiple edits, build one UTF-8 JSON batch per table. Use the XML names, short enum symbols, decimal strings for every `long` and `ulong` (including keys) and native JSON numbers for other numeric types. Use each typed key once. Include the key in an add's `set`. An update cannot change the key. A delete takes only `op` and `key` and removes owned detail rows.

```powershell
$edits = '{"operations":[{"op":"update","key":1001,"set":{"sell_price":"120"}},{"op":"update","key":1002,"set":{"sell_price":"240"}}]}'
$preview = $edits | agenttable -w $work --json row apply Item --stdin --dry-run --if-match $page.data.revision | ConvertFrom-Json
if (!$preview.success) { throw ($preview.diagnostics | ConvertTo-Json) }
$preview.data.changes
```

Use `--file ./edits.json` for a saved batch. If a query supplied the inputs, pass its revision when previewing. Review affected keys, before and after values and deletions. For preview-only requests, stop here. For authorized writes apply the same payload with the preview's input revision. A revision covers source bytes, directly related workbooks and applicable XML, including global rules. It does not bind the payload.

```powershell
$saved = $edits | agenttable -w $work --json row apply Item --stdin --if-match $preview.data.revision | ConvertFrom-Json
if (!$saved.success) { throw ($saved.diagnostics | ConvertTo-Json) }
$saved.data.backup
agenttable -w $work --json validate --table Item --all-errors
```

Run workspace-wide `validate --all-errors` for incoming references and global rules. A scoped validation checks the selected table and its direct reference indexes. On `REF_IN_USE`, inspect the reported source and avoid cascading edits. Check the write result before reporting success. Preserve the backup path. On a lock or conflict, inspect the current file and re-evaluate the change before retrying. Avoid writing the XLSX directly.

## Repair invalid rows

Run `validate --table Item --all-errors --json` with the workspace option. Normal queries and edits validate the input. Check the diagnostic file before choosing the table to repair. For a reported invalid cell, copy its exact `location` and `actual` to `row repair Item --location 'Data!D4' --expect 3 --value 2 --dry-run`. Check the intended value against the schema and user request. A null `actual` requires resolving the source problem separately. Never evaluate a formula or infer missing precision.

All errors must be resolved together. For multiple cells, pass `{"repairs":[{"location":"Data!D4","expect":"3","value":"2"}]}` to `row repair Item --stdin`. All three properties are strings. Preserve spaces, leading zeros and empty strings. Preview and conditionally apply as above.

## Schema changes

- For a new table, use `schema create` with explicit fields, then `xlsx create`. Keep table XML and its workbook together.
- For edits to fields, types, enum values, keys or rules, read [schema edits and recovery](references/schema-edits.md). Prefer V5 `schema` commands with the original XML intact. Inspect `schema refs`, `schema show`, `schema types` and `schema rules` as appropriate. Use one `schema apply` batch for related changes.
- Preview V5 edits, restore and recovery with `--dry-run`. Stop after preview for analysis-only requests. Apply an authorized, unchanged plan with `--if-match` and its `data.planRevision`. Save `data.backup.id` and `data.backup.directory` when a backup is returned. Run workspace-wide `validate --all-errors` after publication.
- If XML was already changed outside the CLI, inspect `schema validate` and `xlsx diff`. Use `xlsx sync` for an explicit single-workbook migration, with its own `--dry-run` and `data.revision`. Resolve ambiguous mappings against the original definitions. Use `--rename old=new` for a rename and `--drop` only for approved removal. A deleted field needs its original name and number reserved together. Review each affected workbook. An untracked workbook needs matching headers and valid data under the original XML before `--adopt`.
- On `CONFLICT`, inspect the changed sources and preview again. For `RECOVERY_REQUIRED` use the recovery workflow in the reference. Avoid direct XML or XLSX rewrites to work around a failed plan.

## Workspace settings and generation

Inspect `workspace show` for the global Protobuf package, file options and absolute output directories. Use the exact names in `data.targets`. An optional `agenttable.yaml` at the workspace root declares them. Keep tables and field definitions in XML.

```yaml
package: game.config
options:
  csharp_namespace: GameSDK.Config
targets:
  client:
    protoOut: ../Client/Protocol
    jsonOut: ../Client/Data
  server:
    protoOut: ../Server/Protocol
    jsonOut: ../Server/Data
```

- The package defaults to `config`. The same package and `options` apply to every table and shared protocol across targets. Compile targets independently.
- Use native Protobuf option names and single-line string values in `options`. The example sets the C# namespace to `GameSDK.Config` while preserving `game.config` in Protobuf. Omit `csharp_namespace` to infer `Game.Config`. Verify option support with the consumer toolchain.
- Set `target="client"` or `target="client,server"` on a table or field, including struct members. Omitting it inherits all enclosing targets, including newly added ones. Review unrestricted data before adding an export destination. The key must reach every target of its table. Shared types follow visible references. Enumerations remain complete.
- Check `schema show` and `schema types` for declared `targets`. A null list means inherited visibility. Row queries read complete data. Target-only changes leave the workbook layout unchanged. Run `schema validate` and workspace-wide `validate --all-errors` before generation.
- For one configured target, run `agenttable -w $work --json generate --target client`. To redirect that build, supply both `--proto-out` and `--json-out`. Use `generate --all-targets` only when all configured destinations are intended. Without configured targets use `agenttable -w $work --json generate --proto-out ./Protocol --json-out ./Data`.
- Check the returned target, table and output paths. Each selected directory maintains `.agenttable-manifest.json` and retires unmodified managed files that leave the export, even when no tables remain. Treat the manifest as build metadata. On `CONFLICT` or `MANIFEST`, inspect the named path and preserve external edits. Use fresh override directories for an isolated build.
- With a source catalog, set each named target's `localization` to `all`, `source` or `none`. The unnamed export uses `all`. Enable translations via `localization.locales.<tag>.enabled`. Check target-specific standalone keys and visible localized references. A participating target emits one `Localization.proto` and one JSON file per selected locale. Compile distinct protocol paths once and retain every data file.
