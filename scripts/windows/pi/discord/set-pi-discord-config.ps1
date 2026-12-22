[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string]$HostOrIp = $env:PI_HOST_OR_IP,
    [string]$User = $(if ($env:PI_USER) { $env:PI_USER } else { "sebastian" }),
    [string]$KeyPath = $(if ($env:PI_SSH_KEY_PATH) { $env:PI_SSH_KEY_PATH } else { $codexKey = Join-Path $HOME ".codex\keys\swedesclantracker-pi\.codex_pi_ed25519"; if (Test-Path -LiteralPath $codexKey) { $codexKey } else { Join-Path $HOME ".ssh\id_ed25519" } }),
    [string]$KnownHostsPath = $(if ($env:PI_SSH_KNOWN_HOSTS_PATH) { $env:PI_SSH_KNOWN_HOSTS_PATH } else { $codexKnownHosts = Join-Path $HOME ".codex\keys\swedesclantracker-pi\.codex_known_hosts"; if (Test-Path -LiteralPath $codexKnownHosts) { $codexKnownHosts } else { Join-Path $HOME ".ssh\known_hosts" } }),
    [string]$DiscordToken,
    [string]$DiscordAdminRoleId,
    [string]$DiscordGuildId,
    [string]$DiscordChannelId,
    [string]$DiscordPetHiscoresChannelId,
    [string[]]$DiscordRankRoleIds = @(),
    [switch]$ClearDiscordRankRoleIds,
    [switch]$NoPause,
    [switch]$NoRestart
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "..\pi-common.ps1")
. (Join-Path $PSScriptRoot "discord-profile-common.ps1")

