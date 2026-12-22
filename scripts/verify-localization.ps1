#requires -Version 7.3
param([string]$Cli, [string]$Run, [string]$Consumer)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$workspace = Join-Path $Run 'Localized configuration'
New-Item -ItemType Directory -Path $workspace | Out-Null
function Invoke-PilotCommand([string[]]$Arguments) {
    $result = & $Cli -w $workspace --json @Arguments | ConvertFrom-Json
    if (!$result.success) { throw ($result.diagnostics | ConvertTo-Json) }
    return $result.data
}

function Write-PilotBatch([string[]]$Command, [object[]]$Operations) {
    $path = Join-Path $Run 'reviewed operations.json'
    @{operations = $Operations} | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $path -Encoding utf8
    $preview = Invoke-PilotCommand ($Command + @('--file', $path, '--dry-run'))
    if (!$preview.revision -or $preview.backup) { throw 'Expected a conditional, read-only preview.' }
    $saved = Invoke-PilotCommand ($Command + @('--file', $path, '--if-match', $preview.revision))
    if (!(Test-Path -LiteralPath $saved.backup)) { throw 'Missing pilot backup.' }
}

@'
package: game.config
options: {csharp_namespace: GameSDK.Config}
localization:
  locales:
    zh-Hans: {enabled: true}
targets:
  client: {protoOut: ../pilot/client/protocol, jsonOut: ../pilot/client/data, localization: all}
  server: {protoOut: ../pilot/server/protocol, jsonOut: ../pilot/server/data, localization: source}
'@ | Set-Content -LiteralPath (Join-Path $workspace 'agenttable.yaml')
@'
<table name="Language" index="key" kind="localizationSource" locale="en" display="source">
  <field no="1" name="key" type="string"/>
  <field no="2" name="source" type="string"/>
  <field no="3" name="context" type="string" presence="optional"/>
  <field no="4" name="standalone" type="bool" presence="optional" target="client"/>
</table>
'@ | Set-Content -LiteralPath (Join-Path $workspace 'Language.table.xml')
@'
<table name="Chinese" index="key" kind="localizationTranslation" locale="zh-Hans">
  <field no="1" name="key" type="string" ref="Language.key"/>
  <field no="2" name="text" type="string"/>
  <field no="3" name="source_revision" type="string" presence="optional"/>
  <field no="4" name="confirmation" type="string" presence="optional"/>
</table>
'@ | Set-Content -LiteralPath (Join-Path $workspace 'Chinese.table.xml')
@'
<table name="Item" index="id" display="name_key">
  <field no="1" name="id" type="uint"/>
  <field no="4" name="name_key" type="string" ref="Language.key" target="client"/>
  <field no="5" name="description_key" type="string" ref="Language.key" presence="optional" target="client"/>
</table>
'@ | Set-Content -LiteralPath (Join-Path $workspace 'Item.table.xml')
@'
<table name="Npc" index="id" display="name_key">
  <field no="1" name="id" type="int"/>
  <field no="2" name="name_key" type="string" ref="Language.key"/>
  <field no="3" name="debug_key" type="string" ref="Language.key" target="server"/>
</table>
'@ | Set-Content -LiteralPath (Join-Path $workspace 'Npc.table.xml')
@'
<table name="Quest" index="id">
  <struct name="Reward">
    <field no="1" name="item_id" type="uint" ref="Item.id"/>
    <field no="2" name="count" type="int"/>
  </struct>
  <field no="1" name="id" type="int"/>
  <field no="2" name="npc_id" type="int" ref="Npc.id"/>
  <field no="3" name="title_key" type="string" ref="Language.key" target="client" sourceMaxLength="32"/>
  <field no="4" name="rewards" type="Reward[]" layout="sheet"/>
  <field no="5" name="dialogue" type="string[]" layout="sheet" ref="Language.key" target="client"/>
</table>
'@ | Set-Content -LiteralPath (Join-Path $workspace 'Quest.table.xml')

