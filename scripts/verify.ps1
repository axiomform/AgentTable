#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    dotnet build Agentable.slnx -c Release --nologo
    dotnet test Agentable.slnx -c Release --no-build --nologo
    $cli = Join-Path $root 'src/Agentable.Cli/bin/Release/net10.0/agentable.dll'
    $work = Join-Path $root 'examples/GameConfig'
    $out = Join-Path $root 'artifacts/validation'
    $proto = Join-Path $out 'proto'
    $json = Join-Path $out 'json'
    $sources = Get-ChildItem -LiteralPath $work -Recurse -File
    $before = $sources | Get-FileHash
    dotnet $cli -w $work validate
    dotnet $cli -w $work generate --proto-out $proto --json-out $json

    protoc "--proto_path=$proto" "--descriptor_set_out=$out/tables.pb" Item.proto Level.proto
    $items = Get-Content -LiteralPath "$json/Item.json" -Raw | ConvertFrom-Json
    $levels = Get-Content -LiteralPath "$json/Level.json" -Raw | ConvertFrom-Json
    if ($items.rows.Count -ne 3 -or $items.rows[0].sellPrice -isnot [string] -or
        $items.rows[0].sellPrice -cne '10' -or $items.rows[2].maxStack -ne 1 -or
        $levels.rows.Count -ne 3 -or $levels.rows[1].bonusRate -ne 1.25) {
        throw 'Unexpected example data or scalar encoding.'
    }
    $after = Get-ChildItem -LiteralPath $work -Recurse -File | Get-FileHash
    if (Compare-Object $before $after -Property Path,Hash) { throw 'Source files changed during generation.' }
    Write-Output 'Verified both generated schemas, six rows and unchanged source files.'
}
finally {
    Pop-Location
}
