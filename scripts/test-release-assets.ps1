#Requires -Version 7.0
# Exercise directory handoff with tiny synthetic archives, without invoking Git or a build.
[CmdletBinding()]
param()

. "$PSScriptRoot/common.ps1"
. "$PSScriptRoot/release-assets.ps1"
$fixture = New-MonitorRun 'release-assets'
$releaseRoot = Join-Path $fixture 'release'

function New-ArchiveFixture {
    param([string] $Version, [switch] $Incomplete)
    $work = Join-Path $fixture ([Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($work)
    foreach ($name in Get-MonitorArchiveNames $Version) {
        if ($Incomplete -and $name.EndsWith('-lite.zip')) { continue }
        $zip = [IO.Compression.ZipFile]::Open((Join-Path $work $name), [IO.Compression.ZipArchiveMode]::Create)
        try { $null = $zip.CreateEntry([Guid]::NewGuid().ToString('N')) }
        finally { $zip.Dispose() }
    }
    return $work
}

function Assert-RejectedRelease {
    param([scriptblock] $Action, [string] $Expected)
    try { & $Action }
    catch {
        if ($_.Exception.Message -notmatch $Expected) { throw }
        return
    }
    throw "Expected release check to fail: $Expected"
}

foreach ($version in '1.0.0','1.0.1') {
    Publish-MonitorRelease -Work (New-ArchiveFixture $version) -ReleaseRoot $releaseRoot -Version $version
}
$first = Join-Path $releaseRoot 'v1.0.0'
$second = Join-Path $releaseRoot 'v1.0.1'
$before = [IO.File]::ReadAllText((Join-Path $first 'SHA256SUMS'))

# Missing last input leaves only the work area partially staged.
$work = New-ArchiveFixture '1.0.2' -Incomplete
Assert-RejectedRelease { Publish-MonitorRelease $work $releaseRoot '1.0.2' } '1\.0\.2-win-x64-lite\.zip'
if (Test-Path -LiteralPath (Join-Path $releaseRoot 'v1.0.2')) { throw 'Incomplete release was exposed.' }
if (@(Get-ChildItem -LiteralPath (Join-Path $work 'staging')).Count -ne 2) { throw 'Interruption case missed staging.' }

# An existing destination must also win a race at the final rename.
$work = New-ArchiveFixture '1.0.0'
try {
    Publish-MonitorRelease $work $releaseRoot '1.0.0'
    throw 'Expected the existing directory to block delivery.'
}
catch [IO.IOException] { }
if ($before -cne [IO.File]::ReadAllText((Join-Path $first 'SHA256SUMS'))) { throw 'Existing release overwritten.' }
Assert-MonitorRelease $first '1.0.0'
Assert-MonitorRelease $second '1.0.1'

# Faults stay confined to an unpublished copy of the fixture.
$staging = Join-Path $work 'staging'
Assert-MonitorRelease $staging '1.0.0'
$foreign = Join-Path $staging 'foreign.zip'
[IO.File]::WriteAllText($foreign, 'foreign')
Assert-RejectedRelease { Assert-MonitorRelease $staging '1.0.0' } 'Expected only'
Remove-Item -LiteralPath $foreign
$manifest = Join-Path $staging 'SHA256SUMS'
$lines = [IO.File]::ReadAllLines($manifest)
[IO.File]::WriteAllLines($manifest, @($lines[0], $lines[0], $lines[2]))
Assert-RejectedRelease { Assert-MonitorRelease $staging '1.0.0' } 'checksum mismatch'
[IO.File]::WriteAllLines($manifest, $lines)
[IO.File]::AppendAllText((Join-Path $staging "$appName-1.0.0-source.zip"), 'corrupt')
Assert-RejectedRelease { Assert-MonitorRelease $staging '1.0.0' } 'checksum mismatch'
Write-Host 'PASS: independent versions, interrupted staging, same-version refusal and checksum failures.'
