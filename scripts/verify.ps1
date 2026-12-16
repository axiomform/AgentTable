#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$run = [IO.Directory]::CreateTempSubdirectory('agentable-verify-')
Push-Location -LiteralPath $root
try {
    dotnet build Agentable.slnx -c Release --nologo
    dotnet test Agentable.slnx -c Release --no-build --nologo

    $feed = Join-Path $run.FullName 'packages'
    $tools = Join-Path $run.FullName 'tools'
    dotnet pack src/Agentable.Cli -c Release --no-build --output $feed
    dotnet tool install agentable --source $feed --tool-path $tools --no-http-cache
    $cli = Join-Path $tools $(if ($IsWindows) { 'agentable.exe' } else { 'agentable' })
    $built = Get-FileHash -LiteralPath 'src/Agentable.Cli/bin/Release/net10.0/agentable.dll'
    $installed = Get-ChildItem -LiteralPath $tools -File -Recurse -Force -Filter 'agentable.dll' | Get-FileHash
    if ($installed.Hash -ne $built.Hash) { throw 'The installed CLI does not match the build.' }

    Copy-Item -LiteralPath 'examples/GameConfig' -Destination (Join-Path $run.FullName 'Game Config') -Recurse
    Set-Location -LiteralPath $run.CreateSubdirectory('runner').FullName
    $work = '../Game Config'
    Copy-Item -LiteralPath (Join-Path $root 'tests/ConfigConsumer/agentable.yaml') -Destination $work
    $settings = & $cli -w $work --json workspace show | ConvertFrom-Json
    if ($settings.data.package -cne 'game.config' -or
        $settings.data.targets.server.jsonOut -ne (Join-Path $run.FullName 'server/Live Data')) {
        throw 'Expected YAML paths relative to the workspace.'
    }
    Copy-Item -LiteralPath (Join-Path $root 'tests/ConfigConsumer/Schemas') -Destination "$work/Stages" -Recurse
    & $cli -w $work schema create Monster --dir Encounters --field id:int --field level:uint `
        --field skill_id:int --field reward:ItemStack --field total_exp:ulong
    & $cli -w $work schema create Skill --dir Encounters --field id:int --field name:string
    $rules = & $cli -w $work --json schema rules | ConvertFrom-Json
    $stageSchema = & $cli -w $work --json schema show Stage | ConvertFrom-Json
    if ($rules.data[0].rules[0].type -cne 'uniqueAcross' -or $stageSchema.data.rules.Count -ne 3 -or
        $stageSchema.data.fields[9].presence -cne 'optional' -or $stageSchema.data.fields[9].ref -cne 'Stage.id') {
        throw 'Expected global rules, table rules and an optional reference.'
    }
    & $cli -w $work xlsx create --all
    & $cli -w $work row add Monster --set id=101 --set level=2 --set skill_id=7 `
        --set reward.item_id=1001 --set total_exp=9007199254740993
    $edits = '{"operations":[{"op":"add","set":{"id":7,"name":"Echo"}}]}'
    Set-Content -LiteralPath 'Skill changes.json' -Value $edits -Encoding utf8
    $preview = & $cli -w $work --json row apply Skill --file 'Skill changes.json' --dry-run | ConvertFrom-Json
    if (!$preview.data.revision -or $null -ne $preview.data.backup) { throw 'Expected a read-only batch preview.' }
    $applied = $edits | & $cli -w $work --json row apply Skill --stdin --if-match $preview.data.revision | ConvertFrom-Json
    if ($applied.data.impact.added -ne 1 -or !(Test-Path -LiteralPath $applied.data.backup)) {
        throw 'Expected a single backed-up skill edit.'
    }
    & $cli -w $work row add Stage --set id=42 --set next_id=42 --set repeatable=false `
        --set 'cost={"item_id":1001}' --set 'enemy_ids=[101,102]' `
        --set 'rewards=[{"item_id":1002,"count":5,"rarity":"RARE"},{"item_id":1001}]' `
        --set 'info.bonus_ids=["18446744073709551615"]' --set 'tiers=["COMMON","RARE"]' `
        --set 'drops=[{"item_id":1002,"count":7,"rarity":"RARE"}]' --set 'tags=["first","last"]'
    $update = @('row', 'update', 'Stage', '--key', '42', '--clear', 'next_id',
        '--set', 'rewards[0].count=7', '--set', 'drops[1].item_id=1001')
    $plan = & $cli -w $work --json @update --dry-run | ConvertFrom-Json
    $saved = & $cli -w $work --json @update --if-match $plan.data.revision | ConvertFrom-Json
    if ($saved.data.before.next_id -ne 42 -or $saved.data.after.PSObject.Properties['next_id']) {
        throw 'Clearing an optional value must remove it from the row.'
    }

    $uses = & $cli -w $work --json schema refs ItemStack --field count | ConvertFrom-Json
    if ($uses.data.uses.Count -ne 6) { throw 'Expected six uses of the shared member in two workbooks.' }
    $schemaBatch = @'
{"operations":[
  {"op":"field.rename","owner":"ItemStack","field":"count","to":"quantity"},
  {"op":"field.update","owner":"ItemStack","field":"count","set":{"type":"long"},"convert":true},
  {"op":"field.add","owner":"ItemStack","name":"bonus","type":"int","fill":"9"},
  {"op":"enum.add","enum":"Rarity","name":"EPIC","no":4},
  {"op":"rule.add","table":"Skill","rule":{"type":"rowCount","min":1}}
]}
'@
    $prior = Get-ChildItem -LiteralPath $work -File -Recurse -Force | Get-FileHash
    Set-Content -LiteralPath 'Schema changes.json' -Value $schemaBatch -Encoding utf8
    $schemaPlan = & $cli -w $work --json schema apply --file 'Schema changes.json' --dry-run | ConvertFrom-Json
    $checked = Get-ChildItem -LiteralPath $work -File -Recurse -Force | Get-FileHash
    if (Compare-Object $prior $checked -Property Path,Hash) { throw 'Schema preview wrote files.' }
    if (!$schemaPlan.data.planRevision -or $null -ne $schemaPlan.data.backup -or
        ($schemaPlan.data.tables | Where-Object table -eq Stage).impact.filledCells -ne 5) {
        throw 'Expected a verified schema plan without additional array elements.'
    }
    $schemaSaved = $schemaBatch | & $cli -w $work --json schema apply --stdin --if-match $schemaPlan.data.planRevision | ConvertFrom-Json
    $backupId = $schemaSaved.data.backup.id
    if (!$backupId -or !(Test-Path -LiteralPath (Join-Path $schemaSaved.data.backup.directory 'manifest.json'))) {
        throw 'Expected a backed-up schema batch.'
    }

    $before = Get-ChildItem -LiteralPath $work -File -Recurse -Force | Get-FileHash
    $count = & $cli -w $work --json row count Monster | ConvertFrom-Json
    $page = & $cli -w $work --json row list Monster --select 'id,total_exp' --limit 1 --if-match $count.data.revision | ConvertFrom-Json
    if ($count.data.count -ne 1 -or $page.data.hasMore -or $page.data.rows[0].total_exp -isnot [string] -or
        $page.data.rows[0].total_exp -cne '9007199254740993') {
        throw 'Expected one row with an exact 64-bit total.'
    }
    $validation = & $cli -w $work --json validate --all-errors --max-errors 100 | ConvertFrom-Json
    if (!$validation.success -or $validation.data.Count -ne 5) { throw 'Expected five validated tables.' }
    $stage = & $cli -w $work --json validate --table Stage | ConvertFrom-Json
    if ($stage.data.Count -ne 1 -or $stage.data[0].table -cne 'Stage') { throw 'Expected only Stage.' }
    & $cli -w $work generate --target client --proto-out preview/protocol --json-out preview/data
    if (!(Test-Path -LiteralPath 'preview/protocol/Item.proto') -or !(Test-Path -LiteralPath 'preview/data/Item.json')) {
        throw 'Expected CLI paths relative to the runner.'
    }
    $outputs = & $cli -w $work --json generate --all-targets | ConvertFrom-Json
    if ($outputs.data.Count -ne 10) { throw 'Expected five tables for each target.' }
    $after = Get-ChildItem -LiteralPath $work -File -Recurse -Force | Get-FileHash
    if (Compare-Object $before $after -Property Path,Hash) { throw 'Validation or generation changed the workspace.' }
    if (Test-Path -LiteralPath "$work/AGENTS.md") { throw 'Unexpected workspace instructions.' }
    # Compile each protocol set independently because both targets share the same package.
    $consumer = Join-Path $root 'tests/ConfigConsumer/ConfigConsumer.csproj'
    foreach ($target in 'client', 'server') {
        $protocolDir = $settings.data.targets.$target.protoOut
        $dataDir = $settings.data.targets.$target.jsonOut
        $items = Get-Content -LiteralPath (Join-Path $dataDir 'Item.json') -Raw | ConvertFrom-Json
        if ($items.rows[0].sellPrice -isnot [string] -or $items.rows[0].sellPrice -cne '10') {
            throw 'Expected a decimal string for the 64-bit price.'
        }
        $build = Join-Path $run.FullName "build/$target"
        dotnet run --project $consumer -c Release --artifacts-path $build "-p:ProtocolDir=$protocolDir" -- $dataDir $target
    }
    $undo = & $cli -w $work --json schema restore $backupId --dry-run | ConvertFrom-Json
    $restored = & $cli -w $work --json schema restore $backupId --if-match $undo.data.planRevision | ConvertFrom-Json
    if (!$restored.data.backup.id) { throw 'Expected restore to back up the replaced files.' }
    foreach ($original in $prior) {
        if ((Get-FileHash -LiteralPath $original.Path).Hash -ne $original.Hash) { throw 'Restore changed source bytes.' }
    }
    & $cli -w $work --json validate | ConvertFrom-Json | Out-Null
}
finally {
    Pop-Location
    $path = (Resolve-Path -LiteralPath $run.FullName).Path
    if ((Split-Path -Parent $path) -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        (Split-Path -Leaf $path) -ne $run.Name -or $run.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected verification directory $path"
    }
    Remove-Item -LiteralPath $path -Recurse -Force
}
