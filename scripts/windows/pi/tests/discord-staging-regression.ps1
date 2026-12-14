# Child process only. No Pi access: mock SSH, SCP, paths, profiles and token.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pi = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$shellMock = (Resolve-Path (Join-Path $pi '../../linux/tests/wrapper-regression.sh')).Path
$bash = (Get-Command bash -CommandType Application | Select-Object -First 1).Source
$payload = [IO.Path]::GetTempFileName()
$profiles = [IO.Path]::GetTempFileName()
$env:DISCORD_BOT_TOKEN = 'ambient-CANARY'
$fixture = @{
    File = @(
        'DiscordBot__Enabled=true', 'DiscordBot__Token=existing-CANARY',
        'DiscordBot__AdminRoleId=111', 'DiscordBot__GuildId=222',
        'DiscordBot__ChannelId=333', 'DiscordBot__PetHiscoresChannelId=0',
        'DiscordBot__RankRoleIds__Commander=777', 'Other__Setting=preserved'
    )
    RunningChannel = '333'; Uploads = 0; Restarts = 0; Reads = 0
}
$original = $fixture.File
$failed = 0

function Read-Host {
    param([string]$Prompt, [switch]$AsSecureString)
    if (-not $AsSecureString) { throw 'Unexpected unmasked prompt' }
    $fixture.Prompted = $true
    return ConvertTo-SecureString 'masked-CANARY' -AsPlainText -Force
}
function scp {
    if (($args -join ' ') -match 'CANARY') { $fixture.Leak = $true }
    if (-not $fixture.Stage -or $args[-1] -ne "fixture@mock.invalid:$($fixture.Stage)/worker.env") {
        throw 'Attempt to upload outside private staging'
    }
    $fixture.LocalTemp = $args[-2]
    $fixture.Uploaded = [IO.File]::ReadAllLines($fixture.LocalTemp)
    $fixture.Uploads++
    $global:LASTEXITCODE = 0
    if ($fixture.Failure -eq 'scp-throw') { throw 'transport-CANARY' }
    if ($fixture.Failure -like 'scp-fail*') {
        $global:LASTEXITCODE = 1
        return 'transport-CANARY'
    }
}
function ssh {
    $cmd = $args[-1]
    if (($args -join ' ') -match 'CANARY') { $fixture.Leak = $true }
    if ($args[-2] -ne 'fixture@mock.invalid') { throw 'Unexpected host' }
    $global:LASTEXITCODE = 0
    if ($cmd -eq 'sudo -n cat /etc/swedesclantracker/worker.env') {
        $fixture.Reads++
        return $fixture.File
    }
    if ($cmd -match 'systemctl restart swedesclantracker-worker') {
        $fixture.Restarts++
        $fixture.RunningChannel = ($fixture.File -match '^DiscordBot__ChannelId=')[0].Split('=')[1]
        return
    }
    if ($cmd -match '(?:^|\s)/(?:usr/)?(?:s?bin)/') { throw 'Unexpected absolute command' }
    if ($cmd -match "mkdir -m 0700 -- '(/tmp/sct-worker-env-[a-f0-9]{32})'") {
        $path = $Matches[1]
        $fixture.Prepares++
    } elseif ($fixture.Stage -and $cmd.Contains("'$($fixture.Stage)/worker.env'")) {
        $path = $fixture.Stage
        if ($cmd -match 'rmdir') { $fixture.Cleanups++ }
        if ($cmd -match 'install -m 0600') { $fixture.Applies++ }
    } else {
        throw 'Unexpected staging path'
    }
    [IO.File]::WriteAllText($payload, $cmd, [Text.UTF8Encoding]::new($false))
    $result = @(& $bash --noprofile --norc $shellMock "discord-$($fixture.Failure)" $payload)
    if ($result -contains 'CREATED') { $fixture.Stage = $path }
    if ($result -contains 'STOPPED') { $fixture.Stops++ }
    if ($result -contains 'INSTALLED') { $fixture.File = $fixture.Uploaded }
    if ($result -contains 'STARTED') {
        $fixture.Restarts++
        $fixture.RunningChannel = ($fixture.File -match '^DiscordBot__ChannelId=')[0].Split('=')[1]
    }
    if ($result -contains 'REMOVED') { $fixture.Removed++ }
    if ($result -contains 'CLEARED') { $fixture.Stage = $null }
    # Even successful external commands may emit unrelated sensitive text.
    return 'transport-CANARY'
}

