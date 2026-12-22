[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string]$RepoRoot = "",
    [string]$PublishRoot = "",
    [string]$Configuration = "Release",
    [string]$ApiServiceName = "SwedesClanTracker-Api",
    [string]$WorkerServiceName = "SwedesClanTracker-Worker",
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")

try {
    Assert-ServiceTargets -Api $ApiServiceName -Worker $WorkerServiceName -RequireAdmin:(-not $WhatIfPreference)

    if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
        $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
    }
    if ([string]::IsNullOrWhiteSpace($PublishRoot)) {
        $PublishRoot = Join-Path $RepoRoot "deploy"
    }

    if (-not $PSCmdlet.ShouldProcess("$ApiServiceName, $WorkerServiceName", "Stop services, publish, and start services")) {
        Write-OpResult -Success $true -Step "Service update canceled" -Details "No local service changes were made." -NextStep "Rerun and confirm when ready."
        exit 0
    }

    Stop-Service -Name $ApiServiceName, $WorkerServiceName -ErrorAction Stop
    Write-OpResult -Success $true -Step "Windows services stopped" -Details "$ApiServiceName and $WorkerServiceName"

    $publishScript = Join-Path $PSScriptRoot "publish-release.ps1"
    & $publishScript -Configuration $Configuration -RepoRoot $RepoRoot -OutputRoot $PublishRoot -NoPause
    if ($LASTEXITCODE -ne 0) {
        throw "Publish step failed."
    }

    Start-Service -Name $ApiServiceName, $WorkerServiceName -ErrorAction Stop
    $serviceStates = Get-Service -Name $ApiServiceName, $WorkerServiceName | Select-Object Name, Status
    $details = ($serviceStates | ForEach-Object { "$($_.Name)=$($_.Status)" }) -join ", "
    if (@($serviceStates).Count -ne 2 -or @($serviceStates | Where-Object { $_.Status -ne 'Running' }).Count) {
        throw "Expected both services to be running after update. $details"
    }
    Write-OpResult -Success $true -Step "Windows service update completed" -Details $details -NextStep "Run check-services.ps1 for API probe and final verification."
    Pause-IfRequested -NoPause:$NoPause
}
catch {
    Write-OpResult -Success $false -Step "Windows service update failed" -Details $_.Exception.Message -NextStep "Inspect service state, fix the issue, and rerun update-services.ps1."
    Pause-IfRequested -NoPause:$NoPause
    exit 1
}
