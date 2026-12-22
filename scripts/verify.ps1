#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Assert-ExampleExport([object[]]$Outputs, [int]$RowCount) {
    foreach ($target in 'client', 'server') {
        $files = $Outputs | Where-Object target -ceq $target
        $tables = $files | Where-Object table -cne 'Localization'
        if ($tables.Count -ne 5 -or ($tables | Measure-Object rows -Sum).Sum -ne $RowCount) {
            throw "Expected five business tables with $RowCount rows for $target."
        }
        $bundles = $files | Where-Object table -ceq 'Localization'
        $locales = if ($target -ceq 'client') { 'en,zh-Hans' } else { 'en' }
        if (($bundles.locale -join ',') -cne $locales -or @($bundles.proto | Sort-Object -Unique).Count -ne 1) {
            throw "Expected $locales bundles sharing one protocol for $target."
        }
    }
}

$root = Split-Path -Parent $PSScriptRoot
$run = [IO.Directory]::CreateTempSubdirectory('agenttable-verify-')
Push-Location -LiteralPath $root
try {
    dotnet build AgentTable.slnx -c Release --nologo
    dotnet test AgentTable.slnx -c Release --no-build --nologo

    $feed = Join-Path $run.FullName 'packages'
    $tools = Join-Path $run.FullName 'tools'
    $publish = Join-Path $run.FullName 'publish'
    dotnet pack src/AgentTable.Cli -c Release --no-build --output $feed "-p:PublishDir=$publish"
    dotnet tool install agenttable --source $feed --tool-path $tools --no-http-cache
    $cli = Join-Path $tools $(if ($IsWindows) { 'agenttable.exe' } else { 'agenttable' })
    $built = Get-FileHash -LiteralPath 'src/AgentTable.Cli/bin/Release/net10.0/agenttable.dll'
    $installed = Get-ChildItem -LiteralPath $tools -File -Recurse -Force -Filter 'agenttable.dll' | Get-FileHash
    if ($installed.Hash -ne $built.Hash) { throw 'The installed CLI does not match the build.' }

    Copy-Item -LiteralPath 'examples/GameConfig' -Destination (Join-Path $run.FullName 'Game Config') -Recurse
    Set-Location -LiteralPath $run.CreateSubdirectory('runner').FullName
    $work = '../Game Config'
    $settings = & $cli -w $work --json workspace show | ConvertFrom-Json
    if ($settings.data.package -cne 'game.config' -or $settings.data.options.csharp_namespace -cne 'GameSDK.Config') {
        throw 'Expected the configured Protobuf package and C# namespace.'
    }
    if ($settings.data.targets.server.jsonOut -ne (Join-Path $run.FullName 'artifacts/server/Live Data')) {
        throw 'Expected YAML paths relative to the workspace.'
    }
    $example = & $cli -w $work --json generate --all-targets | ConvertFrom-Json
    Assert-ExampleExport $example.data 14
    $coverage = & $cli -w $work --json text validate --enabled | ConvertFrom-Json
    if ($coverage.data.locales.Count -ne 1 -or $coverage.data.locales[0].locale -cne 'zh-Hans' -or
        $coverage.data.locales[0].rows -ne 9) {
        throw 'Expected nine confirmed Simplified Chinese translations.'
    }
    $stage = & $cli -w $work --json row get Stage --key 42 --resolve --locale zh-Hans `
        --select 'next_id,enemy_ids[0],rewards[0].item_id,drops[0].item_id' | ConvertFrom-Json
    $resolved = $stage.data.resolved
    if ($stage.data.values.'rewards[0].item_id' -ne 1002 -or $resolved.'enemy_ids[0]'.display -cne 'Echo Bat' -or
        $resolved.next_id.source -cne 'Cinder Den' -or $resolved.'rewards[0].item_id'.textKey -cne 'item.medium_potion.name' -or
        $resolved.'drops[0].item_id'.translations.'zh-Hans'.text -cne '中型生命药水') {
        throw 'Expected stored IDs, literal names and localized displays across both array layouts.'
    }
    $translation = @('text', 'apply', '--locale', 'zh-Hans', '--file', (Join-Path $root 'examples/translation-changes.json'))
    $preview = & $cli -w $work --json @translation --dry-run | ConvertFrom-Json
    if (!$preview.data.revision -or $preview.data.backup -or $preview.data.impact.updated -ne 1) {
        throw 'Expected a read-only translation preview.'
    }
    $saved = & $cli -w $work --json @translation --if-match $preview.data.revision | ConvertFrom-Json
    if ($saved.data.changes[0].after.status -cne 'Current' -or !(Test-Path -LiteralPath $saved.data.backup)) {
        throw 'Expected a confirmed translation with a backup.'
    }
    $rules = & $cli -w $work --json schema rules | ConvertFrom-Json
    $stageSchema = & $cli -w $work --json schema show Stage | ConvertFrom-Json
    $next = $stageSchema.data.fields | Where-Object name -eq next_id
    if ($rules.data[0].rules[0].type -cne 'uniqueAcross' -or $stageSchema.data.rules.Count -ne 3 -or
        $next.presence -cne 'optional' -or $next.ref -cne 'Stage.id') {
        throw 'Expected global rules, table rules and an optional reference.'
    }
    $edits = '{"operations":[{"op":"add","set":{"id":9,"name":"Frost"}}]}'
    Set-Content -LiteralPath 'Skill changes.json' -Value $edits -Encoding utf8
    $preview = & $cli -w $work --json row apply Skill --file 'Skill changes.json' --dry-run | ConvertFrom-Json
    if (!$preview.data.revision -or $null -ne $preview.data.backup) { throw 'Expected a read-only batch preview.' }
    $applied = $edits | & $cli -w $work --json row apply Skill --stdin --if-match $preview.data.revision | ConvertFrom-Json
    if ($applied.data.impact.added -ne 1 -or !(Test-Path -LiteralPath $applied.data.backup)) {
        throw 'Expected a single backed-up skill edit.'
    }
    & $cli -w $work row add Monster --set id=104 --set name=Frostbat --set level=2 --set skill_id=9 `
        --set reward.item_id=1001 --set total_exp=9007199254740993
    $update = @('row', 'update', 'Stage', '--key', '42', '--clear', 'next_id',
        '--set', 'info.bonus_ids[0]=18446744073709551615', '--set', 'rewards[0].count=7',
        '--set', 'drops[0].count=7', '--set', 'drops[1].item_id=1001')
    $plan = & $cli -w $work --json @update --dry-run | ConvertFrom-Json
    $saved = & $cli -w $work --json @update --if-match $plan.data.revision | ConvertFrom-Json
    if ($saved.data.before.next_id -ne 43 -or $saved.data.after.PSObject.Properties['next_id']) {
        throw 'Clearing an optional value must remove it from the row.'
    }

    $uses = & $cli -w $work --json schema refs ItemStack --field count | ConvertFrom-Json
    if ($uses.data.uses.Count -ne 6) { throw 'Expected six uses of the shared member in two workbooks.' }
    $prior = Get-ChildItem -LiteralPath $work -File -Recurse -Force | Get-FileHash
    Copy-Item -LiteralPath (Join-Path $root 'examples/schema-changes.json') -Destination 'Schema changes.json'
    $schemaPlan = & $cli -w $work --json schema apply --file 'Schema changes.json' --dry-run | ConvertFrom-Json
    $checked = Get-ChildItem -LiteralPath $work -File -Recurse -Force | Get-FileHash
    if (Compare-Object $prior $checked -Property Path,Hash) { throw 'Schema preview wrote files.' }
    if (!$schemaPlan.data.planRevision -or $null -ne $schemaPlan.data.backup -or
        ($schemaPlan.data.tables | Where-Object table -eq Stage).impact.filledCells -ne 11) {
        throw 'Expected a verified schema plan without additional array elements.'
    }
    $schemaBatch = Get-Content -LiteralPath 'Schema changes.json' -Raw
    $schemaSaved = $schemaBatch | & $cli -w $work --json schema apply --stdin --if-match $schemaPlan.data.planRevision | ConvertFrom-Json
    $backupId = $schemaSaved.data.backup.id
    if (!$backupId -or !(Test-Path -LiteralPath (Join-Path $schemaSaved.data.backup.directory 'manifest.json'))) {
        throw 'Expected a backed-up schema batch.'
    }

    $before = Get-ChildItem -LiteralPath $work -File -Recurse -Force | Get-FileHash
    $count = & $cli -w $work --json row count Monster --where skill_id=9 | ConvertFrom-Json
    $page = & $cli -w $work --json row list Monster --where skill_id=9 --select 'id,total_exp' --limit 1 `
        --if-match $count.data.revision | ConvertFrom-Json
    if ($count.data.count -ne 1 -or $page.data.hasMore -or $page.data.rows[0].total_exp -isnot [string] -or
        $page.data.rows[0].total_exp -cne '9007199254740993') {
        throw 'Expected one row with an exact 64-bit total.'
    }
    $validation = & $cli -w $work --json validate --all-errors --max-errors 100 | ConvertFrom-Json
    if (!$validation.success -or $validation.data.Count -ne 7) { throw 'Expected five tables and two catalogs.' }
    $stage = & $cli -w $work --json validate --table Stage | ConvertFrom-Json
    if ($stage.data.Count -ne 1 -or $stage.data[0].table -cne 'Stage') { throw 'Expected only Stage.' }
    & $cli -w $work generate --target client --proto-out preview/protocol --json-out preview/data
    if (!(Test-Path -LiteralPath 'preview/protocol/Item.proto') -or !(Test-Path -LiteralPath 'preview/data/Item.json')) {
        throw 'Expected CLI paths relative to the runner.'
    }
    $outputs = & $cli -w $work --json generate --all-targets | ConvertFrom-Json
    Assert-ExampleExport $outputs.data 16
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
    & $cli -w $work schema create Chest --dir Loot --field id:int --field 'rewards:ItemStack[]:sheet'
    $created = & $cli -w $work --json xlsx create --all | ConvertFrom-Json
    if ($created.data.Count -ne 1 -or (Split-Path -Leaf $created.data[0]) -cne 'Chest.xlsx') {
        throw 'Expected only the new Chest workbook to be created.'
    }
    & $cli -w $work --json validate | ConvertFrom-Json | Out-Null
    & (Join-Path $PSScriptRoot 'verify-localization.ps1') -Cli $cli -Run $run.FullName -Consumer $consumer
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
