# AgentTable schema editing and recovery

Start with the original XML and workbook pair. Use `agenttable -w $work --json` before the commands below. If the executable lacks `schema apply`, use the current Release CLI from the AgentTable source tree when available.

## Choose the scope

- Use `schema refs Item --field id` to locate incoming references, rules and physical columns. For a shared type use `schema refs ItemStack`. For a local type use `schema refs Stage --local Info`. A dependency query reads declarations. Preview also opens the workbooks.
- Check `xlsx diff <table>` for affected workbooks. Resolve drift in the original layout first. For a matching untracked workbook, preview `xlsx sync <table> --adopt --dry-run` and conditionally apply that same adoption if authorized.
- Use `schema field add Item weight --type int --default 0 --dry-run` for a single table field. For a shared struct, use `schema field add ItemStack bonus --shared --type int --default 0 --dry-run`. For a local struct, use `schema field add Stage weight --local Info --type int --default 0 --dry-run`.
- Use `schema field rename Item sell_price price --dry-run` to keep the number and migrate the original values. `schema field drop Item description --dry-run` previews removing the column and reserving both its name and number. Apply a drop only when the user requested removal of those values.
- For a new shared type try `schema type add Reward --kind struct --field item_id:int --field count:int --dry-run` or `schema type add Grade --kind enum --value NONE=0 --value COMMON=1 --dry-run`. Add `--table Stage` to declare a local type. Retire an enum symbol only after resolving cell and default uses.
- Use `schema rule add Item --type rowCount --min 1 --dry-run` for a table rule. A global rule uses a file stem, for example `schema rule add Resource --global --type uniqueAcross --fields Item.id,Shop.id --dry-run`. Read the original `index` and `digest` from `schema show` or `schema rules` for updates and drops. Use `schema rule drop Item 0 --expect <digest> --dry-run` only for a requested deletion. Updates specify the entire replacement rule.

## Preview a batch

Use exact XML names and original identifiers for existing declarations. Specify the final spelling in new declarations and explicitly replaced references. Renaming an existing field rewrites its bound uses. Review each `reference.update` in the plan. A rename never requires dropping the old field.

```powershell
$batch = @'
{"operations":[
  {"op":"field.rename","table":"Item","field":"sell_price","to":"price"},
  {"op":"field.update","table":"Item","field":"quality","set":{"max":"10"}},
  {"op":"field.add","table":"Item","name":"weight","type":"int","min":"0","default":"0"}
]}
'@
$plan = $batch | agenttable -w $work --json schema apply --stdin --dry-run | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$plan.success) { throw ($plan.diagnostics | ConvertTo-Json) }
$plan.data | ConvertTo-Json -Depth 20
```

Alternatively use `--file ./changes.json` relative to the process directory. The input has one nonempty `operations` array. The following conventions apply to batches.

- For a table field use `"table":"Item"`, for a shared member `"owner":"ItemStack"`, and for a local member both `"table":"Stage","owner":"Info"`. Add uses `name`. Update, rename and drop use `field`. Omit `no` to allocate the next legal field number.
- Use literal strings for `default`, `fill`, `min` and `max` on fields. Use numbers for lengths, array bounds, field numbers and row counts. Use booleans for uniqueness and migration flags. Lists of paths such as `uniqueBy` and `fields` use comma-separated strings.
- Use `"set":{"presence":"optional"},"unset":["default"]` to remove a default and allow absence. `"default":""` explicitly supplies the empty string. A default leaves blank cells blank. A fill writes literal data to a new member.
- For a type conversion use `"set":{"type":"long"},"convert":true`. Promotion also needs `"promote":true` to map to slot zero. Shrinking a column array requires `"drop":true`. Use `"relayout":true` in a separate layout-only batch. Do not invent values, mappings or a way around precision errors.
- A type operation uses `name` and optional `table`. For example, `{"op":"type.add","name":"Reward","kind":"struct","fields":[{"name":"count","type":"int","default":"1"}]}`. An enum value uses `{"op":"enum.add","enum":"Grade","name":"RARE","no":2}`.
- A rule uses `table` or `global` with a rules file stem. For example, `{"op":"rule.add","table":"Stage","rule":{"type":"unique","fields":"chapter,code"}}`. For updates and drops include the original `index` and put its `digest` in `expect`. A primary key change uses `{"op":"table.rekey","table":"Stage","field":"code"}`. Address affected references explicitly.

## Review, publish and restore

Review `changes`, `files`, `tables[].plan`, `tables[].impact`, `tables[].values` and `exports`. Check removed nonempty cells, newly filled values, affected defaults, array lengths, target exposure and changes to protocol types or JSON names. Value examples are bounded. A null row count indicates an XML definition without a workbook. Investigate `originalError` when the source data could not be compared.

For a preview-only request, report the result and stop. For an authorized write, reuse the same operations and plan token.

```powershell
$saved = $batch | agenttable -w $work --json schema apply --stdin --if-match $plan.data.planRevision | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$saved.success) { throw ($saved.diagnostics | ConvertTo-Json) }
$saved.data.backup
agenttable -w $work --json validate --all-errors
```

The edit token binds the operations, full discovered source set and YAML. A row or workbook `revision` cannot authorize schema edits. Avoid simultaneous Excel saves, row edits and generation while replacing multiple files. On failure inspect diagnostics, preserve the latest sources and resolve conflicts before making a fresh plan.

- To undo a completed schema edit, preview `schema restore <backup.id> --dry-run`. Its own `data.planRevision` authorizes `schema restore <backup.id> --if-match <token>`. Restore creates a new backup and rejects external edits to any file it would replace.
- During an interrupted publication, leave the backup and journal intact. After the active writer has stopped, preview `schema recover --dry-run`. It describes the remaining rollback. For authorized recovery run `schema recover --if-match <token>` using this preview's token. Preserve unfamiliar versions for manual reconciliation on `CONFLICT`. Never delete the journal to bypass recovery.
- Validate again after restore or recovery. Publish generated outputs separately only when requested.
