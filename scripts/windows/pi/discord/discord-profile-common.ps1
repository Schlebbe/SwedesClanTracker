# Helpers for the file format managed by the Discord setup scripts.
function Get-DiscordWorkerSettings {
    param([string[]]$Lines)
    $map = @{}
    foreach ($line in $Lines) {
        if ($line -notmatch '^\s*DiscordBot__') { continue }
        if ($line -notmatch '^\s*(DiscordBot__[^=\s]+)\s*=(.*)$' -or
            $map.ContainsKey($Matches[1]) -or $Matches[1] -eq 'DiscordBot__RankRoleIds') {
            throw "Malformed or duplicate Discord assignment in worker.env."
        }
        $map[$Matches[1]] = $Matches[2]
    }
    return $map
}

function Test-DiscordTokenConfigured {
    param([string]$Token)
    return -not [string]::IsNullOrWhiteSpace($Token) -and $Token.Trim() -ne 'CHANGE_ME' -and $Token -notmatch '[\r\n\x00]'
}

function Assert-DiscordId {
    param([string]$Name, [string]$Value, [switch]$NonZero)
    $parsed = [UInt64]0
    if ($Value -notmatch '\A[0-9]+\z' -or -not [UInt64]::TryParse($Value, [ref]$parsed) -or ($NonZero -and $parsed -eq 0)) {
        throw "$Name is missing or invalid."
    }
}

function Get-ProfileRankEntries {
    param($Profile)
    if ($Profile.RankRoleIds -isnot [PSCustomObject]) {
        throw "RankRoleIds must be an object. Use {} to clear the map or omit to preserve it."
    }
    foreach ($property in $Profile.RankRoleIds.PSObject.Properties) {
        if ([string]::IsNullOrWhiteSpace([string]$property.Value)) {
            throw "RankRoleIds contains a missing value."
        }
        "$($property.Name)=$($property.Value)"
    }
}

function Get-WorkerRankEntries {
    param([hashtable]$Settings)
    foreach ($key in $Settings.Keys) {
        if ($key -match '^DiscordBot__RankRoleIds__(.*)$') { "$($Matches[1])=$($Settings[$key])" }
    }
}

function Convert-RankRoleEntries {
    param([string[]]$Entries)
    # Mirror RankRules.AssignableClanRanks used by the Worker, not WOM aliases.
    $ranks = 'Brassican','Commander','Lieutenant','Captain','General','Colonel','Brigadier','Admiral','Marshal','Beast'
    $result = [ordered]@{}
    foreach ($entry in $Entries) {
        $parts = $entry.Split("=", 2)
        $rank = $parts[0].Trim()
        if ($parts.Count -ne 2 -or $rank -notin $ranks -or $result.Contains($rank)) {
            throw "Use each recognized rank at most once as Rank=RoleId."
        }
        $id = $parts[1].Trim()
        Assert-DiscordId -Name "Rank role ID" -Value $id -NonZero
        $normalized = ([UInt64]$id).ToString()
        if ($result.Values -contains $normalized) { throw "Rank role IDs must be unique." }
        $result[$rank] = $normalized
    }
    return $result
}
