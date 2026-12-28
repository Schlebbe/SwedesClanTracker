[CmdletBinding()]
param(
    [string]$HostOrIp = $env:PI_HOST_OR_IP,
    [string]$User = $(if ($env:PI_USER) { $env:PI_USER } else { "sebastian" }),
    [string]$KeyPath = $(if ($env:PI_SSH_KEY_PATH) { $env:PI_SSH_KEY_PATH } else { $codexKey = Join-Path $HOME ".codex\keys\swedesclantracker-pi\.codex_pi_ed25519"; if (Test-Path -LiteralPath $codexKey) { $codexKey } else { Join-Path $HOME ".ssh\id_ed25519" } }),
    [string]$KnownHostsPath = $(if ($env:PI_SSH_KNOWN_HOSTS_PATH) { $env:PI_SSH_KNOWN_HOSTS_PATH } else { $codexKnownHosts = Join-Path $HOME ".codex\keys\swedesclantracker-pi\.codex_known_hosts"; if (Test-Path -LiteralPath $codexKnownHosts) { $codexKnownHosts } else { Join-Path $HOME ".ssh\known_hosts" } }),
    [switch]$NoPause
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "pi-common.ps1")

try {
    $HostOrIp = Resolve-PiHost -HostOrIp $HostOrIp
    $User = Resolve-PiUser -User $User
    $KeyPath = Resolve-PathWithPrompt -PathValue $KeyPath -PromptLabel "SSH private key path"
    $KnownHostsPath = Resolve-PathWithPrompt -PathValue $KnownHostsPath -PromptLabel "SSH known_hosts path"

    # Check assignment names on the Pi. No file contents, even unknown names
    # or comments, should travel back over SSH.
    $keys = @(
        'ConnectionStrings__DefaultConnection'
        'Auth__Username'
        'Auth__Password'
        'TempleOsrs__ApiKey'
        'WiseOldMan__VerificationCode'
        'DiscordBot__Enabled'
        'DiscordBot__Token'
        'DiscordBot__GuildId'
        'DiscordBot__ChannelId'
        'DiscordBot__AdminRoleId'
        'DiscordBot__PetHiscoresChannelId'
        'DiscordBot__WomListRoleId'
    )
    $probe = @'
BEGIN {
    FS = "="
    n = split(keys, labels, ",")
    for (i = 1; i <= n; i++) allowed[tolower(labels[i])] = i
}
NF > 1 {
    name = tolower($1)
    gsub(/^[ \t]+|[ \t]+$/, "", name)
    if (name in allowed) seen[FILENAME, allowed[name]] = 1
}
END {
    for (f = 1; f <= 2; f++) {
        printf "%s:", (f == 1 ? "api" : "worker")
        for (i = 1; i <= n; i++) printf "%d", seen[ARGV[f], i]
        print ""
    }
}
'@
    $payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($probe.Replace("`r`n", "`n")))
    $remoteCommand = "printf '%s' '$payload' | base64 -d | sudo -n awk -v keys=$($keys -join ',') -f - /etc/swedesclantracker/api.env /etc/swedesclantracker/worker.env"
    $result = Invoke-Ssh -HostOrIp $HostOrIp -User $User -KeyPath $KeyPath -KnownHostsPath $KnownHostsPath -RemoteCommand $remoteCommand

    # Invoke-Ssh merges stderr into stdout. Reject ErrorRecords before regex coercion.
    $lines = @($result.Output)
    if ($result.ExitCode -ne 0 -or $lines.Count -ne 2 -or
        $lines[0] -isnot [string] -or $lines[1] -isnot [string] -or
        $lines[0] -cnotmatch "^api:[01]{$($keys.Count)}$" -or
        $lines[1] -cnotmatch "^worker:[01]{$($keys.Count)}$") {
        throw 'Invalid presence response.'
    }

    foreach ($line in $lines) {
        $service, $bits = $line -split ':'
        Write-Host "### $service.env"
        for ($i = 0; $i -lt $keys.Count; $i++) {
            $status = if ($bits[$i] -eq '1') { 'present' } else { 'missing' }
            Write-Host "$($keys[$i])=$status"
        }
    }
    Write-OpResult -Success $true -Step 'Pi env key check' -Details 'Presence only. Values and running service settings were not verified.'
    Pause-IfRequested -NoPause:$NoPause
}
catch {
    # SSH errors can include arbitrary remote text. Never echo the exception.
    Write-OpResult -Success $false -Step 'Pi env key check failed' -NextStep 'Check SSH, sudo access, awk and both file paths.'
    Pause-IfRequested -NoPause:$NoPause
    exit 1
}
