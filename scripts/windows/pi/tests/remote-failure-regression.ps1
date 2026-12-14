# Run the PowerShell entry points with local command doubles, never a real Pi.
# Requires Git for Windows bash.exe (or Bash on Unix).
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pi = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$shellMock = (Resolve-Path (Join-Path $pi '../../linux/tests/wrapper-regression.sh')).Path
$bash = (Get-Command bash -CommandType Application | Select-Object -First 1).Source
$root = Join-Path ([IO.Path]::GetTempPath()) ('sct-wrappers-' + [Guid]::NewGuid().ToString('N'))
$scriptFile = Join-Path $root 'remote.sh'
$failures = 0

function scp { $global:LASTEXITCODE = 0 }
function Invoke-WebRequest { return @{ StatusCode = 200 } }
function Out-Host { process { Write-Host "$_" } }
function ssh {
    $command = $args[-1]
    if ($command -like 'rm -rf /tmp/swedesclantracker-*') {
        $global:LASTEXITCODE = 0
        return
    }
    # Never invoke an absolute executable from the payload. PATH in the
    # synthetic remote is empty; all commands are Bash stubs or builtins.
    $command = $command.Replace('/usr/bin/curl ', 'curl ')
    if ($command -match '(?:^|\s)/(?:usr/)?(?:s?bin)/') { throw 'Unexpected absolute command' }
    [IO.File]::WriteAllText($scriptFile, $command, [Text.UTF8Encoding]::new($false))
    & $bash --noprofile --norc $shellMock $scenario $scriptFile
}

function Test-Entry {
    param([string]$Scenario, [string]$Script, [hashtable]$Options, [int]$Expected)
    $arguments = @{
        HostOrIp = 'mock.invalid'; User = 'fixture'; NoPause = $true
        KeyPath = $PSCommandPath; KnownHostsPath = $PSCommandPath
    }
    $arguments += $Options
    $global:LASTEXITCODE = 0
    $output = & (Join-Path $pi "$Script.ps1") @arguments *>&1
    $code = $LASTEXITCODE
    $report = $output -join [Environment]::NewLine
    if ($code -ne $Expected -or ($Expected -ne 0 -and $report -notmatch 'FAIL:') -or
        ($Expected -eq 0 -and $report -notmatch 'OK:') -or
        ($Scenario -eq 'api-fail' -and $report -match 'STARTED-WORKER') -or
        ($Scenario -eq 'sql-fail' -and $report -notmatch 'CLEANUP-RAN') -or
        ($Scenario -eq 'cleanup-fail' -and $report -notmatch 'SQL succeeded')) {
        $script:failures++
        Write-Host "FAIL $Script/$Scenario (exit $code): $report"
    } else {
        Write-Host "PASS $Script/$Scenario"
    }
}

try {
    foreach ($artifact in 'api', 'worker', 'frontend') {
        New-Item -ItemType Directory -Force -Path (Join-Path $root "deploy/pi/$artifact") | Out-Null
    }
    $bundle = Join-Path $root 'deploy/pi/frontend'
    New-Item -ItemType Directory -Path (Join-Path $bundle 'assets') | Out-Null
    [IO.File]::WriteAllText((Join-Path $bundle 'index.html'), 'fixture')
    [IO.File]::WriteAllText((Join-Path $bundle 'assets/index-AbCd1234.js'), 'fetch("/api/status")')
    foreach ($name in 'control-pi-api', 'control-pi-worker') {
        $stop = @{ Action = 'stop'; Confirm = $false }
        Test-Entry ok $name $stop 0
        Test-Entry stop-fail $name $stop 1
        Test-Entry still-active $name $stop 1
        Test-Entry status-fail $name @{ Action = 'status' } 1
        Test-Entry ok $name @{ Action = 'start'; Confirm = $false } 0
    }
    $frontend = @{ Confirm = $false; SkipBuild = $true; RepoRoot = $root }
    Test-Entry ok deploy-pi-frontend $frontend 0
    Test-Entry copy-fail deploy-pi-frontend $frontend 1
    Test-Entry reload-fail deploy-pi-frontend $frontend 1
    $stack = @{ Confirm = $false; SkipPublish = $true; SkipVerify = $true; RepoRoot = $root }
    Test-Entry ok deploy-pi-stack $stack 0
    Test-Entry worker-inactive deploy-pi-stack $stack 1
    Test-Entry api-fail deploy-pi-stack $stack 1
    Test-Entry ok repair-pi-promotion-posted-ownership @{} 0
    Test-Entry sql-fail repair-pi-promotion-posted-ownership @{} 1
    Test-Entry cleanup-fail repair-pi-promotion-posted-ownership @{ Apply = $true } 1
    Test-Entry ok verify-pi-stack @{} 0
    Test-Entry partial-http verify-pi-stack @{} 1
    Test-Entry bad-http verify-pi-stack @{} 1
    Test-Entry worker-inactive verify-pi-stack @{} 1
} finally {
    foreach ($file in 'index.html', 'assets/index-AbCd1234.js') {
        [IO.File]::Delete((Join-Path $root "deploy/pi/frontend/$file"))
    }
    if (Test-Path -LiteralPath $scriptFile) { [IO.File]::Delete($scriptFile) }
    foreach ($leaf in 'deploy/pi/api', 'deploy/pi/worker', 'deploy/pi/frontend/assets', 'deploy/pi/frontend', 'deploy/pi', 'deploy', '.') {
        $dir = Join-Path $root $leaf
        if (Test-Path -LiteralPath $dir) { [IO.Directory]::Delete([IO.Path]::GetFullPath($dir)) }
    }
}
if ($failures -ne 0) { throw "$failures wrapper regressions failed" }
