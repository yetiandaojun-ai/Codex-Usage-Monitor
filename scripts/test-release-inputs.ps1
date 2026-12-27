#Requires -Version 7.0
# Exercise the real project globs on synthetic files, never in the checkout's src or tests.
[CmdletBinding()]
param()

. "$PSScriptRoot/common.ps1"
$fixture = New-MonitorRun 'release-inputs'
foreach ($path in 'src','scripts','tests/备份本地') {
    $null = [IO.Directory]::CreateDirectory((Join-Path $fixture $path))
}
foreach ($path in 'global.json','scripts/common.ps1','src/UsageDesk.csproj') {
    Copy-Item -LiteralPath (Join-Path $repo $path) -Destination (Join-Path $fixture $path)
}
$ignored = @('tests/备份本地/Private.cs','tests/Private.secrets.cs','src/Private.secrets.cs')
if (Test-Path -LiteralPath (Join-Path $repo '.git')) {
    foreach ($path in $ignored) {
        git -C $repo check-ignore --no-index --quiet -- $path
        if ($LASTEXITCODE -ne 0) { throw "Fixture should be ignored by Git: $path" }
    }
}
. "$fixture/scripts/common.ps1"
$manifest = @('src/Example.cs','tests/NewTest.cs')
foreach ($path in $manifest + $ignored[0]) {
    [IO.File]::WriteAllText((Join-Path $fixture $path), '// synthetic')
}
# A new top-level test is included, but nested test backups are excluded by the project.
Assert-MonitorCompile -Files $manifest
foreach ($path in $ignored[1..2]) {
    $file = Join-Path $fixture $path
    [IO.File]::WriteAllText($file, '// synthetic')
    try {
        Assert-MonitorCompile -Files $manifest
        throw "Expected Compile check to reject $path"
    } catch {
        if ($_.Exception.Message -notlike "Compile inventory mismatch*$path*") { throw }
    } finally {
        Remove-Item -LiteralPath $file
    }
}
Write-Host 'PASS: ignored test backup excluded and unauthorized Compile items rejected.'
