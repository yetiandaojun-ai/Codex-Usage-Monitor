#Requires -Version 7.0
# Local only. Compile the exact source ZIP exported from the verified release tag.
[CmdletBinding()]
param([string] $Tag, [switch] $Offline)

. "$PSScriptRoot/common.ps1"

function Invoke-ReleaseGit {
    param([string[]] $Arguments)
    & git -C $repo -c core.quotepath=false @Arguments
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments[0]) failed." }
}

if (!(Test-Path -LiteralPath (Join-Path $repo '.git'))) {
    throw 'Packaging requires a tagged Git checkout. Use scripts/build.ps1 to build a source ZIP.'
}
$version = Get-MonitorVersion
if (!$Tag) { $Tag = "v$version" }
if ($Tag -cne "v$version") { throw 'Release tag must match the project version.' }
if (Invoke-ReleaseGit @('status','--porcelain=v1','--untracked-files=all')) {
    throw 'Packaging requires a clean checkout, including the index and untracked files.'
}
$commit = Invoke-ReleaseGit @('rev-parse','--verify',"refs/tags/$Tag^{commit}")
if ($commit -cne (Invoke-ReleaseGit @('rev-parse','--verify','HEAD'))) {
    throw 'HEAD must be the release tag commit.'
}
$inventory = @(Invoke-ReleaseGit @('ls-tree','-r','--name-only',$commit))
$work = New-MonitorRun 'publish'
$release = Join-Path $artifacts 'release'
$sourceName = "$appName-$version-source.zip"
$sourceZip = Join-Path $work $sourceName
$source = Join-Path $work 'source'
Invoke-ReleaseGit @('archive','--format=zip',"--output=$sourceZip",$commit)
[IO.Compression.ZipFile]::ExtractToDirectory($sourceZip, $source)
$extractedFiles = @(Get-ChildItem -LiteralPath $source -Force -Recurse -File | ForEach-Object {
    [IO.Path]::GetRelativePath($source, $_.FullName).Replace('\','/')
})
if (Compare-Object $inventory $extractedFiles -CaseSensitive) { throw 'Source ZIP differs from the tagged file list.' }
Write-Host "Exported $Tag ($commit) to $sourceZip"

# Switch the project, working directory and helpers to the extracted source.
# No compiler call below uses the developer checkout, including ignored files.
. "$source/scripts/common.ps1"
if ((Get-MonitorVersion) -cne $version) { throw 'Archived version mismatch.' }
& "$source/scripts/check-source.ps1"
& "$source/scripts/test.ps1" -Offline:$Offline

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

$docs = @('LICENSE', 'THIRD-PARTY-NOTICES.txt', 'QUICKSTART.md', 'docs/installation.md', 'docs/privacy.md')
foreach ($file in $docs) {
    if (-not [IO.File]::Exists((Join-Path $repo $file))) { throw "Missing package document: $file" }
}

$packages = foreach ($flavor in @('portable', 'lite')) {
    $selfContained = ($flavor -eq 'portable').ToString().ToLowerInvariant()
    $properties = @("-p:SelfContained=$selfContained", '-p:PublishSingleFile=true', '-p:DebugSymbols=false', '-p:DebugType=none')
    if ($flavor -eq 'portable') { $properties += '-p:IncludeNativeLibrariesForSelfExtract=true' }
    $published = Join-Path $work $flavor 'bin'
    $bundle = Join-Path $work $flavor 'bundle'

    Restore-Monitor -Properties $properties -Offline:$Offline | Out-Host
    $result = Join-Path $work "$flavor.json"
    Invoke-MonitorDotNet (@('publish', $project, '--no-restore', '--configuration', 'Release', '--runtime', $rid, '--output', $published) +
        $properties + (Get-MonitorCompileArguments $result)) | Out-Host
    Assert-MonitorCompile -Files $inventory -Result $result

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
    foreach ($original in Get-ChildItem -LiteralPath $bundle -Recurse -File) {
        $relative = [IO.Path]::GetRelativePath($bundle, $original.FullName)
        $copy = Join-Path $extracted $relative
        if ((Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $original.FullName).Hash) {
            throw "Archive verification failed: $relative"
        }
    }
    Invoke-MonitorTest -Exe (Join-Path $extracted "$appName.exe") -OutputDirectory (Join-Path $work $flavor 'test') | Out-Host
    $name
}

# Keep previous assets intact until all source and binary checks have passed.
$null = [IO.Directory]::CreateDirectory($release)
$hashes = foreach ($name in @($sourceName) + $packages) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $work $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    Copy-Item -LiteralPath (Join-Path $work $name) -Destination $release -Force
    if ((Get-FileHash -LiteralPath (Join-Path $release $name)).Hash -ne $hash) { throw "Copy failed: $name" }
    "$hash  $name"
}
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'), ($hashes -join [char]10) + [char]10, [Text.UTF8Encoding]::new($false))
Write-Host "Verified release assets in $release"
