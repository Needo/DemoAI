#Requires -Version 7.0
<#
.SYNOPSIS
    End-to-end check of the docker compose stack that does NOT need Hermes or a browser.

.DESCRIPTION
    Runs after `docker compose up -d --build`: confirms each container is up, the SPA is served,
    the API answers, the database schema was applied by the init scripts, a user can register and
    log in, the audit trail recorded both events, and the MCP endpoint serves its tools with the
    key from .env. Nothing here talks to Hermes, so it is safe to run before the agent side has
    been configured. PowerShell 7 or later.

.EXAMPLE
    .\scripts\smoke-stack.ps1
#>
param(
    [string] $ClientUrl = "http://localhost:8081",
    [string] $ApiUrl    = "http://localhost:8080",
    [switch] $SkipMcp
)

$ErrorActionPreference = "Stop"
$pass = 0; $fail = 0

# Read a value from the compose .env file, so the checks use exactly the secrets the containers
# were started with instead of asking for them again on the command line.
function Get-DotEnvValue([string] $name) {
    $envFile = Join-Path $PSScriptRoot "..\.env"
    if (-not (Test-Path $envFile)) { return $null }
    foreach ($line in (Get-Content $envFile)) {
        if ($line -match "^\s*$name\s*=\s*(.+?)\s*$") { return $Matches[1].Trim('"', "'") }
    }
    return $null
}

function Check([string] $name, [scriptblock] $body) {
    try {
        $detail = & $body
        Write-Host ("PASS  {0}{1}" -f $name, $(if ($detail) { "  ($detail)" } else { "" })) -ForegroundColor Green
        $script:pass++
    } catch {
        Write-Host "FAIL  $name" -ForegroundColor Red
        Write-Host "      $($_.Exception.Message)" -ForegroundColor Yellow
        $script:fail++
    }
}

Write-Host "`n1. containers" -ForegroundColor Cyan
Check "compose ps is all running/healthy" {
    $ps = docker compose ps --format "{{.Name}} {{.Service}} {{.Status}}"
    if (-not $ps) { throw "no containers - is 'docker compose up -d --build' done, and is this the repo root?" }
    $bad = $ps | Where-Object { $_ -notmatch 'Up|healthy|running' }
    if ($bad) { throw "not healthy: $($bad -join '; ')" }
    ($ps | Measure-Object).Count.ToString() + " containers"
}

Write-Host "`n2. static app and API surface" -ForegroundColor Cyan
Check "client serves the SPA at $ClientUrl/" {
    $r = Invoke-WebRequest "$ClientUrl/" -SkipHttpErrorCheck -TimeoutSec 15
    if ($r.StatusCode -ne 200) { throw "HTTP $($r.StatusCode)" }
    if ($r.Content -notmatch '<app-root') { throw "index.html served but no <app-root> - wrong build output path?" }
    "SPA index"
}
Check "client proxies /api to the API (expect 401 without a token)" {
    $r = Invoke-WebRequest "$ClientUrl/api/users" -SkipHttpErrorCheck -TimeoutSec 15
    # 401 proves nginx reached ASP.NET Core and that the endpoint is protected.
    if ($r.StatusCode -ne 401) { throw "expected 401, got $($r.StatusCode) - is nginx proxying /api/ ?" }
    "401 via nginx proxy"
}
Check "API Swagger document at $ApiUrl/swagger/v1/swagger.json" {
    $r = Invoke-WebRequest "$ApiUrl/swagger/v1/swagger.json" -SkipHttpErrorCheck -TimeoutSec 15
    if ($r.StatusCode -ne 200) { throw "HTTP $($r.StatusCode)" }
    $paths = ($r.Content | ConvertFrom-Json).paths.PSObject.Properties.Name
    "documents $($paths.Count) paths"
}