try {
    $HostOrIp = Resolve-PiHost -HostOrIp $HostOrIp
    $User = Resolve-PiUser -User $User
    $KeyPath = Resolve-PathWithPrompt -PathValue $KeyPath -PromptLabel "SSH private key path"
    $KnownHostsPath = Resolve-PathWithPrompt -PathValue $KnownHostsPath -PromptLabel "SSH known_hosts path"

    $target = "/etc/swedesclantracker/worker.env on $User@$HostOrIp"
    $changeDescription = if ($NoRestart) { "Update DiscordBot configuration without restarting worker" } else { "Restart worker only if DiscordBot configuration changes" }
    if (-not $PSCmdlet.ShouldProcess($target, $changeDescription)) {
        Write-OpResult -Success $true -Step "Discord config update canceled" -Details "No changes made." -NextStep "Run again and confirm to apply new Discord values."
        Pause-IfRequested -NoPause:$NoPause
        exit 0
    }

    $connection = @{ HostOrIp = $HostOrIp; User = $User; KeyPath = $KeyPath; KnownHostsPath = $KnownHostsPath }
    try {
        $readEnv = Invoke-Ssh @connection -RemoteCommand "sudo -n cat /etc/swedesclantracker/worker.env"
        if ($readEnv.ExitCode -ne 0) { throw "Read failed." }
    } catch {
        throw "Failed to read /etc/swedesclantracker/worker.env"
    }

    $existingLines = @($readEnv.Output | ForEach-Object { "$_" })
    $existingMap = Get-DiscordWorkerSettings -Lines $existingLines

    $existingToken = if ($existingMap.ContainsKey("DiscordBot__Token")) { "$($existingMap["DiscordBot__Token"])" } else { "" }
    $existingAdminRole = if ($existingMap.ContainsKey("DiscordBot__AdminRoleId")) { "$($existingMap["DiscordBot__AdminRoleId"])" } else { "" }
    $existingGuild = if ($existingMap.ContainsKey("DiscordBot__GuildId")) { "$($existingMap["DiscordBot__GuildId"])" } else { "" }
    $existingChannel = if ($existingMap.ContainsKey("DiscordBot__ChannelId")) { "$($existingMap["DiscordBot__ChannelId"])" } else { "" }
    $existingPetHiscores = if ($existingMap.ContainsKey("DiscordBot__PetHiscoresChannelId")) { "$($existingMap["DiscordBot__PetHiscoresChannelId"])" } else { "" }

    if (-not $PSBoundParameters.ContainsKey("DiscordToken")) {
        if (Test-DiscordTokenConfigured $existingToken) {
            $DiscordToken = $existingToken
        }
        elseif (Test-DiscordTokenConfigured $env:DISCORD_BOT_TOKEN) {
            $DiscordToken = $env:DISCORD_BOT_TOKEN
        }
        else {
            $secret = Read-Host -Prompt "DiscordBot token" -AsSecureString
            try {
                $DiscordToken = [System.Net.NetworkCredential]::new('', $secret).Password
            } finally {
                $secret.Dispose()
            }
        }
    }
    # Explicit invalid input must fail, not silently select a different token.
    if (-not (Test-DiscordTokenConfigured $DiscordToken)) {
        throw "Set a non-placeholder Discord bot token on one line."
    }
    $DiscordToken = $DiscordToken.Trim()

    $DiscordAdminRoleId = if ([string]::IsNullOrWhiteSpace($DiscordAdminRoleId)) {
        if (-not [string]::IsNullOrWhiteSpace($existingAdminRole)) { $existingAdminRole.Trim() } else { Prompt-UInt64 -Label "DiscordBot admin role ID" }
    } else { $DiscordAdminRoleId.Trim() }
    $DiscordGuildId = if ([string]::IsNullOrWhiteSpace($DiscordGuildId)) {
        if (-not [string]::IsNullOrWhiteSpace($existingGuild)) { $existingGuild.Trim() } else { Prompt-UInt64 -Label "DiscordBot guild ID" }
    } else { $DiscordGuildId.Trim() }
    $DiscordChannelId = if ([string]::IsNullOrWhiteSpace($DiscordChannelId)) {
        if (-not [string]::IsNullOrWhiteSpace($existingChannel)) { $existingChannel.Trim() } else { Prompt-UInt64 -Label "DiscordBot channel ID" }
    } else { $DiscordChannelId.Trim() }
    $DiscordPetHiscoresChannelId = if ([string]::IsNullOrWhiteSpace($DiscordPetHiscoresChannelId)) {
        if (-not [string]::IsNullOrWhiteSpace($existingPetHiscores)) { $existingPetHiscores.Trim() } else { Prompt-UInt64 -Label "DiscordBot pet hiscores channel ID" }
    } else { $DiscordPetHiscoresChannelId.Trim() }

    Assert-DiscordId -Name "DiscordBot admin role ID" -Value $DiscordAdminRoleId
    Assert-DiscordId -Name "DiscordBot guild ID" -Value $DiscordGuildId
    Assert-DiscordId -Name "DiscordBot channel ID" -Value $DiscordChannelId -NonZero
    Assert-DiscordId -Name "DiscordBot pet hiscores channel ID" -Value $DiscordPetHiscoresChannelId
    if ($ClearDiscordRankRoleIds -and $DiscordRankRoleIds.Count) {
        throw "Choose either replacement rank roles or explicit clearing."
    }
    $hasRequestedRankRoleIds = $PSBoundParameters.ContainsKey("DiscordRankRoleIds") -or $ClearDiscordRankRoleIds
    if (-not $hasRequestedRankRoleIds) {
        # Existing mappings also go into a new env file. Validate before staging.
        $DiscordRankRoleIds = @(Get-WorkerRankEntries $existingMap)
    }
    $requestedRankRoleIds = Convert-RankRoleEntries -Entries $DiscordRankRoleIds

    $isUnchanged = @(
        $existingToken -ceq $DiscordToken
        $existingAdminRole -eq $DiscordAdminRoleId
        $existingGuild -eq $DiscordGuildId
        $existingChannel -eq $DiscordChannelId
        $existingPetHiscores -eq $DiscordPetHiscoresChannelId
        ($existingMap.ContainsKey("DiscordBot__Enabled") -and $existingMap["DiscordBot__Enabled"] -eq "true")
    ) -notcontains $false
    if ($isUnchanged -and $hasRequestedRankRoleIds) {
        foreach ($rank in $requestedRankRoleIds.Keys) {
            $key = "DiscordBot__RankRoleIds__$rank"
            if (-not $existingMap.ContainsKey($key) -or "$($existingMap[$key])" -ne "$($requestedRankRoleIds[$rank])") {
                $isUnchanged = $false
                break
            }
        }
        $existingRankKeys = @($existingMap.Keys | Where-Object { $_ -match '^DiscordBot__RankRoleIds__' })
        if ($existingRankKeys.Count -ne $requestedRankRoleIds.Count) {
            $isUnchanged = $false
        }
    }
    if ($isUnchanged) {
        Write-OpResult -Success $true -Step "Discord configuration unchanged" -Details "The file matches. Worker was not restarted. Running profile: not verified." -NextStep "To load staged settings deliberately, run control-pi-worker.ps1 -Action restart."
        Pause-IfRequested -NoPause:$NoPause
        exit 0
    }

    $updatedLines = @($existingLines | Where-Object {
        $_ -notmatch '^\s*DiscordBot__(Enabled|Token|AdminRoleId|GuildId|ChannelId|PetHiscoresChannelId)\s*=' -and
        (-not $hasRequestedRankRoleIds -or $_ -notmatch '^\s*DiscordBot__RankRoleIds__')
    })
    $updatedLines += "DiscordBot__Enabled=true"
    $updatedLines += "DiscordBot__Token=$DiscordToken"
    $updatedLines += "DiscordBot__AdminRoleId=$DiscordAdminRoleId"
    $updatedLines += "DiscordBot__GuildId=$DiscordGuildId"
    $updatedLines += "DiscordBot__ChannelId=$DiscordChannelId"
    $updatedLines += "DiscordBot__PetHiscoresChannelId=$DiscordPetHiscoresChannelId"
    if ($hasRequestedRankRoleIds) {
        foreach ($rank in $requestedRankRoleIds.Keys) {
            $updatedLines += "DiscordBot__RankRoleIds__$rank=$($requestedRankRoleIds[$rank])"
        }
    }

    # SCP may create a file using the remote account's normal umask. Keep even
    # a partial upload inside a fresh, owner-only directory; never reuse one.
    $stage = "/tmp/sct-worker-env-$([Guid]::NewGuid().ToString('N'))"
    $remoteTemp = "$stage/worker.env"
    $checkPrivate = "test x`$(stat -c '%u:%a' -- '$stage') = x`$(id -u):700"
    $prepare = @"
set -e
umask 077
mkdir -m 0700 -- '$stage'
$checkPrivate || { rmdir -- '$stage'; exit 1; }
"@
    $prepared = $false
    $failure = ""
    $tempFile = $null
    $step = "Could not create private staging directory on the Pi."
    try {
        $result = Invoke-Ssh @connection -RemoteCommand $prepare
        if ($result.ExitCode -ne 0) { throw "Preparation failed." }
        $prepared = $true

        $step = "Could not prepare the local worker.env upload."
        $tempFile = [System.IO.Path]::GetTempFileName()
        [System.IO.File]::WriteAllLines($tempFile, $updatedLines, [Text.UTF8Encoding]::new($false))
        $step = "Failed to upload worker.env to the Pi."
        $copyResult = Invoke-ScpUpload @connection -LocalPath $tempFile -RemotePath $remoteTemp
        if ($copyResult.ExitCode -ne 0) { throw "Copy failed." }

        $step = "Cannot confirm configuration update. Check the Pi file and worker status before retrying."
        $apply = @("set -e", $checkPrivate)
        if (-not $NoRestart) { $apply += "sudo -n systemctl stop swedesclantracker-worker || exit 20" }
        $apply += "sudo -n install -m 0600 '$remoteTemp' /etc/swedesclantracker/worker.env || exit 21"
        if (-not $NoRestart) {
            $apply += "sudo -n systemctl start swedesclantracker-worker || exit 22"
            $apply += "sudo -n systemctl is-active swedesclantracker-worker || exit 23"
        }
        $result = Invoke-Ssh @connection -RemoteCommand ($apply -join "`n")
        if ($result.ExitCode -ne 0) {
            switch ($result.ExitCode) {
                20 { $step = "Failed to stop worker. Configuration was not installed." }
                21 { $step = "Failed to install worker.env. Check the file and worker status." }
                22 { $step = "Configuration installed, but worker start failed." }
                23 { $step = "Configuration installed, but worker is not confirmed active." }
            }
            throw "Apply failed."
        }
    } catch {
        # Never pass through untrusted transport output or credentials.
        $failure = $step
    } finally {
        if ($tempFile) {
            try { [IO.File]::Delete($tempFile) }
            catch { $failure += " Local cleanup failed. Check $tempFile." }
        }
        if ($prepared) {
            # Same unprivileged user as the upload. Also covers partial SCP
            # and failed stop, install, start or service verification.
            try {
                $cleanup = "$checkPrivate && rm -f -- '$remoteTemp' && rmdir -- '$stage'"
                $result = Invoke-Ssh @connection -RemoteCommand $cleanup
                if ($result.ExitCode -ne 0) { throw "Cleanup failed." }
            } catch {
                $failure += " Remote cleanup not confirmed. Check $stage on the Pi."
            }
        }
    }
    if ($failure) { throw $failure.Trim() }

    $rankRoleDetails = if ($hasRequestedRankRoleIds) { ", RankRoleIds=$($requestedRankRoleIds.Count)" } else { "" }
    $sanitized = "GuildId=$DiscordGuildId, ChannelId=$DiscordChannelId, PetHiscoresChannelId=$DiscordPetHiscoresChannelId, AdminRoleId=$DiscordAdminRoleId$rankRoleDetails"
    $nextStep = if ($NoRestart) { "Worker was not restarted. Verify the file, then run control-pi-worker.ps1 -Action restart when ready." } else { "Worker restarted. Discord connectivity is not verified." }
    Write-OpResult -Success $true -Step "Discord configuration updated" -Details $sanitized -NextStep $nextStep
    Pause-IfRequested -NoPause:$NoPause
}
catch {
    Write-OpResult -Success $false -Step "Discord config update failed" -Details $_.Exception.Message -NextStep "Verify the file, staging cleanup and worker state before retrying."
    Pause-IfRequested -NoPause:$NoPause
    exit 1
}
