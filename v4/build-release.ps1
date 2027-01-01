#Requires -Version 7.0
# Use only the locked, pre-fetched dependencies. Never package an existing profile.
$ErrorActionPreference = 'Stop'
$original = @{}
foreach ($name in 'RUSTFLAGS','CARGO_ENCODED_RUSTFLAGS','CARGO_TARGET_DIR','PYTHONUTF8') {
    $original[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
Push-Location -LiteralPath $PSScriptRoot
try {
    $cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
    $flags = @("--remap-path-prefix=$env:USERPROFILE=/home/builder",
               "--remap-path-prefix=$cargoHome=/cargo",
               "--remap-path-prefix=$PSScriptRoot=/build")
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]31
    $env:CARGO_TARGET_DIR = Join-Path $PSScriptRoot 'target'
    $env:PYTHONUTF8 = '1'
    cargo build --locked --offline --release
    if ($LASTEXITCODE -ne 0) { throw 'Cargo build failed.' }
    python -B package.py
    if ($LASTEXITCODE -ne 0) { throw 'Package validation failed.' }
} finally {
    Pop-Location
    foreach ($name in $original.Keys) {
        if ($null -eq $original[$name]) {
            Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
        } else {
            [Environment]::SetEnvironmentVariable($name, $original[$name], 'Process')
        }
    }
}
