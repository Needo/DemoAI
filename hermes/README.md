# Pointing Hermes at the DemoAPI MCP server

As of 2026-12-20 the DemoAPI app and Hermes run on the **same host** (verified from that host's
`~/.hermes/config.yaml`, `~/.hermes/.env` and the app's `hermes-settings.json`), so everything
below uses loopback addresses. The older two-machine layout is still supported — just replace
`127.0.0.1` with the API machine's LAN address and keep the firewall rule.

The API side is already finished: `/mcp` exposes two read-only tools (`audit_search`,
`audit_categories`) over streamable HTTP, plus legacy SSE at `/sse` + `/message`, and requires a
shared service key (`X-Service-Key` header, or `Authorization: Bearer <key>`). A user JWT cannot
open `/mcp`, and the service key cannot open the normal API.

```
Hermes ──MCP──►  http://127.0.0.1:5080/mcp   (DemoAPI, same host)
   ▲                     │
   └── /v1 on :8642 ─────┘   DemoAPI ──► SQL Server
```

## 1. API side — already done, just confirm

`api/UserService/hermes-settings.json` (git-ignored) now carries a generated `serviceKey`:

```json
{
  "Endpoint": "http://127.0.0.1:8642/v1",
  "ApiKey": "...",
  "serviceKey": "oDS6kOPmkEh-1afj0UteQNG7E1Zx6Fgh1fLIXAHX0k4"
}
```

That value is the shared secret. Treat it like a password: the same string must end up in
`~/.hermes/.env` on the Hermes machine as `DEMOAPI_SERVICE_KEY`. If you would rather not keep it
in a file, set `SERVICE_KEY` on the API process instead — the environment variable wins over the
file. Restart the API after changing either. With no key on the API side, `/mcp` returns 401 to
everything, which is the "feature off" state.

Saving the Settings page in the UI rewrites `endpoint`/`apiKey` in that file and **merges**, so
the `serviceKey` line survives.

Verified on the deployed host 2026-12-20: `hermes-settings.json` `ApiKey` equals Hermes'
`API_SERVER_KEY`, `serviceKey` equals Hermes' `DEMOAPI_SERVICE_KEY`, and `Endpoint`
`http://127.0.0.1:8642/v1` matches Hermes' API server (`API_SERVER_ENABLED=true`). The
credential half of the bridge is done on both sides.

## 2. Make sure the API's HTTP listener is up (same host: no firewall rule needed)

The app calls `UseHttpsRedirection()`, and in development it listens on `localhost` only. Publish
a plain HTTP listener — the redirect middleware finds no HTTPS port, logs one warning
(`Failed to determine the https port for redirect`) and then passes requests through, so HTTP
works cleanly:

```bash
cd api/UserService
dotnet run --urls http://0.0.0.0:5080     # same host: http://127.0.0.1:5080/mcp is enough
```

Only for the two-machine layout: Windows needs an inbound rule for the port (one time, elevated
PowerShell):

```powershell
New-NetFirewallRule -DisplayName "DemoAI MCP 5080" -Direction Inbound -LocalPort 5080 -Protocol TCP -Action Allow
```

Why not `https://…:56261/mcp`: that endpoint uses the ASP.NET **development** certificate, which
the Hermes machine does not trust. You would have to install the cert over there or set
`ssl_verify: false`, and a hostname mismatch then bites as well. Plain HTTP on a separate port
is the least fragile option for a LAN demo; put TLS in front only if the traffic leaves the LAN.
For the Docker deployment (see the Docker section in the root README) the URL is
`http://<host>:8080/mcp` instead.

## 3. Prove the MCP endpoint answers, from the API machine (no Hermes needed)

```powershell
.\scripts\check-mcp.ps1                       # reads the key from hermes-settings.json
.\scripts\check-mcp.ps1 -BaseUrl http://localhost:5080
```

It performs the MCP `initialize` handshake, then `tools/list`, and prints the tool names it sees,
plus a negative check that the endpoint still rejects callers without the key. If this passes,
the API side is correct and any remaining failure is in the Hermes-side config or the network
path between the two machines.

## 4. Hermes side

On the Hermes machine (`~/.hermes/`):

1. Append the block from `hermes/config.yaml` (this repo) to `~/.hermes/config.yaml`. Set the
   port to the deployed API's listener (5080 for `--urls http://0.0.0.0:5080`, 8080 for docker
   compose, 5000 for a bare binary started without `--urls`). If a `mcp_servers:` key already
   exists, put `demoapi:` under it. On the deployed host the block is currently **missing** —
   the whole `mcp_servers:` example in its `config.yaml` is still commented out.
2. `DEMOAPI_SERVICE_KEY=<the shared secret>` is already in `~/.hermes/.env` on the deployed
   host (confirmed to match the API's `serviceKey`); for a fresh machine see
   `hermes/.env.example`. Keeping the secret out of `config.yaml` matters: with the `${...}`
   reference, an unset variable makes Hermes fail closed and name the missing variable in the
   server status, whereas a literal key pasted into the URL would just show up as a puzzling 401.
3. Restart Hermes (or reload its MCP servers) and check that `demoapi` is connected with 2 tools.

## 5. Smoke test, then what to read

Ask Hermes: *who logged in during the last 24 hours?*

Correct behaviour is one `audit_search` call with `range: "last24h"`, `category: "auth"`, and the
rows it returns matching what the Audit page shows for the same preset. The audit trail also
records the agent's own calls under the `hermes` service identity, not under whichever user is
signed in.

When you send logs back, these are the lines that decide the diagnosis:

| Symptom | Look for |
|---|---|
| Hermes never connects | on the API side, `HTTP POST /mcp responded 401` in `logs/demoai-YYYYMMDD.log` → key mismatch/missing; **no** request line at all → network, firewall, or wrong host/port |
| Connects, then hangs until timeout | Hermes probing the 2026-07-28 `server/discover` endpoint: set `protocol: legacy` (the snippet already does) |
| 400/redirect errors | the URL points at the HTTPS dev-cert endpoint, or an `https://` redirect is happening — use the plain HTTP listener |
| Connected, 0 tools | `tools.include` typo, or the server was filtered down to nothing (Hermes then registers no toolset at all) |
| Streamable HTTP refused by that Hermes build | switch the entry to `transport: "sse"` and `url: "http://<host>:5080/sse"` (legacy SSE is enabled on the API) |

Never paste `hermes-settings.json` or `~/.hermes/.env` into a log you share — they hold live
secrets.
