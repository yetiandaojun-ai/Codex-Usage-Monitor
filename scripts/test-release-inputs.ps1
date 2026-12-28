#Requires -Version 7.0
# Exercise the real project globs on synthetic files, never in the checkout's src or tests.
[CmdletBinding()]
param()

. "$PSScriptRoot/common.ps1"
$parent = New-MonitorRun 'release-inputs'
$fixture = Join-Path $parent 'source'
foreach ($path in 'src/备份本地','scripts','tests/备份本地') {
    $null = [IO.Directory]::CreateDirectory((Join-Path $fixture $path))
}
foreach ($path in 'global.json','scripts/common.ps1','src/UsageDesk.csproj') {
    Copy-Item -LiteralPath (Join-Path $repo $path) -Destination (Join-Path $fixture $path)
}
# Each of these would affect the project without the isolation switches.
foreach ($file in 'Directory.Build.props','Directory.Build.targets','Directory.Packages.props') {
    [IO.File]::WriteAllText((Join-Path $parent $file),
        "<Project><PropertyGroup><Company>Local packaging fixture $file</Company></PropertyGroup></Project>")
}
[IO.File]::WriteAllText((Join-Path $parent 'Directory.Build.rsp'), '-p:Company=ResponseFileFixture')
$backup = 'tests/备份本地/Private.cs'
$unexpected = @('tests/Private.secrets.cs','src/Private.secrets.cs','src/备份本地/Private.cs',
    'tests/Private.secrets.g.cs','src/Private.secrets.AssemblyInfo.cs')
if (Test-Path -LiteralPath (Join-Path $repo '.git')) {
    foreach ($path in @($backup) + $unexpected) {
        git -C $repo check-ignore --no-index --quiet -- $path
        if ($LASTEXITCODE -ne 0) { throw "Fixture should be ignored by Git: $path" }
    }
}
. "$fixture/scripts/common.ps1"
$manifest = @('src/Example.cs','tests/NewTest.cs')
foreach ($path in $manifest + $backup) {
    [IO.File]::WriteAllText((Join-Path $fixture $path), '// synthetic')
}
# A new top-level test is included, but nested test backups are excluded by the project.
Assert-MonitorCompile -Files $manifest
foreach ($path in $unexpected) {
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
Write-Host 'PASS: parent imports isolated, ignored test backup excluded and unauthorized Compile items rejected.'
