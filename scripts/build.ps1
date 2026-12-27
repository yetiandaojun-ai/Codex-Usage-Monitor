#Requires -Version 7.0
[CmdletBinding()]
param()

. "$PSScriptRoot/common.ps1"
$build = Join-Path $artifacts 'build'
Restore-Monitor
Invoke-MonitorDotNet @('build', $project, '--configuration', 'Release', '--runtime', $rid, '--no-restore', '--output', $build)
if (-not [IO.File]::Exists((Join-Path $build "$appName.exe"))) { throw 'The expected executable was not built.' }
Write-Host "Built $build"
