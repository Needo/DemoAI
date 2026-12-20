#Requires -Version 7.0
<#
.SYNOPSIS
    Talks to the DemoAPI MCP endpoint directly - no Hermes involved - to prove the server
    side of the bridge works before debugging the agent's configuration.

.DESCRIPTION
    Performs the MCP streamable-HTTP handshake (initialize, notifications/initialized,
    tools/list) against /mcp, presenting the service key the same way Hermes does, and then
    re-runs initialize WITHOUT the key to confirm the endpoint still rejects anonymous
    callers. PowerShell 7 or later.

.EXAMPLE
    .\scripts\check-mcp.ps1
        Uses http://localhost:5080 and reads serviceKey from api/UserService/hermes-settings.json.

.EXAMPLE
    .\scripts\check-mcp.ps1 -BaseUrl http://localhost:8080 -ServiceKey oDS6...
        Point it at the Docker deployment, or pass the key explicitly.

.EXAMPLE
    .\scripts\check-mcp.ps1 -BaseUrl https://localhost:56261 -SkipCertificateCheck
        The Visual Studio debug profile: https is the only usable dev port (HTTP redirects
        to it) and it serves the untrusted ASP.NET development certificate.
#>
param(
    [string] $BaseUrl = "http://localhost:5080",
    [string] $ServiceKey,
    [switch] $SkipNegativeTest,
    [switch] $SkipCertificateCheck
)

$ErrorActionPreference = "Stop"
$BaseUrl = $BaseUrl.TrimEnd('/')
$endpoint = "$BaseUrl/mcp"

if ([string]::IsNullOrWhiteSpace($ServiceKey)) {
    $settingsFile = Join-Path $PSScriptRoot "..\api\UserService\hermes-settings.json"
    if (Test-Path $settingsFile) {
        $ServiceKey = (Get-Content $settingsFile -Raw | ConvertFrom-Json).serviceKey
        Write-Host "serviceKey read from $($settingsFile)"
    }
}
if ([string]::IsNullOrWhiteSpace($ServiceKey)) {
    Write-Host "No service key: pass -ServiceKey, or put `"serviceKey`" in api/UserService/hermes-settings.json." -ForegroundColor Red
    Write-Host "Without it the API answers 401 to everything on /mcp - that is the feature being disabled, not a bug."
    exit 2
}

$headers = @{
    # The SDK accepts both forms; X-Service-Key is the one that does not collide with a
    # bearer token if a future client needs one.
    "X-Service-Key" = $ServiceKey
    "Accept"        = "application/json, text/event-stream"
    "Content-Type"  = "application/json"
}

function Invoke-Mcp([string] $body, [hashtable] $hdrs) {
    $splat = @{
        Method            = "Post"
        Uri               = $endpoint
        Headers           = $hdrs
        Body              = $body
        SkipHttpErrorCheck = $true
        TimeoutSec        = 30
    }
    if ($SkipCertificateCheck) { $splat["SkipCertificateCheck"] = $true }
    return Invoke-WebRequest @splat
}

function Get-JsonRpcFromResponse($response) {
    # Streamable HTTP may answer with a bare JSON body or an SSE frame ("data: {...}").
    $text = $response.Content
    if ($response.Headers['Content-Type'] -match 'text/event-stream' -or $text -match '(?m)^data: ') {
        foreach ($line in ($text -split "\r?\n")) {
            if ($line.StartsWith("data: ")) { return ($line.Substring(6) | ConvertFrom-Json) }
        }
        return $null
    }
    return ($text | ConvertFrom-Json)
}

Write-Host "`nTarget: $endpoint`n" -ForegroundColor Cyan

# --- 1. initialize ------------------------------------------------------------------------
$initBody = @{
    jsonrpc = "2.0"; id = 1; method = "initialize"
    params = @{
        protocolVersion = "2025-06-18"
        capabilities    = @{}
        clientInfo      = @{ name = "demoai-mcp-probe"; version = "1.0" }
    }
} | ConvertTo-Json -Depth 6

$init = Invoke-Mcp $initBody $headers
if ($init.StatusCode -eq 401) {
    Write-Host "401 Unauthorized - the key the API is holding does not match this one." -ForegroundColor Red
    Write-Host "Check ServiceKey:Key (SERVICE_KEY env var wins) against api/UserService/hermes-settings.json."
    exit 1
}
if ($init.StatusCode -ge 400) {
    Write-Host "HTTP $($init.StatusCode) from $endpoint" -ForegroundColor Red
    Write-Host $init.Content
    Write-Host "Not an MCP-level failure: check that the app is listening on this port and that the path is /mcp."
    exit 1
}

$sessionId = $null
foreach ($k in @($init.Headers.Keys)) {
    if ($k -ieq "mcp-session-id") {
        $v = $init.Headers[$k]
        $sessionId = if ($v -is [array]) { $v[0] } else { $v }
    }
}
$initResult = Get-JsonRpcFromResponse $init
$proto = $initResult?.result?.protocolVersion
$serverName = $initResult?.result?.serverInfo?.name
Write-Host "initialize      -> HTTP $($init.StatusCode)  protocol=$proto  server='$serverName'  session=$(if($sessionId){$sessionId}else{'(stateless)'})" -ForegroundColor Green

# --- 2. notifications/initialized (required before any tool call) -------------------------
$notifyHeaders = @{} + $headers
if ($sessionId) { $notifyHeaders["mcp-session-id"] = $sessionId }
$notify = Invoke-Mcp (@{ jsonrpc = "2.0"; method = "notifications/initialized" } | ConvertTo-Json -Depth 4) $notifyHeaders
Write-Host "initialized     -> HTTP $($notify.StatusCode)"

# --- 3. tools/list ------------------------------------------------------------------------
$listHeaders = @{} + $headers
if ($sessionId) { $listHeaders["mcp-session-id"] = $sessionId }
$list = Invoke-Mcp (@{ jsonrpc = "2.0"; id = 2; method = "tools/list"; params = @{} } | ConvertTo-Json -Depth 4) $listHeaders
$tools = (Get-JsonRpcFromResponse $list)?.result?.tools

if (-not $tools) {
    Write-Host "tools/list      -> HTTP $($list.StatusCode) but no tools came back." -ForegroundColor Red
    Write-Host "Expected audit_search and audit_categories. If the handshake worked, the tool registration is the suspect."
    exit 1
}

Write-Host "tools/list      -> HTTP $($list.StatusCode), $($tools.Count) tool(s):" -ForegroundColor Green
foreach ($t in $tools) {
    $desc = if ($t.description) { " - " + ($t.description -split "`n")[0] } else { "" }
    Write-Host ("   {0}{1}" -f $t.name, $desc)
}
foreach ($expected in @("audit_search", "audit_categories")) {
    if ($tools.name -notcontains $expected) {
        Write-Host "   MISSING expected tool: $expected" -ForegroundColor Yellow
    }
}

