# Windows PowerShell 5.1 and PowerShell 7: invoke the real entry points with
# local doubles. No services, registry keys, subprocesses or HTTP are used.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$windows = Split-Path $PSScriptRoot -Parent
$names = @('Fixture API', 'Fixture Worker')
$targets = @{ ApiServiceName = $names[0]; WorkerServiceName = $names[1]; NoPause = $true }
$failed = 0

function New-Object {
    if ($args[0] -ne 'Security.Principal.WindowsPrincipal') { throw 'Unexpected constructor' }
    $principal = [pscustomobject]@{}
    Add-Member -InputObject $principal -MemberType ScriptMethod -Name IsInRole -Value { return $mock.Admin }
    return $principal
}
function Start-Process { $mock.Calls.Add('relaunch'); throw 'No relaunch allowed' }
function Read-Host { $mock.Calls.Add('prompt'); throw 'No prompts allowed' }
function Get-Credential { $mock.Calls.Add('credential prompt'); throw 'Unexpected prompt' }
function Test-Path { return $true }
function New-Item { $mock.Calls.Add('publish directory') }
function dotnet { $mock.Calls.Add("dotnet $args"); $global:LASTEXITCODE = 0 }
function Get-Service {
    param([string[]]$Name)
    foreach ($n in $Name) {
        $mock.Calls.Add("query $n")
        if ($n -notin $names) { throw 'Unexpected service' }
        if ($scenario -in 'missing','custom' -and $n -eq $names[1]) { continue }
        $status = if ($scenario -eq 'stopped' -and $n -eq $names[1]) { 'Stopped' } else { 'Running' }
        [pscustomobject]@{ Name = $n; Status = $status; StartType = 'Automatic' }
    }
}
function Start-Service { param([string[]]$Name) $mock.Calls.Add("start $Name") }
function Stop-Service { param([string[]]$Name) $mock.Calls.Add("stop $Name") }
function Restart-Service { param([string]$Name) $mock.Calls.Add("restart $Name"); if ($scenario -eq 'start-fail') { throw 'fixture-private' } }
function Get-WinEvent { throw 'Unexpected event log read' }
function New-Service {
    param($Name, $DisplayName, $BinaryPathName, $StartupType, $Credential)
    $mock.Calls.Add("create-as $Name")
    if ($Credential.UserName -ne '.\Fixture' -or $Credential.GetNetworkCredential().Password -ne 'fixture-private' -or
        $BinaryPathName -notmatch '^".*fixture output.*\.exe"$' -or $StartupType -ne 'Automatic') { throw 'Wrong account or command' }
}
function Get-CimInstance {
    param($ClassName, $Filter)
    if ($ClassName -ne 'Win32_Service' -or $Filter -notmatch "^Name='(Fixture API|Fixture Worker)'$") { throw 'Unexpected CIM query' }
    return [pscustomobject]@{ Name = $Matches[1] }
}
function Invoke-CimMethod {
    param($InputObject, $MethodName, $Arguments)
    $mock.Calls.Add("change-as $($InputObject.Name)")
    if ($MethodName -ne 'Change' -or $Arguments.StartName -ne '.\Fixture' -or $Arguments.StartPassword -ne 'fixture-private' -or
        $Arguments.PathName -notmatch '^".*fixture output.*\.exe"$' -or $Arguments.StartMode -ne 'Automatic') { throw 'Wrong account or command' }
    if ($scenario -eq 'cim-error') { throw 'fixture-private' }
    $code = if ($scenario -eq 'cim-fail') { 2 } else { 0 }
    return @{ ReturnValue = $code }
}
function Invoke-WebRequest {
    $mock.Calls.Add('probe')
    if ($scenario -eq 'offline') { throw 'fixture-private' }
    if ($scenario -eq 'unauthorized') {
        $error401 = [Exception]::new('fixture-private')
        Add-Member -InputObject $error401 -MemberType NoteProperty -Name Response -Value @{ StatusCode = 401 }
        throw $error401
    }
    $code = if ($scenario -eq 'bad-probe') { 503 } else { 200 }
    return @{ StatusCode = $code }
}
function sc.exe {
    $mock.Calls.Add("sc $args")
    $global:LASTEXITCODE = 0
    if ($scenario -eq 'sc-fail') { $global:LASTEXITCODE = 5; Write-Output 'fixture-private' }
}
function Get-Item {
    param([string]$LiteralPath)
    $mock.Calls.Add("read $LiteralPath")
    if ($scenario -eq 'read-fail') { throw 'fixture-private' }
    $key = [pscustomobject]@{ Existing = $mock.Existing }
    Add-Member -InputObject $key -MemberType ScriptMethod -Name GetValue -Value {
        if ($args[0] -ne 'Environment') { throw 'Unexpected registry value' }
        return ,$this.Existing
    }
    return $key
}
function Get-ItemProperty { throw 'Unexpected property read' }
function Remove-ItemProperty { throw 'Unexpected property removal' }
function Set-ItemProperty { throw 'Unexpected property replacement' }
function New-ItemProperty {
    param($LiteralPath, $Name, $PropertyType, [string[]]$Value, [switch]$Force)
    if ($PropertyType -ne 'MultiString' -or $Name -ne 'Environment') { throw 'Unexpected registry write' }
    $mock.Environment[(Split-Path $LiteralPath -Leaf)] = $Value
}
foreach ($cmd in 'Start-Process','Get-Service','Start-Service','Stop-Service','Restart-Service','sc.exe','Get-Item',
    'Get-ItemProperty','New-ItemProperty','Set-ItemProperty','Remove-ItemProperty','Invoke-WebRequest','dotnet','New-Service','Get-CimInstance','Invoke-CimMethod') {
    if ((Get-Command $cmd).CommandType -ne 'Function') { throw "Missing double: $cmd" }
}

