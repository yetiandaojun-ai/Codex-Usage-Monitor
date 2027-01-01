#Requires -Version 7.0
# Look for common accidental inclusions. Never echo a matched secret.
. "$PSScriptRoot/common.ps1"
$root = Split-Path $PSScriptRoot -Parent
if (Test-Path -LiteralPath (Join-Path $root '.git')) {
    $files = @(git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard)
    if ($LASTEXITCODE -ne 0) { throw 'Git inventory failed.' }
} else {
    $files = @(Get-ChildItem -LiteralPath $root -File -Recurse -Force | ForEach-Object {
        [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\','/')
    } | Where-Object { $_ -notmatch '^(artifacts/|src/(bin|obj)/)' })
}

$problems = [Collections.Generic.List[string]]::new()
$links = 0
$indicators = @(
    '(?i)[a-z]:[\\/]+Users[\\/]+[^\\/]+[\\/]+',
    '(?i)-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----',
    '\b(?:sk-[a-zA-Z0-9_-]{24,}|gh[pousr]_[a-zA-Z0-9]{24,}|github_pat_[a-zA-Z0-9_]{24,})',
    '(?i)"(?:access_token|refresh_token|id_token|OPENAI_API_KEY)"\s*:\s*"[^"]{10,}"'
)
foreach ($file in $files) {
    $absolute = Join-Path $root $file
    if ($file -match '(?i)(^|/)(?:artifacts|[.]codex|bin|obj|cache-v\d+|preview-index|verify-index|selftest)/' -or
        $file -match '(?i)\.(exe|dll|pdb|pfx|pem|key|csv|zip|jsonl|zst|sqlite[0-9-]*|db|log)$' -or
        ($file -match '\.json$' -and $file -notin @('global.json','src/rates.json','src/packages.lock.json','v4/core/rates.json'))) {
        $problems.Add("Unexpected file in source tree: $file")
        continue
    }
    if (-not [IO.File]::Exists($absolute)) { $problems.Add("Missing file: $file"); continue }
    if ((Get-Item -LiteralPath $absolute -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        $problems.Add("Unexpected symbolic link: $file")
        continue
    }
    if ($file -eq 'src/meter.ico' -or $file -match '^docs/images/[\w-]+\.png$') { continue }
    $body = [IO.File]::ReadAllText($absolute)
    if ($body.Contains([char]0)) { $problems.Add("Unexpected binary: $file"); continue }
    foreach ($indicator in $indicators) {
        if ($body -match $indicator) { $problems.Add("Review potential private data: $file"); break }
    }
    if ($file -notmatch '\.md$') { continue }
    foreach ($link in [regex]::Matches($body, '\]\(([^)]+)\)')) {
        $target = $link.Groups[1].Value.Split('#')[0]
        if (!$target -or $target -match '^(https?://|mailto:)') { continue }
        $links++
        $to = [IO.Path]::GetFullPath($target, (Split-Path $absolute -Parent))
        $relative = [IO.Path]::GetRelativePath($root, $to).Replace('\','/')
        if ($relative -cnotin $files) { $problems.Add("Local link missing in $file -> $relative") }
    }
}
if ($problems.Count) { throw ($problems -join [Environment]::NewLine) }
Assert-MonitorCompile -Files $files
Write-Host "PASS: $($files.Count) source files, $links local document links. Review image contents separately."
