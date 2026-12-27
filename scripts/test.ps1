#Requires -Version 7.0
[CmdletBinding()]
param(
    [switch] $NoBuild,
    [switch] $Offline,
    [switch] $IncludePreview
)

. "$PSScriptRoot/common.ps1"
if (-not $NoBuild) { & "$PSScriptRoot/build.ps1" -Offline:$Offline }
$exe = Join-Path $artifacts 'build' "$appName.exe"
Invoke-MonitorTest -Exe $exe -OutputDirectory (New-MonitorRun 'test') -IncludePreview:$IncludePreview

# A rendering exception must never look like a successful preview in CI.
if ($IncludePreview) {
    $negative = New-MonitorRun 'negative'
    $prefix = Join-Path $negative 'blocked'
    $null = [IO.Directory]::CreateDirectory("$prefix-welcome.png")
    $proc = Start-Process -FilePath $exe -WorkingDirectory $negative -WindowStyle Hidden -PassThru -Wait -ArgumentList @('--preview', ('"'+$prefix+'"'))
    if ($proc.ExitCode -ne 1 -or ![IO.File]::Exists("$prefix.error.txt") -or [IO.File]::Exists("$prefix.ok.txt")) {
        throw 'An intentional preview failure did not produce the expected nonzero exit and error marker.'
    }
    Write-Host 'PASS: preview failure propagates to the process exit code.'
}