Write-Host "`n3. database and schema applied by /docker-entrypoint-initdb.d" -ForegroundColor Cyan
Check "identity + audit tables exist" {
    $sa = Get-DotEnvValue "MSSQL_SA_PASSWORD"
    if (-not $sa) { throw "MSSQL_SA_PASSWORD not found in .env - compose could not have started either" }
    $out = docker compose exec -T mssql /opt/mssql-tools18/bin/sqlcmd `
        -S localhost -U sa -P $sa -C -h -1 -W `
        -Q "SET NOCOUNT ON; SELECT name FROM sys.tables ORDER BY name"
    if (-not $out) { throw "sqlcmd returned nothing - is mssql-tools18 the right path in this image?" }
    foreach ($t in @("AspNetUsers", "AuditEntries")) {
        if (($out -join " ") -notmatch $t) { throw "table $t missing - init scripts did not run; try: docker compose down -v && docker compose up -d" }
    }
    ($out -join ", ")
}

Write-Host "`n4. register, log in, audit" -ForegroundColor Cyan
$user = "smoke-$([Guid]::NewGuid().ToString('N').Substring(0,8))"
$pw = "Sm0ke!pass"
$token = $null
Check "POST $ApiUrl/api/users registers $user" {
    $r = Invoke-WebRequest "$ApiUrl/api/users" -Method Post -ContentType "application/json" `
        -Body (@{ username = $user; email = "$user@example.com"; password = $pw } | ConvertTo-Json) `
        -SkipHttpErrorCheck -TimeoutSec 20
    if ($r.StatusCode -ge 300) { throw "HTTP $($r.StatusCode): $($r.Content)" }
    "created"
}
Check "POST $ApiUrl/api/users/login returns a JWT" {
    $r = Invoke-WebRequest "$ApiUrl/api/users/login" -Method Post -ContentType "application/json" `
        -Body (@{ username = $user; password = $pw } | ConvertTo-Json) -SkipHttpErrorCheck -TimeoutSec 20
    if ($r.StatusCode -ne 200) { throw "HTTP $($r.StatusCode): $($r.Content)" }
    $script:token = ($r.Content | ConvertFrom-Json).token
    if (-not $token) { throw "no token in response" }
    "token length $($token.Length)"
}
Check "GET $ApiUrl/api/audit/categories works with the token" {
    $r = Invoke-WebRequest "$ApiUrl/api/audit/categories" -Headers @{ Authorization = "Bearer $token" } `
        -SkipHttpErrorCheck -TimeoutSec 20
    if ($r.StatusCode -ne 200) { throw "HTTP $($r.StatusCode): $($r.Content)" }
    "categories: $((($r.Content | ConvertFrom-Json) -join ', '))"
}
Check "audit trail recorded the login (write path + SQL insert)" {
    # /api/audit returns { count, truncated, range, entries }, not a bare array.
    $r = Invoke-WebRequest "$ApiUrl/api/audit?range=last24h&q=login" -Headers @{ Authorization = "Bearer $token" } `
        -SkipHttpErrorCheck -TimeoutSec 20
    if ($r.StatusCode -ne 200) { throw "HTTP $($r.StatusCode): $($r.Content)" }
    $count = ($r.Content | ConvertFrom-Json).count
    if ($count -lt 1) { throw "no audit rows for 'login' - AuditService write failed" }
    "$count row(s)"
}

Write-Host "`n5. MCP endpoint (the Hermes entry point)" -ForegroundColor Cyan
if ($SkipMcp) {
    Write-Host "SKIPPED -SkipMcp" -ForegroundColor Yellow
} else {
    Check "MCP handshake, tools/list and a real audit_search on $ApiUrl" {
        # SERVICE_KEY comes from .env so this probe uses exactly what the container was given.
        $key = $null
        $envFile = Join-Path $PSScriptRoot "..\.env"
        if (Test-Path $envFile) {
            foreach ($line in (Get-Content $envFile)) {
                if ($line -match '^\s*SERVICE_KEY\s*=\s*(.+?)\s*$') { $key = $Matches[1].Trim('"', "'") }
            }
        }
        if (-not $key) { throw "SERVICE_KEY not found in .env - the container cannot have it either" }
        & (Join-Path $PSScriptRoot "check-mcp.ps1") -BaseUrl $ApiUrl -ServiceKey $key
    }
}

Write-Host "`n=== $pass passed, $fail failed ===" -ForegroundColor $(if ($fail) { "Red" } else { "Green" })
Write-Host "Next: point Hermes at $ApiUrl/mcp (see hermes/README.md). Chat itself needs a real Hermes endpoint - HERMES_ENDPOINT in .env."
if ($fail) { exit 1 }
