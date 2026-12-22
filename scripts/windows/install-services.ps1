[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string]$RepoRoot = "",
    [string]$PublishRoot = "",
    [string]$ApiServiceName = "SwedesClanTracker-Api",
    [string]$WorkerServiceName = "SwedesClanTracker-Worker",
    [switch]$PublishFirst,
    [switch]$StartAfterInstall = $true,
    [switch]$UseLocalSystem = $true,
    [System.Management.Automation.PSCredential]$ServiceCredential = [System.Management.Automation.PSCredential]::Empty,
    [string]$ServiceAccount,
    [string]$ServicePassword,
    [string]$ConnectionString,
    [string]$TempleApiKey,
    [string]$WiseOldManVerificationCode,
    [string]$DiscordBotToken,
    [string]$DiscordAdminRoleId,
    [string]$AuthUsername,
    [string]$AuthPassword,
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")

function Set-ServiceRecovery {
    param([Parameter(Mandatory = $true)][string]$Name)
    Invoke-Sc -Arguments @("failure", $Name, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/5000")
    Invoke-Sc -Arguments @("failureflag", $Name, "1")
}

function Read-ServiceEnvironment {
    param([string]$Name)

    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$Name"
    try {
        # Missing Environment is normal on a fresh install. An unreadable key
        # or unexpected value type is not an empty environment.
        $stored = (Get-Item -LiteralPath $regPath -ErrorAction Stop).GetValue("Environment")
        if ($null -ne $stored -and $stored -isnot [string[]]) { throw "Expected REG_MULTI_SZ." }
        return ,$stored
    }
    catch {
        throw "Could not safely read the Environment value for service '$Name'."
    }
}

function Set-ServiceEnvironment {
    param([string]$Name, [hashtable]$Defaults, [hashtable]$Overrides)

    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$Name"
    try {
        # Read again at write time: do not merge against a stale preflight.
        $stored = Read-ServiceEnvironment -Name $Name
        $seen = @{}
        [string[]]$merged = @(
            foreach ($entry in $stored) {
                $key = ($entry -split '=', 2)[0]
                $seen[$key] = $true
                if (-not $Overrides.ContainsKey($key)) { $entry }
            }
            foreach ($key in $Defaults.Keys) {
                if (-not $seen.ContainsKey($key)) { "$key=$($Defaults[$key])" }
            }
            foreach ($key in $Overrides.Keys) { "$key=$($Overrides[$key])" }
        )
        if ($Overrides.Count -eq 0 -and $null -ne $stored -and $merged.Count -eq $stored.Count) { return }
        New-ItemProperty -LiteralPath $regPath -Name Environment -PropertyType MultiString -Value $merged -Force | Out-Null
    }
    catch {
        throw "Could not safely read or update the Environment value for service '$Name'."
    }
}

function Install-Or-UpdateService {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$DisplayName,
        [Parameter(Mandatory = $true)][string]$Description,
        [Parameter(Mandatory = $true)][string]$ExecutablePath,
        [hashtable]$Defaults,
        [hashtable]$EnvironmentVariables,
        [Parameter(Mandatory = $true)][bool]$UseLocalSystem,
        [bool]$SetAccount,
        [PSCredential]$RunAsCredential
    )

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    $binPath = "`"$ExecutablePath`""

    # Keep the quoted image path and any password out of native argument
    # marshalling (Windows PowerShell can strip quotes passed to sc.exe).
    try {
        if ($null -eq $service) {
            $create = @{
                Name = $Name
                DisplayName = $DisplayName
                BinaryPathName = $binPath
                StartupType = 'Automatic'
            }
            if (-not $UseLocalSystem) { $create.Credential = $RunAsCredential }
            New-Service @create -ErrorAction Stop | Out-Null
        }
        else {
            $escapedName = $Name.Replace("'", "\'")
            $target = @(Get-CimInstance -ClassName Win32_Service -Filter "Name='$escapedName'" -ErrorAction Stop)
            if ($target.Count -ne 1 -or $target[0].Name -ne $Name) { throw "Service lookup failed." }
            $change = @{
                DisplayName = $DisplayName
                PathName = $binPath
                StartMode = 'Automatic'
            }
            # Do not supply either account field when the caller omitted it.
            if (-not $UseLocalSystem) {
                $change.StartName = $RunAsCredential.UserName
                $change.StartPassword = $RunAsCredential.GetNetworkCredential().Password
            }
            elseif ($SetAccount) {
                $change.StartName = 'LocalSystem'
                $change.StartPassword = ''
            }
            $result = Invoke-CimMethod -InputObject $target[0] -MethodName Change -ErrorAction Stop -Arguments $change
            if ($result.ReturnValue -ne 0) { throw "Service change failed." }
        }
    }
    catch { throw "Could not configure service '$Name'. Check the image path, service account and local CIM access." }

    Invoke-Sc -Arguments @("config", $Name, "start=", "delayed-auto")
    Invoke-Sc -Arguments @("description", $Name, $Description)
    Set-ServiceRecovery -Name $Name
    Set-ServiceEnvironment -Name $Name -Defaults $Defaults -Overrides $EnvironmentVariables

    if ($StartAfterInstall) {
        try {
            if ((Get-Service -Name $Name).Status -eq 'Running') {
                Restart-Service -Name $Name -Force
            }
            else {
                Start-Service -Name $Name
            }
            if ((Get-Service -Name $Name).Status -ne 'Running') {
                throw "Service '$Name' is not running after startup."
            }
        }
        catch { throw "Service '$Name' failed to start. Check its status and the Service Control Manager log." }
    }
}

try {
    Assert-ServiceTargets -Api $ApiServiceName -Worker $WorkerServiceName -RequireAdmin:(-not $WhatIfPreference)

    if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
        $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
    }
    if ([string]::IsNullOrWhiteSpace($PublishRoot)) {
        $PublishRoot = Join-Path $RepoRoot "deploy"
    }

    if (-not $PSCmdlet.ShouldProcess("$ApiServiceName, $WorkerServiceName", "Install/update Windows services")) {
        Write-OpResult -Success $true -Step "Service install/update canceled" -Details "No local service changes were made." -NextStep "Rerun and confirm when ready."
        exit 0
    }

    $hasServiceCredential = $ServiceCredential -and $ServiceCredential -ne [System.Management.Automation.PSCredential]::Empty
    $hasServiceAccount = -not [string]::IsNullOrWhiteSpace($ServiceAccount)
    $hasServicePassword = -not [string]::IsNullOrWhiteSpace($ServicePassword)

    if ($UseLocalSystem -and ($hasServiceCredential -or $hasServiceAccount -or $hasServicePassword)) {
        throw "-UseLocalSystem cannot be combined with -ServiceCredential, -ServiceAccount, or -ServicePassword."
    }
    if (-not $UseLocalSystem -and -not $hasServiceCredential -and -not $hasServiceAccount) {
        throw "When -UseLocalSystem is disabled, provide either -ServiceCredential or -ServiceAccount."
    }

    if ($hasServiceCredential -and ($hasServiceAccount -or $hasServicePassword)) {
        throw "Provide either -ServiceCredential or -ServiceAccount, not both."
    }
    if (-not $UseLocalSystem) {
        if (-not $hasServiceCredential) {
            if ($hasServicePassword) {
                $ServiceCredential = [PSCredential]::new($ServiceAccount, (ConvertTo-SecureString $ServicePassword -AsPlainText -Force))
            }
            else {
                $ServiceCredential = Get-Credential -UserName $ServiceAccount -Message "Enter the Windows service logon password (not a PIN)."
            }
        }
        if ($null -eq $ServiceCredential -or [string]::IsNullOrWhiteSpace($ServiceCredential.UserName) -or
            $null -eq $ServiceCredential.Password -or $ServiceCredential.Password.Length -eq 0) {
            throw "A Windows service logon account and password are required."
        }
    }

    # Preflight both existing service keys before publishing or changing either service.
    foreach ($name in $ApiServiceName, $WorkerServiceName) {
        if ($null -ne (Get-Service -Name $name -ErrorAction SilentlyContinue)) {
            $null = Read-ServiceEnvironment -Name $name
        }
    }

    if ($PublishFirst) {
        & (Join-Path $PSScriptRoot "publish-release.ps1") -RepoRoot $RepoRoot -OutputRoot $PublishRoot -NoPause
        if ($LASTEXITCODE -ne 0) {
            throw "Publish step failed."
        }
    }

    $apiDir = Join-Path $PublishRoot "api"
    $workerDir = Join-Path $PublishRoot "worker"
    $apiExe = Join-Path $apiDir "SwedesClanTracker.Api.exe"
    $workerExe = Join-Path $workerDir "SwedesClanTracker.Worker.exe"

    if (-not (Test-Path -LiteralPath $apiExe)) {
        throw "API publish output missing: $apiExe. Run publish-release.ps1 first or pass -PublishFirst."
    }
    if (-not (Test-Path -LiteralPath $workerExe)) {
        throw "Worker publish output missing: $workerExe. Run publish-release.ps1 first or pass -PublishFirst."
    }

    $setAccount = $PSBoundParameters.ContainsKey("UseLocalSystem")
    $apiDefaults = @{ ASPNETCORE_ENVIRONMENT = "Production"; ASPNETCORE_URLS = "http://127.0.0.1:5166" }
    $workerDefaults = @{ DOTNET_ENVIRONMENT = "Production" }
    $apiEnv = @{}
    $workerEnv = @{}

    if ($ConnectionString) {
        $apiEnv["ConnectionStrings__DefaultConnection"] = $ConnectionString
        $workerEnv["ConnectionStrings__DefaultConnection"] = $ConnectionString
    }
    if ($TempleApiKey) {
        $apiEnv["TempleOsrs__ApiKey"] = $TempleApiKey
        $workerEnv["TempleOsrs__ApiKey"] = $TempleApiKey
    }
    if ($WiseOldManVerificationCode) {
        $apiEnv["WiseOldMan__VerificationCode"] = $WiseOldManVerificationCode
        $workerEnv["WiseOldMan__VerificationCode"] = $WiseOldManVerificationCode
    }
    if ($DiscordBotToken) {
        $workerEnv["DiscordBot__Token"] = $DiscordBotToken
    }
    if ($DiscordAdminRoleId) {
        $workerEnv["DiscordBot__AdminRoleId"] = $DiscordAdminRoleId
    }
    if ($AuthUsername) {
        $apiEnv["Auth__Username"] = $AuthUsername
    }
    if ($AuthPassword) {
        $apiEnv["Auth__Password"] = $AuthPassword
    }

    Install-Or-UpdateService `
        -Name $ApiServiceName `
        -DisplayName "Swedes Clan Tracker API" `
        -Description "Swedes Clan Tracker ASP.NET Core API service." `
        -ExecutablePath $apiExe `
        -Defaults $apiDefaults -SetAccount $setAccount `
        -EnvironmentVariables $apiEnv `
        -UseLocalSystem:$UseLocalSystem `
        -RunAsCredential $ServiceCredential

    Install-Or-UpdateService `
        -Name $WorkerServiceName `
        -DisplayName "Swedes Clan Tracker Worker" `
        -Description "Swedes Clan Tracker background sync and Discord bot service." `
        -ExecutablePath $workerExe `
        -Defaults $workerDefaults -SetAccount $setAccount `
        -EnvironmentVariables $workerEnv `
        -UseLocalSystem:$UseLocalSystem `
        -RunAsCredential $ServiceCredential

    Write-Host ""
    Write-Host "Services installed/updated:"
    Write-Host "  $ApiServiceName"
    Write-Host "  $WorkerServiceName"
    Write-Host ""
    Write-Host "Use scripts/windows/check-services.ps1 to verify status."
    Write-OpResult -Success $true -Step "Windows service install/update completed" -Details "ApiService=$ApiServiceName, WorkerService=$WorkerServiceName" -NextStep "Run check-services.ps1 to verify state and API probe."
    Pause-IfRequested -NoPause:$NoPause
}
catch {
    Write-OpResult -Success $false -Step "Windows service install/update failed" -Details $_.Exception.Message -NextStep "Fix the reported issue, then rerun install-services.ps1."
    Pause-IfRequested -NoPause:$NoPause
    exit 1
}
