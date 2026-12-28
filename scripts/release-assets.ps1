# Shared by local packaging, the workflow and isolated delivery tests.
function Get-MonitorArchiveNames {
    param([Parameter(Mandatory)][string] $Version)
    foreach ($flavor in 'source', "$rid-portable", "$rid-lite") {
        "$appName-$Version-$flavor.zip"
    }
}

function Assert-MonitorRelease {
    param(
        [Parameter(Mandatory)][string] $Directory,
        [Parameter(Mandatory)][string] $Version
    )
    $names = @(Get-MonitorArchiveNames $Version)
    $entries = @(Get-ChildItem -LiteralPath $Directory -Force)
    $expected = $names + 'SHA256SUMS'
    if ($entries.Count -ne $expected.Count -or ($entries | Where-Object {
        $_.Name -cnotin $expected -or $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
    })) {
        throw "Expected only the three $Version archives and SHA256SUMS in $Directory."
    }
    $manifest = @(Get-Content -LiteralPath (Join-Path $Directory 'SHA256SUMS') -Encoding utf8)
    if ($manifest.Count -ne $names.Count) { throw 'Expected three release checksums.' }
    foreach ($name in $names) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $Directory $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($manifest -cnotcontains "$hash  $name") { throw "Release checksum mismatch: $name" }
    }
}

function Publish-MonitorRelease {
    param(
        [Parameter(Mandatory)][string] $Work,
        [Parameter(Mandatory)][string] $ReleaseRoot,
        [Parameter(Mandatory)][string] $Version
    )
    $destination = Join-Path $ReleaseRoot "v$Version"
    $staging = Join-Path $Work 'staging'
    $null = [IO.Directory]::CreateDirectory($staging)
    $hashes = foreach ($name in Get-MonitorArchiveNames $Version) {
        $original = Join-Path $Work $name
        $hash = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash.ToLowerInvariant()
        [IO.File]::Move($original, (Join-Path $staging $name))
        "$hash  $name"
    }
    [IO.File]::WriteAllText((Join-Path $staging 'SHA256SUMS'), ($hashes -join [char]10) + [char]10, [Text.UTF8Encoding]::new($false))
    Assert-MonitorRelease -Directory $staging -Version $Version
    $null = [IO.Directory]::CreateDirectory($ReleaseRoot)
    # A single same-volume rename. Never merge or replace, even if another build won the race.
    [IO.Directory]::Move($staging, $destination)
    Write-Host "Verified release assets in $destination"
}