function Assert-True([bool]$ok, [string]$reason) { if (-not $ok) { throw $reason } }

function Test-Entry([string]$script, [string]$scenario, [int]$expected, [hashtable]$options = @{}) {
    $mock = @{
        Admin = $scenario -notin @('preview','denied')
        Calls = [Collections.Generic.List[string]]::new()
        Environment = @{}
        Existing = [string[]]@('EXTRA=abc=def','ASPNETCORE_URLS=fixture-binding','Auth__Password=fixture-private',
            'TEMPLEOSRS__APIKEY=old','DiscordBot__Token=fixture-private')
    }
    if ($scenario -eq 'missing') { $mock.Existing = $null }
    $params = $targets.Clone()
    if ($script -ne 'check') { $params.Confirm = $false }
    if ($script -in 'install','update') {
        $params.RepoRoot = Join-Path $windows 'fixture repo'
        $params.PublishRoot = Join-Path $windows 'fixture output'
    }
    $params += $options
    $global:LASTEXITCODE = 0
    try {
        $report = (& (Join-Path $windows "$script-services.ps1") @params *>&1) -join [Environment]::NewLine
        $code = $LASTEXITCODE
        Assert-True ($report -notmatch 'fixture-private') 'sensitive output'
        Assert-True ($code -eq $expected) "wrong exit code: $code"
        if ($expected) { Assert-True ($report -match 'FAIL:') 'missing failure report' }
        $calls = $mock.Calls -join ';'
        Assert-True ($calls -notmatch 'fixture-private|password=') 'credential forwarded to a process'
        if ($scenario -eq 'custom') {
            Assert-True ($calls -match 'change-as Fixture API' -and $calls -match 'create-as Fixture Worker' -and
                $calls -notmatch 'LocalSystem') 'incorrect custom credential handling'
        }
        if ($scenario -like 'cim-*') {
            Assert-True ($calls -match 'change-as Fixture API' -and $calls -notmatch 'Fixture Worker|sc |restart|start |read HKLM') 'did not stop after CIM failure'
        }
        if ($scenario -in 'preview','denied','wildcard') {
            Assert-True (-not $calls -and $mock.Environment.Count -eq 0) 'unexpected action'
            if ($scenario -eq 'denied') { Assert-True ($report -match 'Administrator') 'no elevation instructions' }
        }
        if ($scenario -eq 'preserve') {
            Assert-True ($calls -notmatch '(^|;)(restart|start) |LocalSystem|dotnet') 'false switch or account not preserved'
            foreach ($name in $names) {
                $values = $mock.Environment[$name]
                Assert-True ($values -ccontains 'EXTRA=abc=def' -and $values -ccontains 'Auth__Password=fixture-private' -and
                    $values -ccontains 'ASPNETCORE_URLS=fixture-binding' -and $values -ccontains 'DiscordBot__Token=fixture-private') 'unowned value lost'
                Assert-True ($values -ccontains 'TempleOsrs__ApiKey=fixture-new' -and $values -notcontains 'TempleOsrs__ApiKey=old') 'override did not replace key'
            }
        }
        if ($scenario -eq 'missing' -and $script -eq 'install') {
            Assert-True ($mock.Environment[$names[1]] -contains 'DOTNET_ENVIRONMENT=Production') 'missing service defaults'
            Assert-True ($calls -match 'sc create Fixture Worker') 'missing create'
        }
        if ($scenario -eq 'start-fail') { Assert-True ($calls -match 'restart Fixture API') 'startup not reached' }
        if ($scenario -eq 'read-fail') { Assert-True ($calls -match 'read HKLM' -and $mock.Environment.Count -eq 0) 'overwrote unreadable settings' }
        if ($scenario -eq 'ok' -and $script -eq 'update') {
            Assert-True ($calls -match 'stop Fixture API Fixture Worker' -and $calls -match 'start Fixture API Fixture Worker' -and
                $calls -match 'dotnet publish .*fixture repo.*-c Debug -o .*fixture output') 'lost update inputs'
        }
        if ($scenario -eq 'ok' -and $script -eq 'uninstall') {
            Assert-True ($calls -match 'sc delete Fixture API' -and $calls -match 'sc delete Fixture Worker') 'lost uninstall targets'
        }
        Write-Host "PASS $script/$scenario"
    } catch {
        $script:failed++
        Write-Host "FAIL $script/$scenario ($($_.Exception.Message))"
    }
}

