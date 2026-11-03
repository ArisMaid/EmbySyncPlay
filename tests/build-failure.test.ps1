$ErrorActionPreference = 'Stop'
$copied = $false
function docker { $global:LASTEXITCODE = 23 }
function Copy-Item { $script:copied = $true }
$failed = $false
try {
    & (Join-Path $PSScriptRoot '..\scripts\build.ps1')
} catch {
    if ($_.Exception.Message -notmatch 'exit code 23') { throw }
    $failed = $true
}
if (-not $failed -or $copied) { throw 'Failed build must stop without copying any artifact.' }
Write-Output 'PASS: failed Docker build stops before copying an artifact.'