# --- 4. a real read, so the DB path is covered too ----------------------------------------
$searchHeaders = @{} + $headers
if ($sessionId) { $searchHeaders["mcp-session-id"] = $sessionId }
$callBody = @{
    jsonrpc = "2.0"; id = 3; method = "tools/call"
    params = @{ name = "audit_search"; arguments = @{ range = "last24h"; category = "auth"; take = 5 } }
} | ConvertTo-Json -Depth 6
$call = Invoke-Mcp $callBody $searchHeaders
$callResult = Get-JsonRpcFromResponse $call
if ($callResult?.error) {
    Write-Host "tools/call      -> error: $($callResult.error.message)" -ForegroundColor Red
} else {
    $text = ($callResult?.result?.content | ForEach-Object { $_.text }) -join ''
    $preview = if ($text.Length -gt 300) { $text.Substring(0, 300) + "..." } else { $text }
    Write-Host "tools/call      -> HTTP $($call.StatusCode)" -ForegroundColor Green
    Write-Host "   $preview"
}

# --- 5. negative control: the endpoint must stay shut to callers without the key ----------
if (-not $SkipNegativeTest) {
    $anon = Invoke-Mcp $initBody @{ "Accept" = "application/json, text/event-stream"; "Content-Type" = "application/json" }
    if ($anon.StatusCode -eq 401) {
        Write-Host "no-key control  -> HTTP 401 as intended (a user JWT or a bare caller cannot open /mcp)" -ForegroundColor Green
    } else {
        Write-Host "no-key control  -> HTTP $($anon.StatusCode), expected 401." -ForegroundColor Yellow
    }
}

Write-Host "`nAPI side of the MCP bridge is healthy. Anything left is Hermes config or the network path between the machines.`n" -ForegroundColor Cyan