foreach ($scriptName in 'install','update','uninstall') {
    Test-Entry $scriptName preview 0 @{ WhatIf = $true }
    Test-Entry $scriptName denied 1
}
Test-Entry install preview 0 @{ WhatIf = $true; PublishFirst = $true; UseLocalSystem = $false; ServiceAccount = 'Fixture'; AuthPassword = 'fixture-private' }
Test-Entry install preserve 0 @{ StartAfterInstall = $false; PublishFirst = $false; TempleApiKey = 'fixture-new' }
Test-Entry install missing 0 @{ StartAfterInstall = $false }
Test-Entry install read-fail 1
Test-Entry install start-fail 1
$custom = @{ StartAfterInstall = $false; UseLocalSystem = $false; ServiceAccount = '.\Fixture'; ServicePassword = 'fixture-private' }
Test-Entry install sc-fail 1 $custom
Test-Entry install custom 0 $custom
$credential = [PSCredential]::new('.\Fixture', (ConvertTo-SecureString 'fixture-private' -AsPlainText -Force))
Test-Entry install custom 0 @{ StartAfterInstall = $false; UseLocalSystem = $false; ServiceCredential = $credential }
Test-Entry install cim-fail 1 $custom
Test-Entry install cim-error 1 $custom
Test-Entry update ok 0 @{ Configuration = 'Debug' }
Test-Entry update stopped 1
Test-Entry uninstall ok 0
Test-Entry uninstall sc-fail 1
Test-Entry check ok 0
Test-Entry check unauthorized 0
foreach ($bad in 'missing','stopped','bad-probe','offline') { Test-Entry check $bad 1 }
$targets.ApiServiceName = 'Fixture*'
Test-Entry uninstall wildcard 1
if ($failed) { throw "$failed Windows service regression(s) failed" }
