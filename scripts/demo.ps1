#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Start-LocalHost($name, $arguments) {
    $stdout = Join-Path $runDirectory "$name.log"
    $stderr = Join-Path $runDirectory "$name.stderr.log"
    $window = @{}
    if ($IsWindows) { $window.WindowStyle = 'Hidden' }
    Start-Process -FilePath dotnet -ArgumentList $arguments @window -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr
}

function Get-ListeningUrl($process, $name) {
    $log = Join-Path $runDirectory "$name.log"
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    do {
        if ($process.HasExited) {
            throw "$name exited with code $($process.ExitCode). See $log and its stderr log."
        }
        $entry = Select-String -LiteralPath $log -Pattern 'Now listening on: (http://127\.0\.0\.1:\d+)' |
            Select-Object -First 1
        if ($entry) { return $entry.Matches[0].Groups[1].Value }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "$name did not start. See $log."
}

function Invoke-Portal($method, $path, $expectedStatus, $body) {
    $request = @{ Method = $method; Uri = "$portalUrl$path"; SkipHttpErrorCheck = $true; TimeoutSec = 10 }
    if ($null -ne $body) {
        $request.ContentType = 'application/json'
        $request.Body = $body | ConvertTo-Json -Compress
    }
    $response = Invoke-WebRequest @request
    if ($response.StatusCode -ne $expectedStatus) {
        throw "$method $path returned $($response.StatusCode). Expected $expectedStatus. $($response.Content)"
    }
    return $response
}

$root = Split-Path $PSScriptRoot -Parent
$runDirectory = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "portal-demo-$([guid]::NewGuid())")
$db = "Data Source=$(Join-Path $runDirectory portal.db);Foreign Keys=True"
$marker = Join-Path $runDirectory 'directory-offline'
$project = 'src/Portal.Api'
$appDll = Join-Path $root "$project/bin/Debug/net10.0/Portal.Api.dll"
$portal = $null
$directory = $null

Push-Location $root
try {
    Write-Host "Run directory: $runDirectory"
    dotnet tool restore
    dotnet build
    dotnet ef database update --project $project --no-build --connection $db

    $directoryArgs = @('run', '--file', '"scripts/DirectoryFixture.cs"', '--',
        '--urls', 'http://127.0.0.1:0', '--failure-file', ('"{0}"' -f $marker))
    $directory = Start-LocalHost 'directory' $directoryArgs
    $directoryUrl = Get-ListeningUrl $directory 'directory'
    $portalArgs = @(('"{0}"' -f $appDll), '--urls', 'http://127.0.0.1:0',
        '--ConnectionStrings:Portal', ('"{0}"' -f $db), '--Directory:BaseUrl', "$directoryUrl/")
    $portal = Start-LocalHost 'portal-before-restart' $portalArgs
    $portalUrl = Get-ListeningUrl $portal 'portal-before-restart'

    $catalog = (Invoke-Portal Get '/apps' 200).Content | ConvertFrom-Json
    if ($catalog[0].name -ne 'Finance Console') { throw 'The migrated catalog is missing.' }
    $creation = Invoke-Portal Post '/requests' 201 @{ appId = $catalog[0].id; requester = 'alex' }
    $created = $creation.Content | ConvertFrom-Json
    $requestPath = "/requests/$($created.id)"
    if ($created.status -ne 'pending') { throw 'The new request was not pending.' }
    Write-Host "Created request $($created.id) as pending."

    New-Item -ItemType File -Path $marker | Out-Null
    $decision = @{ status = 'approved' }
    $failed = Invoke-Portal Post "$requestPath/decision" 503 $decision
    $problemJson = if ($failed.Content -is [byte[]]) {
        [Text.Encoding]::UTF8.GetString($failed.Content)
    } else {
        $failed.Content
    }
    $problem = $problemJson | ConvertFrom-Json
    $idHeader = $failed.Headers.Keys | Where-Object { $_ -ieq 'X-Request-Id' }
    $requestId = if ($idHeader) { $failed.Headers[$idHeader] -join ',' }
    if (!$requestId -or $problem.requestId -ne $requestId -or $problem.title -ne 'Directory unavailable') {
        throw "Unexpected failure response. X-Request-Id='$requestId', body=$problemJson"
    }
    $current = (Invoke-Portal Get $requestPath 200).Content | ConvertFrom-Json
    if ($current.status -ne 'pending') { throw 'The failed approval altered the stored state.' }
    $incident = Select-String -LiteralPath (Join-Path $runDirectory 'portal-before-restart.log') -SimpleMatch `
        "Directory lookup failed (HTTP 503) for request $($created.id), HTTP request $requestId"
    if (!$incident) { throw "No matching upstream failure log for $requestId." }
    Write-Host "503 left state pending. $($incident.Line.Trim())"

    Remove-Item -LiteralPath $marker
    $approved = (Invoke-Portal Post "$requestPath/decision" 200 $decision).Content | ConvertFrom-Json
    if ($approved.status -ne 'approved') { throw 'The approval retry did not succeed.' }

    Stop-Process -InputObject $portal
    if (!$portal.WaitForExit(10000)) { throw 'The first portal process did not stop.' }
    $portal = Start-LocalHost 'portal-after-restart' $portalArgs
    $portalUrl = Get-ListeningUrl $portal 'portal-after-restart'
    $stored = (Invoke-Portal Get $requestPath 200).Content | ConvertFrom-Json
    if ($stored.status -ne 'approved' -or $stored.id -ne $created.id -or $stored.appId -ne $created.appId -or
        $stored.requester -ne $created.requester) {
        throw 'The restarted API did not read the approved request from the original database.'
    }
    Write-Host "Directory restored. Approval returned 200 and request $($stored.id) stayed approved across API restart."
}
finally {
    foreach ($process in @($portal, $directory)) {
        if ($null -ne $process -and !$process.HasExited) {
            $process.Kill($true)
            $null = $process.WaitForExit(10000)
        }
    }
    Pop-Location
}
