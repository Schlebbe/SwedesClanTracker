# Shared by the stack and frontend-only entry points.
function Invoke-CheckedCommand {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [string]$WorkingDirectory = ""
    )

    if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
        Push-Location $WorkingDirectory
    }
    try {
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "Command failed: $FilePath $($Arguments -join ' ')"
        }
    }
    finally {
        if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
            Pop-Location
        }
    }
}

function Assert-FrontendBundle {
    param([Parameter(Mandatory = $true)][string]$Directory)

    # Reused artifacts need no frontend checkout at -RepoRoot. Use this
    # script's verifier, not a script from inside the unverified artifact.
    $verifier = Join-Path $PSScriptRoot "..\..\..\swedesclantracker-frontend\scripts\assert-production-bundle.mjs"
    Invoke-CheckedCommand -FilePath "node" -Arguments @($verifier, $Directory)
}

function Build-FrontendBundle {
    param([Parameter(Mandatory = $true)][string]$Directory)

    $install = if (Test-Path -LiteralPath (Join-Path $Directory "package-lock.json")) { "ci" } else { "install" }
    Invoke-CheckedCommand -FilePath "npm" -Arguments @($install) -WorkingDirectory $Directory
    Invoke-CheckedCommand -FilePath "npm" -Arguments @("run", "build") -WorkingDirectory $Directory
    Assert-FrontendBundle -Directory (Join-Path $Directory "dist")
}
