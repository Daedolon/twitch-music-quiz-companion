param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$Version = ''
)
$ErrorActionPreference = 'Stop'
$out = Join-Path $PSScriptRoot 'dist'
$project = (Get-ChildItem -Path $PSScriptRoot -Filter *.csproj).FullName
[string[]]$extra = if ($Version) { @("/p:Version=$Version") } else { @() }
& dotnet publish $project -c $Configuration --self-contained false -o $out @extra
if ($LASTEXITCODE) { throw 'Application publish failed.' }
Write-Host "Published to $out"
