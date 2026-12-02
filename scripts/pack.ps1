<#
.SYNOPSIS
    Tests, packs and copies the EntityUpdateRequests packages to a local NuGet folder.
.PARAMETER Feed
    Folder used as a NuGet source. Defaults to $env:ENTITY_UPDATE_REQUESTS_FEED, then D:\NuGet\local.
.PARAMETER SkipTests
    Pack without running the tests first.
.PARAMETER Force
    Overwrite packages of the same version already in the feed. Projects that already restored that version
    keep their cached copy, so prefer bumping <Version> in Directory.Build.props instead.
#>
param(
    [string]$Feed = $(if ($env:ENTITY_UPDATE_REQUESTS_FEED) { $env:ENTITY_UPDATE_REQUESTS_FEED } else { 'D:\NuGet\local' }),
    [switch]$SkipTests,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'EntityUpdateRequests.sln'
$artifacts = Join-Path $root 'artifacts'

[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
Write-Host "Packing EntityUpdateRequests $version"

$existing = Get-ChildItem -Path $Feed -Filter "EntityUpdateRequests*.$version.nupkg" -ErrorAction SilentlyContinue
if ($existing -and -not $Force) {
    throw "Version $version is already in $Feed. Bump <Version> in Directory.Build.props (or pass -Force)."
}

if (-not $SkipTests) {
    dotnet test $solution -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; nothing was packed.' }
}

if (Test-Path $artifacts) { Remove-Item $artifacts -Recurse -Force }
dotnet pack $solution -c Release -o $artifacts
if ($LASTEXITCODE -ne 0) { throw 'dotnet pack failed.' }

New-Item -ItemType Directory -Force -Path $Feed | Out-Null
Copy-Item (Join-Path $artifacts '*.nupkg') $Feed -Force
Copy-Item (Join-Path $artifacts '*.snupkg') $Feed -Force

Write-Host "Copied to ${Feed}:"
Get-ChildItem $Feed -Filter "EntityUpdateRequests*.$version.*" | ForEach-Object { Write-Host "  $($_.Name)" }
