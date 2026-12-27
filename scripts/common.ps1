# Shared helpers for build, test and package. Only invoke the compiled program in offline modes.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Path $PSScriptRoot -Parent
$project = Join-Path $repo 'src/UsageDesk.csproj'
$artifacts = Join-Path $repo 'artifacts'
$appName = 'CodexUsageMonitor'
$rid = 'win-x64'

if (-not $IsWindows -or -not [Environment]::Is64BitOperatingSystem) {
    throw 'Run these scripts on Windows x64 with PowerShell 7.'
}

function Invoke-MonitorDotNet {
    param([Parameter(Mandatory)][string[]] $Arguments)
    Push-Location -LiteralPath $repo
    try {
        & dotnet @Arguments
        if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) exited with code $LASTEXITCODE" }
    } finally {
        Pop-Location
    }
}

function Restore-Monitor {
    param([string[]] $Properties = @())
    if (-not (Test-Path -LiteralPath (Join-Path $repo 'src/packages.lock.json') -PathType Leaf)) {
        throw 'Missing src/packages.lock.json. A locked restore requires the committed lock file.'
    }
    Invoke-MonitorDotNet (@('restore', $project, '--locked-mode', '--runtime', $rid, '-p:Configuration=Release') + $Properties)
}

function New-MonitorRun {
    param([Parameter(Mandatory)][string] $Category)
    $run = Join-Path $artifacts $Category ([Guid]::NewGuid().ToString('N'))
    return [IO.Directory]::CreateDirectory($run).FullName
}

function Invoke-MonitorTest {
    param(
        [Parameter(Mandatory)][string] $Exe,
        [Parameter(Mandatory)][string] $OutputDirectory,
        [switch] $IncludePreview
    )
    if (-not [IO.File]::Exists($Exe)) { throw "Executable not found: $Exe. Run scripts/build.ps1 first." }
    $null = [IO.Directory]::CreateDirectory($OutputDirectory)
    $modes = @('verify')
    if ($IncludePreview) { $modes += 'preview' }
    foreach ($mode in $modes) {
        $target = Join-Path $OutputDirectory $(if ($mode -eq 'verify') { 'verify.json' } else { 'preview' })
        $proc = Start-Process -FilePath $Exe -WorkingDirectory $OutputDirectory -WindowStyle Hidden -PassThru -Wait -ArgumentList @("--$mode", ('"' + $target + '"'))
        if ($proc.ExitCode -ne 0 -or [IO.File]::Exists("$target.error.txt")) {
            throw "Offline --$mode failed (exit $($proc.ExitCode)). Inspect $OutputDirectory."
        }
        if ($mode -eq 'verify') {
            $result = Get-Content -LiteralPath $target -Raw -Encoding utf8 | ConvertFrom-Json
            if ($result.tests -cne 'passed' -or $result.mode -cne 'offline') { throw "Unexpected test result: $target" }
        } else {
            if ([IO.File]::ReadAllText("$target.ok.txt").Trim() -cne 'PASS') {
                throw "Preview did not return PASS: $target"
            }
        }
        Write-Host "PASS --$mode   $target"
    }
}