Invoke-PilotCommand @('xlsx','create','--all') | Out-Null
$texts = [ordered]@{
    'npc.guard' = @('Guard', '守卫')
    'debug.guard' = @('Checkpoint', '检查点')
    'item.fang' = @('Wolf Fang', '狼牙')
    'quest.hunt' = @('Wolf Hunt', '猎狼行动')
    'line.first' = @('Hello.', '你好。')
    'line.last' = @('Goodbye.', '再见。')
    'ui.pickup' = @('Picked up {item} ×{count}', '获得{item} ×{count}')
    'draft.unused' = @('Draft', '草稿')
}
$entries = foreach ($key in $texts.Keys) {
    @{op='add'; set=@{key=$key; source=$texts[$key][0]; context='internal'; standalone=($key -ceq 'ui.pickup')}}
}
Write-PilotBatch @('row','apply','Language') $entries
Write-PilotBatch @('row','apply','Item') @(@{op='add'; set=@{id=20001; name_key='item.fang'}})
Write-PilotBatch @('row','apply','Npc') @(@{op='add'; set=@{id=7; name_key='npc.guard'; debug_key='debug.guard'}})
Write-PilotBatch @('row','apply','Quest') @(@{op='add'; set=@{
    id=42; npc_id=7; title_key='quest.hunt'; rewards=@(@{item_id=20001; count=5}); dialogue=@('line.first','line.last')
}})
$list = Invoke-PilotCommand @('text','list','--locale','zh-Hans','--status','Missing')
$edits = foreach ($entry in $list.rows) {
    @{op='add'; key=$entry.key; text=$texts[$entry.key][1]; sourceRevision=$entry.sourceRevision}
}
[Array]::Reverse($edits)
Write-PilotBatch @('text','apply','--locale','zh-Hans') $edits
$before = Get-ChildItem -LiteralPath $workspace -File -Recurse -Force | Get-FileHash
$quest = Invoke-PilotCommand @('row','get','Quest','--key','42','--resolve','--locale','zh-Hans')
if ($quest.resolved.'rewards[0].item_id'.translations.'zh-Hans'.text -cne '狼牙') { throw 'Expected a localized item display.' }
Invoke-PilotCommand @('xlsx','preview','Quest','--locale','zh-Hans','--out','review') | Out-Null
Invoke-PilotCommand @('text','validate','--enabled') | Out-Null
$settings = Invoke-PilotCommand @('workspace','show')
$outputs = Invoke-PilotCommand @('generate','--all-targets')
foreach ($target in 'client', 'server') {
    $files = @($outputs | Where-Object target -ceq $target)
    $languages = @($files | Where-Object table -ceq 'Localization')
    $expected = if ($target -ceq 'client') { 2 } else { 1 }
    if ($languages.Count -ne $expected -or $files.Count -ne 3 + $expected -or
        @($files.proto | Sort-Object -Unique).Count -ne 4) { throw "Unexpected outputs for $target." }
    $protocolDir = $settings.targets.$target.protoOut
    $dataDir = $settings.targets.$target.jsonOut
    if (@(Get-ChildItem -LiteralPath $protocolDir -Filter '*.proto').Count -ne 4) { throw 'Unexpected protocol.' }
    foreach ($file in $files) {
        if (!(Test-Path -LiteralPath $file.json) -or !(Test-Path -LiteralPath $file.proto)) { throw 'Missing pilot output.' }
    }
    $build = Join-Path $Run "build/pilot-$target"
    dotnet run --project $Consumer -c Release --artifacts-path $build "-p:ProtocolDir=$protocolDir" "-p:PilotTarget=$target" -- $dataDir $target
}
$after = Get-ChildItem -LiteralPath $workspace -File -Recurse -Force | Get-FileHash
if (Compare-Object $before $after -Property Path,Hash) { throw 'Pilot inspection or generation changed source bytes.' }
