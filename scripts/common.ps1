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
    # Global properties apply before SDK imports, including restore and nested WPF builds.
    # Ignore automatic MSBuild response files from the checkout's ancestors as well.
    $isolation = @('-noAutoResponse', '-p:ImportDirectoryBuildProps=false',
        '-p:ImportDirectoryBuildTargets=false', '-p:ImportDirectoryPackagesProps=false')
    Push-Location -LiteralPath $repo
    try {
        & dotnet @Arguments @isolation
        if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) exited with code $LASTEXITCODE" }
    } finally {
        Pop-Location
    }
}

function Restore-Monitor {
    param([string[]] $Properties = @(), [switch] $Offline)
    if (-not (Test-Path -LiteralPath (Join-Path $repo 'src/packages.lock.json') -PathType Leaf)) {
        throw 'Missing src/packages.lock.json. A locked restore requires the committed lock file.'
    }
    if ($Offline) {
        # Use only already cached locked packages. No fallback to a configured feed.
        Write-Warning 'Offline restore: advisory data is not checked. CI must run the online audit.'
        $Properties += @('--source', (New-MonitorRun 'empty-feed'), '-p:NuGetAudit=false')
    } else {
        $Properties += '-p:NuGetAudit=true'
    }
    Invoke-MonitorDotNet (@('restore', $project, '--locked-mode', '--runtime', $rid, '-p:Configuration=Release') + $Properties)
}

function Get-MonitorVersion {
    $xml = [xml][IO.File]::ReadAllText($project)
    $version = $xml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    if ($version -notmatch '^\d+\.\d+\.\d+(-[A-Za-z0-9.-]+)?$') { throw 'Invalid release version.' }
    return $version
}

function Get-MonitorCompileArguments {
    param([string] $Result)
    @('-getItem:Compile',
        '-getProperty:NETCoreSdkVersion,Version,Company,ImportDirectoryBuildProps,ImportDirectoryBuildTargets,ImportDirectoryPackagesProps',
        "-getResultOutputFile:$Result")
}

function Assert-MonitorCompany {
    param([string] $Company)
    $xml = [xml][IO.File]::ReadAllText($project)
    if ($Company -cne $xml.SelectSingleNode('/Project/PropertyGroup/Authors').InnerText) {
        throw 'Unexpected company metadata. Check for external build inputs.'
    }
}

function Assert-MonitorCompile {
    param([Parameter(Mandatory)][string[]] $Files, [string] $Result)
    # Evaluate before compilation and inspect the final item list after each publish.
    if (!$Result) {
        $Result = Join-Path (New-MonitorRun 'inputs') 'compile.json'
        Invoke-MonitorDotNet (@('msbuild', $project, '-nologo', '-p:Configuration=Release') +
            (Get-MonitorCompileArguments $Result)) | Out-Host
    }
    $data = [IO.File]::ReadAllText($Result) | ConvertFrom-Json
    $sdk = ([IO.File]::ReadAllText((Join-Path $repo 'global.json')) | ConvertFrom-Json).sdk
    if ($sdk.rollForward -cne 'disable' -or $sdk.allowPrerelease -ne $false -or
        $data.Properties.NETCoreSdkVersion -cne $sdk.version -or $data.Properties.Version -cne (Get-MonitorVersion)) {
        throw 'MSBuild did not use the pinned SDK and project version.'
    }
    foreach ($property in 'ImportDirectoryBuildProps','ImportDirectoryBuildTargets','ImportDirectoryPackagesProps') {
        if ($data.Properties.$property -ne 'false') { throw "Unexpected MSBuild import setting: $property" }
    }
    Assert-MonitorCompany $data.Properties.Company
    $expected = @($Files | Where-Object { $_ -match '^(src|tests)/.+\.cs$' })
    $actual = @(foreach ($item in $data.Items.Compile) {
        $path = [IO.Path]::GetRelativePath($repo, $item.FullPath).Replace('\','/')
        # Only ignore known SDK/WPF outputs under obj, never e.g. tests/*.g.cs.
        if ($path -match '^src/obj/Release/[^/]+/win-x64/[^/]+\.(g|AssemblyAttributes|AssemblyInfo|GlobalUsings\.g)\.cs$' -and
            $item.DefiningProjectName -in @('Microsoft.WinFX','Microsoft.Common.CurrentVersion',
                'Microsoft.NET.GenerateAssemblyInfo','Microsoft.NET.GenerateGlobalUsings')) { continue }
        $path
    })
    $delta = @(Compare-Object -ReferenceObject $expected -DifferenceObject $actual -CaseSensitive)
    if ($delta.Count) {
        $details = $delta | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }
        throw "Compile inventory mismatch (<= missing, => extra): $($details -join ', ')"
    }
    Write-Host "PASS: SDK $($sdk.version), version $($data.Properties.Version), $($actual.Count) Compile inputs."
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
    Assert-MonitorCompany ([Diagnostics.FileVersionInfo]::GetVersionInfo($Exe).CompanyName)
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
