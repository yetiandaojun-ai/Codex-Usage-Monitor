#Requires -Version 7.0
# Publish two single-file builds locally. This script never creates a GitHub release.
[CmdletBinding()]
param()

. "$PSScriptRoot/common.ps1"

function Copy-RuntimeNotices {
    param([Parameter(Mandatory)][string] $Destination)

    # Use the exact runtime packs requested by this SDK instead of the newest cached versions.
    $assets = Get-Content -LiteralPath (Join-Path $repo 'src/obj/project.assets.json') -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
    $downloads = foreach ($framework in $assets.project.frameworks.Values) {
        if ($framework.Contains('downloadDependencies')) { $framework.downloadDependencies }
    }
    foreach ($name in @("Microsoft.NETCore.App.Runtime.$rid", "Microsoft.WindowsDesktop.App.Runtime.$rid")) {
        $pack = @($downloads | Where-Object { $_.name -eq $name })
        if ($pack.Count -ne 1 -or $pack[0].version -notmatch '^\[?(\d+\.\d+\.\d+)(?:,|\]|$)') {
            throw "Unable to identify the installed version of $name from project.assets.json"
        }
        $packVersion = $Matches[1]
        $folder = $null
        foreach ($cache in $assets.packageFolders.Keys) {
            $path = Join-Path $cache ($name.ToLowerInvariant()) $packVersion
            if ([IO.Directory]::Exists($path)) { $folder = $path; break }
        }
        if (-not $folder) { throw "Runtime pack missing: $name $packVersion" }
        $out = Join-Path $Destination 'licenses' "$name-$packVersion"
        $null = [IO.Directory]::CreateDirectory($out)
        $notices = @(Get-ChildItem -LiteralPath $folder -File | Where-Object {
            $_.Name -match '^(LICENSE|THIRD-PARTY-NOTICES)(\.txt)?$'
        })
        if (-not ($notices.Name -match '^LICENSE')) { throw "Missing license in $name" }
        if ($name -like 'Microsoft.NETCore.*' -and -not ($notices.Name -match '^THIRD-PARTY-NOTICES')) {
            throw 'Missing .NET runtime third-party notices.'
        }
        foreach ($notice in $notices) {
            Copy-Item -LiteralPath $notice.FullName -Destination $out
        }
    }
}

$projectXml = [xml](Get-Content -LiteralPath $project -Raw -Encoding utf8)
$version = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+(-[A-Za-z0-9.-]+)?$') { throw 'Expected an explicit release version in the project.' }

$work = New-MonitorRun 'publish'
$release = Join-Path $artifacts 'release'
$null = [IO.Directory]::CreateDirectory($release)
$docs = @('LICENSE', 'THIRD-PARTY-NOTICES.txt', 'QUICKSTART.md', 'docs/installation.md', 'docs/privacy.md')
foreach ($file in $docs) {
    if (-not [IO.File]::Exists((Join-Path $repo $file))) { throw "Missing package document: $file" }
}

$checksums = foreach ($flavor in @('portable', 'lite')) {
    $selfContained = ($flavor -eq 'portable').ToString().ToLowerInvariant()
    $properties = @("-p:SelfContained=$selfContained", '-p:PublishSingleFile=true', '-p:DebugSymbols=false', '-p:DebugType=none')
    if ($flavor -eq 'portable') { $properties += '-p:IncludeNativeLibrariesForSelfExtract=true' }
    $published = Join-Path $work $flavor 'bin'
    $bundle = Join-Path $work $flavor 'bundle'

    Restore-Monitor -Properties $properties | Out-Host
    Invoke-MonitorDotNet (@('publish', $project, '--no-restore', '--configuration', 'Release', '--runtime', $rid, '--output', $published) + $properties) | Out-Host

    # Construct a new distribution from allowlisted files only. Reject any unbundled runtime files.
    $leftovers = @(Get-ChildItem -LiteralPath $published -Recurse -File -Force | Where-Object {
        $_.Name -ne "$appName.exe" -and $_.Name -ne 'rates.json' -and $_.Name -notmatch '^(LICENSE|THIRD-PARTY-NOTICES)(\.txt)?$'
    })
    if ($leftovers.Count) { throw "Unexpected single-file publish output: $($leftovers.Name -join ', ')" }
    $null = [IO.Directory]::CreateDirectory((Join-Path $bundle 'docs'))
    foreach ($file in @("$appName.exe", 'rates.json')) {
        Copy-Item -LiteralPath (Join-Path $published $file) -Destination $bundle
    }
    foreach ($file in $docs) {
        Copy-Item -LiteralPath (Join-Path $repo $file) -Destination (Join-Path $bundle $file)
    }
    if ($flavor -eq 'portable') { Copy-RuntimeNotices -Destination $bundle }

    $name = "$appName-$version-$rid-$flavor.zip"
    $archive = Join-Path $work $name
    [IO.Compression.ZipFile]::CreateFromDirectory($bundle, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    $extracted = Join-Path $work $flavor 'extracted'
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extracted)
    foreach ($source in Get-ChildItem -LiteralPath $bundle -Recurse -File) {
        $relative = [IO.Path]::GetRelativePath($bundle, $source.FullName)
        $copy = Join-Path $extracted $relative
        if ((Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $source.FullName).Hash) {
            throw "Archive verification failed: $relative"
        }
    }
    Invoke-MonitorTest -Exe (Join-Path $extracted "$appName.exe") -OutputDirectory (Join-Path $work $flavor 'test') | Out-Host
    "$((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant())  $name"
}

# Keep the previous release intact if either publish, extraction or smoke test failed.
foreach ($flavor in @('portable', 'lite')) {
    $name = "$appName-$version-$rid-$flavor.zip"
    Copy-Item -LiteralPath (Join-Path $work $name) -Destination $release -Force
}
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'), ($checksums -join [char]10) + [char]10, [Text.UTF8Encoding]::new($false))
Write-Host "Verified release assets in $release"
