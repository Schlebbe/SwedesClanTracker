[CmdletBinding()]
param(
    [string]$ProfilesPath = $(Join-Path (Join-Path $PSScriptRoot "..\..\..\..\deploy\env") "discord-profiles.json"),
    [string]$HostOrIp = $env:PI_HOST_OR_IP,
    [string]$User = $(if ($env:PI_USER) { $env:PI_USER } else { "sebastian" }),
    [string]$KeyPath = $(if ($env:PI_SSH_KEY_PATH) { $env:PI_SSH_KEY_PATH } else { $codexKey = Join-Path $HOME ".codex\keys\swedesclantracker-pi\.codex_pi_ed25519"; if (Test-Path -LiteralPath $codexKey) { $codexKey } else { Join-Path $HOME ".ssh\id_ed25519" } }),
    [string]$KnownHostsPath = $(if ($env:PI_SSH_KNOWN_HOSTS_PATH) { $env:PI_SSH_KNOWN_HOSTS_PATH } else { $codexKnownHosts = Join-Path $HOME ".codex\keys\swedesclantracker-pi\.codex_known_hosts"; if (Test-Path -LiteralPath $codexKnownHosts) { $codexKnownHosts } else { Join-Path $HOME ".ssh\known_hosts" } }),
    [switch]$NoPause
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "..\pi-common.ps1")
. (Join-Path $PSScriptRoot "discord-profile-common.ps1")

try {
    $HostOrIp = Resolve-PiHost -HostOrIp $HostOrIp
    $User = Resolve-PiUser -User $User
    $KeyPath = Resolve-PathWithPrompt -PathValue $KeyPath -PromptLabel "SSH private key path"
    $KnownHostsPath = Resolve-PathWithPrompt -PathValue $KnownHostsPath -PromptLabel "SSH known_hosts path"

    $readEnv = Invoke-Ssh -HostOrIp $HostOrIp -User $User -KeyPath $KeyPath -KnownHostsPath $KnownHostsPath -RemoteCommand "sudo -n cat /etc/swedesclantracker/worker.env"
    if ($readEnv.ExitCode -ne 0) {
        throw "Failed to read /etc/swedesclantracker/worker.env"
    }

    $map = Get-DiscordWorkerSettings -Lines $readEnv.Output
    $enabled = $false
    if ($map.ContainsKey('DiscordBot__Enabled') -and -not [bool]::TryParse($map['DiscordBot__Enabled'], [ref]$enabled)) {
        throw 'Enabled must be true or false.'
    }
    # The Worker does not bind inactive IDs, credentials or rank mappings.
    if (-not $enabled) {
        Write-Host "OK: Discord settings in worker.env"
        Write-Host "Configured profile: custom (disabled)"
        Write-Host "Running profile: not verified"
        Write-Host "Enabled in file: False"
        Pause-IfRequested -NoPause:$NoPause
        return
    }
    $tokenSet = Test-DiscordTokenConfigured $map["DiscordBot__Token"]
    $roleMap = Convert-RankRoleEntries -Entries @(Get-WorkerRankEntries $map)
    $ids = @("AdminRoleId", "GuildId", "ChannelId", "PetHiscoresChannelId")
    foreach ($id in $ids) {
        # A section with children is invalid even when its scalar ID is optional.
        if ($map.Keys -match "^DiscordBot__${id}(?:__|:)") {
            throw 'Discord ID settings must be scalar values.'
        }
        # Production supports channel-only posting. Absent is not an explicit
        # zero in worker.env, and cannot prove a named profile matches.
        if ($id -ne "ChannelId" -and -not $map.ContainsKey("DiscordBot__$id")) { continue }
        Assert-DiscordId -Name $id -Value $map["DiscordBot__$id"] -NonZero:($id -eq "ChannelId")
    }

    if (-not (Test-Path -LiteralPath $ProfilesPath)) {
        throw "Missing profiles file: $ProfilesPath"
    }
    $profiles = Get-Content -LiteralPath $ProfilesPath -Raw | ConvertFrom-Json
    $matchedProfile = "custom"
    foreach ($name in @("temporary", "real")) {
        $property = $profiles.PSObject.Properties[$name]
        if (-not $tokenSet -or $null -eq $property) { continue }
        $candidate = $property.Value
        # A profile with no rank map leaves it unchanged, not necessarily empty.
        if ($null -eq $candidate -or $null -eq $candidate.PSObject.Properties['RankRoleIds']) { continue }
        if ($ids | Where-Object {
            -not $map.ContainsKey("DiscordBot__$_") -or $null -eq $candidate.PSObject.Properties[$_] -or
                [string]$candidate.$_ -ne $map["DiscordBot__$_"]
        }) { continue }
        try {
            $roles = Convert-RankRoleEntries -Entries @(Get-ProfileRankEntries $candidate)
        } catch {
            # Profiles not yet filled in may still contain placeholders.
            continue
        }
        if ($roles.Count -ne $roleMap.Count -or
            ($roles.Keys | Where-Object { $roles[$_] -ne $roleMap[$_] })) { continue }
        if ($matchedProfile -ne "custom") {
            $matchedProfile = "ambiguous"
            break
        }
        $matchedProfile = $name
    }

    Write-Host "OK: Discord settings in worker.env"
    Write-Host "Configured profile: $matchedProfile"
    Write-Host "Running profile: not verified"
    Write-Host "Enabled in file: $enabled"
    foreach ($id in $ids) {
        $value = if ($map.ContainsKey("DiscordBot__$id")) { $map["DiscordBot__$id"] } else { 'not set in file' }
        Write-Host ("${id}: " + $value)
    }
    Write-Host "Rank mappings: $($roleMap.Count)"
    Write-Host "TokenSet: $tokenSet (presence only, not validated)"
    Pause-IfRequested -NoPause:$NoPause
}
catch {
    Write-Host "FAIL: Discord profile check failed"
    Write-Host "Details: $($_.Exception.Message)"
    Write-Host "Next: Verify SSH/sudo and profiles file path, then retry."
    Pause-IfRequested -NoPause:$NoPause
    exit 1
}
