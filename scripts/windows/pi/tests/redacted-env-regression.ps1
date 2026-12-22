# Offline only. Exercise the real entry point and common helpers with a fake ssh.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$entryPoint = Join-Path $PSScriptRoot '..\get-pi-redacted-env.ps1'

# Route Out-Host through the captured information stream, including on the old script.
function Out-Host { process { Write-Host "$_" } }

function ssh {
    $global:LASTEXITCODE = 0
    switch ($scenario) {
        'transport' { throw 'CANARY_transport' }
        'failed'    { $global:LASTEXITCODE = 1; return 'CANARY_stderr' }
        'nonzero'   { $global:LASTEXITCODE = 1; return $fixture.Response }
        'stderr-api' {
            Write-Error -Message $fixture.Response[0] -ErrorAction Continue
            return $fixture.Response[1]
        }
        'stderr-worker' {
            $fixture.Response[0]
            Write-Error -Message $fixture.Response[1] -ErrorAction Continue
            return
        }
        'empty'     { return }
        'truncated' { return $fixture.Response[0] }
        'extra'     { return @($fixture.Response + 'CANARY_banner') }
        'malformed' { return @($fixture.Response[0], 'CANARY_malformed') }
    }

    $command = $args[-1]
    if ($command -match 'cat /etc/swedesclantracker/api\.env') {
        # The old implementation requested raw files.
        return Get-Content -LiteralPath $api.FullName, $worker.FullName
    }

    # Never run the shell command. Extract only its awk program and run it
    # against the two temporary fixtures, without sudo or network access.
    $pattern = "^printf '%s' '([A-Za-z0-9+/=]+)' \| base64 -d \| sudo -n awk -v keys=([A-Za-z0-9_,]+) -f - /etc/swedesclantracker/api\.env /etc/swedesclantracker/worker\.env$"
    if ($command -cnotmatch $pattern) { throw 'Unexpected probe command.' }
    $probe = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Matches[1]))
    $fixture.Response = @($probe | & awk.exe -v "keys=$($Matches[2])" -f - $api.FullName $worker.FullName)
    if ($LASTEXITCODE -ne 0) { throw 'Fixture probe failed.' }
    return $fixture.Response
}

$api = New-TemporaryFile
$worker = New-TemporaryFile
try {
    Set-Content -LiteralPath $api.FullName -Encoding ascii -Value @(
        'Auth__Password=CANARY_password'
        'ConnectionStrings__DefaultConnection=CANARY_database=='
        '  # WiseOldMan__VerificationCode=CANARY_comment'
        '; DiscordBot__Token=CANARY_comment'
        'Unknown_CANARY_name=CANARY_unlisted'
        'CANARY_continuation'
    )
    Set-Content -LiteralPath $worker.FullName -Encoding ascii -Value @(
        '  wiseoldman__verificationcode = CANARY_verification'
        'DiscordBot__Token=CANARY_token'
        'DiscordBot__Token=CANARY_duplicate'
        'TempleOsrs__ApiKey='
    )

    $fixture = @{ Response = @() }
    foreach ($scenario in 'success', 'transport', 'failed', 'nonzero', 'empty', 'truncated', 'extra', 'malformed', 'stderr-api', 'stderr-worker') {
        $output = & $entryPoint -HostOrIp 'mock.invalid' -User 'fixture' -KeyPath $PSCommandPath -KnownHostsPath $PSCommandPath -NoPause *>&1
        $code = $LASTEXITCODE
        $text = $output -join "`n"
        if ($text -match 'CANARY' -or ($fixture.Response -join '') -match 'CANARY') {
            throw "$scenario leaked fixture data."
        }
        if ($scenario -eq 'success') {
            $reports = $text -split '### (?:api|worker)\.env\n'
            if ($code -ne 0 -or $text -notmatch 'OK:' -or $reports.Count -ne 3 -or $fixture.Response.Count -ne 2) {
                throw 'Expected separate API and Worker key-presence reports.'
            }
            $apiKeys = ($reports[1] -split "`n" -cmatch '=present$') -join ','
            $workerKeys = ($reports[2] -split "`n" -cmatch '=present$') -join ','
            if ($apiKeys -cne 'ConnectionStrings__DefaultConnection=present,Auth__Password=present' -or
                $workerKeys -cne 'TempleOsrs__ApiKey=present,WiseOldMan__VerificationCode=present,DiscordBot__Token=present' -or
                $reports[1] -cnotmatch 'WiseOldMan__VerificationCode=missing' -or
                $reports[2] -cnotmatch 'Auth__Password=missing') {
                throw 'Incorrect assignment names or presence status.'
            }
        }
        elseif ($code -ne 1 -or $text -notmatch 'FAIL:' -or $text -match 'OK:|=present|=missing') {
            throw "$scenario should fail without a partial report."
        }
        Write-Host "PASS: $scenario"
    }
}
finally {
    Remove-Item -LiteralPath $api.FullName, $worker.FullName -Force
}
