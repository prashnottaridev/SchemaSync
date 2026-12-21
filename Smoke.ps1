# Run from the solution root after dotnet publish SchemaSync -c Release.
$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot 'bin/Release/net8.0/publish/SchemaSync.dll'
$folder = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
New-Item -ItemType Directory -Path $folder | Out-Null
$file = Join-Path $folder 'release.json'
function Test-SchemaCommand([int]$Expected, [string[]]$Arguments) {
    & dotnet $tool @Arguments
    if ($LASTEXITCODE -ne $Expected) { throw "Expected $Expected, got $LASTEXITCODE" }
}
Test-SchemaCommand 0 @('--help')
Test-SchemaCommand 0 @('manifest','--project','NotificationAPI','--out',$file)
$manifest = Get-Content -Raw $file | ConvertFrom-Json
if ($manifest.Stores.Count -ne 2 -or
    $manifest.Stores[0].Tables.command_templates -notcontains 'buttons_json' -or
    $manifest.Stores[0].Tables.tbl_sms_configuration -notcontains 'user_type' -or
    $manifest.Stores[1].Tables.tbl_audit_logs -notcontains 'user_id') {
    throw 'Expected separate notification and audit mappings'
}
Test-SchemaCommand 2 @('manifest','--project','NotificationAPI','--out',$file)
Test-SchemaCommand 2 @('validate','--manifest',$file,'--target','Dev')
Test-SchemaCommand 2 @('compare','--source','Dev','--target','Dev')
Test-SchemaCommand 2 @('compare','--source','Dev','--target','Unconfigured')
Test-SchemaCommand 2 @('validate','--manifest',$file,'--generate-sql','unexpected.sql')
Write-Output 'SchemaSync smoke checks passed.'