function Invoke-Entry([string]$Name, [hashtable]$Options = @{}, [int]$ExitCode = 0) {
    $params = @{
        HostOrIp = 'mock.invalid'; User = 'fixture'; NoPause = $true
        KeyPath = $PSCommandPath; KnownHostsPath = $PSCommandPath
    }
    if ($Name -like '*profile') { $params.ProfilesPath = $profiles }
    if ($Name -notlike '*/get-*') { $params.Confirm = $false }
    $params += $Options
    $global:LASTEXITCODE = 0
    $output = & (Join-Path $pi "$Name.ps1") @params *>&1
    $report = $output -join [Environment]::NewLine
    if ($fixture.Leak -or $report -match 'CANARY') { throw 'Raw configuration in report' }
    if ($LASTEXITCODE -ne $ExitCode) { throw "Unexpected exit status $LASTEXITCODE" }
    return $report
}
function Case([string]$Name, [scriptblock]$Test) {
    $env:DISCORD_BOT_TOKEN = 'ambient-CANARY'
    $fixture.File = $original
    $fixture.Failure = 'ok'
    $fixture.Stage = $null
    $fixture.LocalTemp = $null
    $fixture.Leak = $fixture.Prompted = $false
    $fixture.Prepares = $fixture.Applies = $fixture.Cleanups = $fixture.Removed = $fixture.Stops = 0
    $fixture.Uploads = $fixture.Restarts = $fixture.Reads = 0
    $fixture.RunningChannel = '333'
    try {
        & $Test
        if ($fixture.LocalTemp -and [IO.File]::Exists($fixture.LocalTemp)) { throw 'Local credential copy remains' }
        if ($fixture.Failure -notlike '*cleanup-fail' -and ($fixture.Stage -or $fixture.Removed -ne $fixture.Uploads)) {
            throw 'Remote staging leaked'
        }
        Write-Host "PASS $Name"
    } catch {
        $script:failed++
        Write-Host "FAIL $Name (line $($_.InvocationInfo.ScriptLineNumber))"
    }
}
function Save-Profile($Map) {
    $profile = @{ temporary = @{
        AdminRoleId = '112'; GuildId = '223'; ChannelId = '334'
        PetHiscoresChannelId = '0'; RankRoleIds = @{}
    }; real = @{
        AdminRoleId = '111'; GuildId = '222'; ChannelId = '333'
        PetHiscoresChannelId = '0'; RankRoleIds = $Map
    } }
    [IO.File]::WriteAllText($profiles, ($profile | ConvertTo-Json -Depth 5))
}
function Assert-Rejected([hashtable]$Options) {
    $report = Invoke-Entry $set $Options 1
    if ($report -notmatch 'FAIL:' -or $fixture.Uploads -or $fixture.Restarts) { throw 'Staged invalid settings' }
}
$get = 'discord/get-pi-discord-profile'
$set = 'discord/set-pi-discord-config'
$switchProfile = 'discord/set-pi-discord-profile'
try {
    Save-Profile @{ Commander = '777' }
    Case 'file match does not attest to running settings' {
        $report = Invoke-Entry $get
        if ($report -notmatch 'Configured profile: real' -or $report -notmatch 'Running profile: not verified' -or
            $fixture.Restarts -or $fixture.Uploads) { throw 'Misleading file check' }
    }
    foreach ($change in 'Enabled=false', 'RankRoleIds__Commander=778', 'Token=CHANGE_ME', 'ChannelId=334') {
        Case "file mismatch $change" {
            $key = $change.Split('=')[0]
            $fixture.File = @($original -notmatch "^DiscordBot__$key=") + "DiscordBot__$change"
            if ((Invoke-Entry $get) -notmatch 'profile: custom') { throw 'False match' }
        }
    }
    Case 'disabled bot does not require IDs' {
        $fixture.File = @('DiscordBot__Enabled=false')
        $report = Invoke-Entry $get
        if ($report -notmatch 'Enabled in file: False' -or $report -notmatch 'Running profile: not verified' -or
            $report -match 'Configured profile: (temporary|real)' -or $fixture.Uploads -or $fixture.Restarts) {
            throw 'Invalid disabled-bot diagnostic'
        }
    }
    Case 'inactive settings never echo invalid IDs or require role binding' {
        $fixture.File = @('DiscordBot__Enabled=false', 'DiscordBot__ChannelId=bad-CANARY', 'DiscordBot__GuildId__child=inactive-CANARY', 'DiscordBot__RankRoleIds__Old=invalid')
        if ((Invoke-Entry $get) -notmatch 'Enabled in file: False') { throw 'Inactive fields rejected' }
    }
    Case 'production channel-only file omits optional IDs' {
        $fixture.File = @('DiscordBot__Enabled=true', 'DiscordBot__ChannelId=333', 'DiscordBot__Token=existing-CANARY')
        $report = Invoke-Entry $get
        if ($report -notmatch 'Enabled in file: True' -or $report -notmatch 'Configured profile: custom' -or
            $report -notmatch 'ChannelId: 333' -or $report -notmatch 'GuildId: not set in file' -or
            $report -notmatch 'Running profile: not verified' -or $fixture.Uploads -or $fixture.Restarts) {
            throw 'Invalid channel-only diagnostic'
        }
    }
    foreach ($id in 'GuildId', 'AdminRoleId', 'PetHiscoresChannelId', 'ChannelId') {
        Case "enabled nested $id is not a scalar or an omitted ID" {
            $fixture.File = @('DiscordBot__Enabled=true', 'DiscordBot__Token=existing-CANARY', 'DiscordBot__ChannelId=333',
                "DiscordBot__${id}__child=invalid-CANARY")
            $report = Invoke-Entry $get @{} 1
            if ($report -notmatch 'FAIL:' -or $report -match 'Configured profile:' -or $fixture.Uploads -or $fixture.Restarts) {
                throw 'Malformed ID structure accepted'
            }
        }
    }
    foreach ($bad in 'ChannelId=0', 'GuildId=invalid-CANARY', 'Enabled=invalid-CANARY') {
        Case "invalid active ID or flag $($bad.Split('=')[0])" {
            $key = $bad.Split('=')[0]
            $fixture.File = @($original -notmatch "^DiscordBot__$key=") + "DiscordBot__$bad"
            if ((Invoke-Entry $get @{} 1) -notmatch 'FAIL:' -or $fixture.Uploads -or $fixture.Restarts) {
                throw 'Malformed active settings reported as valid'
            }
        }
    }
    Case 'stage, reapply unchanged, explicitly activate' {
        $report = Invoke-Entry $set @{ DiscordChannelId = '444'; NoRestart = $true }
        if ($report -notmatch 'not restarted' -or $fixture.RunningChannel -ne '333' -or
            $fixture.File -notcontains 'DiscordBot__ChannelId=444') { throw 'Staging failed' }
        $same = Invoke-Entry $set @{ DiscordChannelId = '444' }
        if ($same -match 'already active|No restart was needed' -or $same -notmatch 'not verified' -or
            $fixture.Restarts -or $fixture.Uploads -ne 1) { throw 'Incorrect no-op' }
        $null = Invoke-Entry control-pi-worker @{ Action = 'restart' }
        if ($fixture.Restarts -ne 1 -or $fixture.RunningChannel -ne '444') { throw 'Activation failed' }
    }
    Case 'ambient token does not silently replace configured token' {
        $null = Invoke-Entry $switchProfile @{ ProfileName = 'real' }
        if ($fixture.Restarts -or $fixture.Uploads -or $fixture.Reads -ne 1) { throw 'Unexpected replacement' }
    }
    Case 'placeholder in original file uses ambient token' {
        $fixture.File = $original -replace 'existing-CANARY','CHANGE_ME'
        $null = Invoke-Entry $switchProfile @{ ProfileName = 'real'; NoRestart = $true }
        if ($fixture.Prompted -or $fixture.File -notcontains 'DiscordBot__Token=ambient-CANARY') {
            throw 'File placeholder shadowed fallback'
        }
    }
    Case 'no configured token uses masked prompt' {
        $fixture.File = $original -replace 'existing-CANARY','CHANGE_ME'
        $env:DISCORD_BOT_TOKEN = ''
        $null = Invoke-Entry $set @{ NoRestart = $true }
        if (-not $fixture.Prompted -or $fixture.File -notcontains 'DiscordBot__Token=masked-CANARY') {
            throw 'No secure prompt'
        }
    }
    Case 'explicit blank token must not silently fall back' {
        $null = Invoke-Entry $switchProfile @{ ProfileName = 'real'; DiscordToken = ' ' } 1
        if ($fixture.Uploads -or $fixture.Prompted) { throw 'Bad explicit token accepted' }
    }
    foreach ($fault in 'denied', 'wrong-owner', 'wrong-mode') {
        Case "private staging refused ($fault)" {
            $fixture.Failure = $fault
            $report = Invoke-Entry $set @{ DiscordChannelId = '444' } 1
            if ($fixture.Prepares -ne 1 -or $fixture.Uploads -or $fixture.Applies -or $report -notmatch 'private staging') {
                throw 'Private staging not enforced'
            }
        }
    }
    foreach ($fault in 'scp-fail','scp-throw','stop-fail','install-fail','start-fail','inactive','cleanup-fail','scp-fail-cleanup-fail') {
        Case "staging failure ($fault)" {
            $fixture.Failure = $fault
            $report = Invoke-Entry $set @{ DiscordChannelId = '444' } 1
            if ($report -notmatch 'FAIL:' -or $report -match 'OK: Discord configuration updated' -or
                $fixture.Uploads -ne 1 -or $fixture.Cleanups -ne 1) { throw 'Failure or cleanup not propagated' }
            if ($fault -like 'scp-*' -and ($fixture.Applies -or $report -notmatch 'upload')) { throw 'Partial transfer applied' }
            if ($fault -like '*cleanup-fail' -and $report -notmatch 'cleanup') { throw 'Cleanup warning missing' }
            if ($fault -eq 'stop-fail' -and $report -notmatch 'stop') { throw 'Missing stop failure' }
            if ($fault -eq 'install-fail' -and $report -notmatch 'install') { throw 'Missing install failure' }
            if ($fault -in 'stop-fail','install-fail' -and
                ($fixture.Restarts -or $fixture.File -contains 'DiscordBot__ChannelId=444')) { throw 'Continued after failed stop or install' }
            if ($fault -in 'inactive','cleanup-fail' -and $fixture.RunningChannel -ne '444') { throw 'Unexpected restart' }
        }
    }
    Case 'explicit case-sensitive token rotation preserves unrelated keys' {
        $fixture.File += 'DiscordBot__FutureOption=keep'
        $null = Invoke-Entry $set @{ DiscordToken = 'EXISTING-CANARY'; NoRestart = $true }
        if ($fixture.Uploads -ne 1 -or $fixture.File -cnotcontains 'DiscordBot__Token=EXISTING-CANARY' -or
            $fixture.File -notcontains 'DiscordBot__FutureOption=keep' -or $fixture.File -notcontains 'Other__Setting=preserved') {
            throw 'Unexpected file changes'
        }
    }
    Case 'empty map explicitly clears ranks' {
        Save-Profile @{}
        $null = Invoke-Entry $switchProfile @{ ProfileName = 'real'; NoRestart = $true }
        if ($fixture.Uploads -ne 1 -or ($fixture.File -match 'RankRoleIds') -or
            (Invoke-Entry $get) -notmatch 'profile: real') { throw 'Empty map handling failed' }
    }
    Case 'valid role update and disabled pet channel' {
        $null = Invoke-Entry $set @{ DiscordRankRoleIds = @('Brassican=101','Commander=102') }
        if ($fixture.Restarts -ne 1 -or $fixture.Uploads -ne 1 -or
            $fixture.File -notcontains 'DiscordBot__RankRoleIds__Brassican=101' -or
            $fixture.File -notcontains 'DiscordBot__RankRoleIds__Commander=102' -or
            $fixture.File -notcontains 'DiscordBot__PetHiscoresChannelId=0') { throw 'Valid map rejected' }
    }
    Case 'all ranks from the versioned profile example' {
        $example = Join-Path $pi '../../../deploy/env/discord-profiles.example.json'
        $map = (Get-Content -LiteralPath $example -Raw | ConvertFrom-Json).real.RankRoleIds
        $roles = @()
        foreach ($rank in $map.PSObject.Properties.Name) {
            $roles += "$rank=$($roles.Count + 100)"
        }
        $null = Invoke-Entry $set @{ DiscordRankRoleIds = $roles; NoRestart = $true }
        if ($fixture.Uploads -ne 1 -or @($fixture.File -match 'RankRoleIds').Count -ne $roles.Count) {
            throw 'Profile example no longer matches validator'
        }
    }
    Case 'duplicate in file' {
        $fixture.File += 'DiscordBot__Enabled=false'
        Assert-Rejected @{ DiscordChannelId = '555' }
    }
    Case 'multi-line token cannot inject an assignment' {
        Assert-Rejected @{ DiscordToken = "CANARY" + [char]10 + "DiscordBot__Enabled=false" }
    }
    Case 'old rank not recognized' { Assert-Rejected @{ DiscordRankRoleIds = 'Officer=100' } }
    Case 'zero rank ID' { Assert-Rejected @{ DiscordRankRoleIds = 'General=0' } }
    Case 'same role ID in different notation' { Assert-Rejected @{ DiscordRankRoleIds = 'General=23','Commander=023' } }
    Case 'rank repeated' { Assert-Rejected @{ DiscordRankRoleIds = 'General=23','GENERAL=24' } }
    Case 'overflow' { Assert-Rejected @{ DiscordRankRoleIds = 'General=18446744073709551616' } }
    Case 'ambiguous replacement' { Assert-Rejected @{ DiscordRankRoleIds = 'Captain=11'; ClearDiscordRankRoleIds = $true } }
    Case 'missing value' { Assert-Rejected @{ DiscordRankRoleIds = 'General=' } }
    Case 'invalid retained map cannot be staged' {
        $fixture.File += 'DiscordBot__RankRoleIds__Captain=777'
        Assert-Rejected @{ DiscordChannelId = '555' }
    }
    Case 'invalid retained map can be replaced' {
        $fixture.File += 'DiscordBot__RankRoleIds__Captain=777'
        $null = Invoke-Entry $set @{ DiscordRankRoleIds = 'Commander=778' }
        if ($fixture.File -contains 'DiscordBot__RankRoleIds__Captain=777') { throw 'Old map retained' }
    }
    Case 'zero bot channel' { Assert-Rejected @{ DiscordChannelId = '0' } }
    Case 'placeholder token' { Assert-Rejected @{ DiscordToken = 'CHANGE_ME' } }
    Case 'failure does not print raw value' { Assert-Rejected @{ DiscordChannelId = 'bad-CANARY' } }
    Case 'profile with a blank role is not a request to clear' {
        Save-Profile @{ Commander = '' }
        $null = Invoke-Entry $switchProfile @{ ProfileName = 'real' } 1
        if ($fixture.Uploads) { throw 'Malformed profile was staged' }
    }
} finally {
    [IO.File]::Delete($profiles)
    [IO.File]::Delete($payload)
}
if ($failed) { throw "$failed staging regressions failed" }
