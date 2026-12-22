[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string]$ApiServiceName = "SwedesClanTracker-Api",
    [string]$WorkerServiceName = "SwedesClanTracker-Worker",
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")

function Remove-ServiceIfExists {
    param([Parameter(Mandatory = $true)][string]$Name)

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $service) {
        Write-Host "Service not found, skipping: $Name"
        return
    }

    if ($service.Status -eq 'Running') {
        Stop-Service -Name $Name -Force
    }

    Invoke-Sc -Arguments @("delete", $Name)
    Write-Host "Removed service: $Name"
}

try {
    Assert-ServiceTargets -Api $ApiServiceName -Worker $WorkerServiceName -RequireAdmin:(-not $WhatIfPreference)

    if (-not $PSCmdlet.ShouldProcess("$ApiServiceName, $WorkerServiceName", "Uninstall Windows services")) {
        Write-OpResult -Success $true -Step "Service uninstall canceled" -Details "No local service changes were made." -NextStep "Rerun and confirm when ready."
        exit 0
    }

    Remove-ServiceIfExists -Name $ApiServiceName
    Remove-ServiceIfExists -Name $WorkerServiceName
    Write-OpResult -Success $true -Step "Windows service uninstall completed" -Details "ApiService=$ApiServiceName, WorkerService=$WorkerServiceName" -NextStep "Run check-services.ps1 to confirm they are removed."
    Pause-IfRequested -NoPause:$NoPause
}
catch {
    Write-OpResult -Success $false -Step "Windows service uninstall failed" -Details $_.Exception.Message -NextStep "Resolve the issue and rerun uninstall-services.ps1."
    Pause-IfRequested -NoPause:$NoPause
    exit 1
}
