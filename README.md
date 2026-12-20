# DemoAI

A full-stack starter for talking to a self-hosted **Hermes** AI agent: an ASP.NET Core 11 Web API handling users, authentication and proxying, with an Angular 17 single-page app on top. Includes structured logging with a live in-browser log viewer.

```
Browser ──► Angular SPA ──► ASP.NET Core API ──► Hermes agent (separate machine)
                              │
                              ├── SQL Server (ASP.NET Identity)
                              └── logs/demoai-YYYYMMDD.log  ◄── live tail in the Logs page
```

## Features

| Area | What you get |
|---|---|
| Users | Register, log in, list, edit, delete (ASP.NET Identity + JWT bearer tokens) |
| Chat | Streaming responses over SSE, per-user chat history in a left-hand panel — the conversation itself is stored by Hermes (sessions via `X-Hermes-Session-Id`), this app keeps only a lightweight session index |
| Schedules | Forward schedule requests to Hermes |
| Settings | Point the app at any OpenAI-compatible endpoint, set the key |
| Logs | Live tail of the server log in the browser, filterable by level or correlation id |

Chat history storage lives on the Hermes side: every app chat session is also a Hermes session (the
same Guid travels as the `X-Hermes-Session-Id` header, so Hermes loads and appends the conversation
itself), and the history panel reads transcripts back through Hermes' `GET /api/sessions/{id}/messages`.
The SQL database only keeps the thin `ChatSessions` index - sessions, titles and owners - because Hermes
has no concept of this app's users. Deleting a chat deletes the Hermes session too. On a Hermes build
without the session endpoints, chat still works; opening an old chat's history shows a 502 error instead.

## Prerequisites

- .NET SDK 11.0 (every project in `api/` targets `net11.0`)
- SQL Server (any edition) with a `DemoAI` database
- Node.js 18+ and Angular CLI
- A Hermes agent exposing an OpenAI-compatible `/chat/completions` endpoint
- Docker, only if you would rather run the stack in containers than install the above (see *Container deployment*)

## Quick start

The steps below run everything on the local machine. For a containerised stack, skip to
*Container deployment* and use `docker compose up -d --build`.

**1. Create the database tables**

Run `db/01_identity_schema.sql`, `db/02_audit_schema.sql` and `db/03_chat_schema.sql` against your SQL Server instance. The connection string lives in `api/UserService/appsettings.json` under `ConnectionStrings:Default`. (An existing database only needs the new `03` script to enable chat history; it also drops the old `ChatMessages` table — message content now lives in Hermes' own session storage, not in this database.)

**2. Run the API**

```bash
cd api/UserService
dotnet run
```

Opens at `https://localhost:56261/`, which redirects to Swagger.

**3. Run the web UI** (separate terminal)

```bash
cd client
npm install
ng serve --open
```

The dev server proxies `/api/*` to the API through `proxy.conf.json`, so both must be running.

## Configuring Hermes

Open **Settings** in the UI, or edit `appsettings.json`:

```json
"Hermes": {
  "Endpoint": "http://your-hermes-host:8642/v1",
  "ChatPath": "/chat/completions",
  "SchedulePath": "/schedules"
}
```

Settings saved through the UI persist to `hermes-settings.json` next to the API (git-ignored). The API key is never returned to the browser — only whether one is set.

Hermes typically runs on its own machine. If chat fails, check that the endpoint is reachable *from the machine running the API*, not from your browser.

## Letting Hermes read the audit trail

Two pieces, both already in place on the API side:

**Named time windows.** `GET /api/audit?range=last24h` accepts `last24h`, `today`, `week`, `month`, `2months`, `year`, `all`. The window is computed server-side, so nobody has to guess today's date. Explicit `from`/`to` override `range`.

**MCP tools.** `/mcp` exposes `audit_search` and `audit_categories`, read-only and running the same query the Audit page uses. To turn it on, give the agent a machine credential — one shared secret you invent, that only the API and Hermes know about.

Put it in **`api/UserService/hermes-settings.json`**, next to `Program.cs`, on the machine that runs the API. This file is *not* Hermes' configuration and is not in the repository (it is git-ignored); it is the API's own override file, written by the Settings page when you change the Hermes endpoint. If you have never used the Settings page it will not exist — create it. Merge, don't replace, if the Settings page already put endpoint settings in it:

```json
{
  "endpoint": "https://your-hermes-host/v1",
  "apiKey": "",
  "serviceKey": "<the secret you invented>"
}
```

Or skip the file and set the environment variable `SERVICE_KEY` for the API process. The environment variable wins over the file. Restart the API after changing either.

The key is off by default: with no key configured, `/mcp` answers 401 to everything, so leaving it unset disables the feature.

Then point Hermes' MCP client at `http://<api-host>:5080/mcp` and have it send the same secret as the `X-Service-Key` header (an `Authorization: Bearer <key>` header works too). Hermes runs on its own machine, so the API has to be listening on an address reachable from there — `dotnet run --urls http://0.0.0.0:5080` plus one inbound firewall rule. Plain HTTP on a separate port is deliberate: port 56261 uses the ASP.NET *development* certificate, which the other machine does not trust, and MCP there fails on the certificate rather than on anything wrong with the setup.

The ready-to-merge config lives in this repository:

```
hermes/config.yaml      mcp_servers entry for Hermes' ~/.hermes/config.yaml  (url, header, tool allowlist)
hermes/.env.example     DEMOAPI_SERVICE_KEY for Hermes' ~/.hermes/.env
hermes/README.md        apply order, transport fallbacks, and how to read the logs when it fails
scripts/check-mcp.ps1   drives the MCP handshake against /mcp with no Hermes involved
```

`scripts/check-mcp.ps1` is the step to take before blaming the agent: it performs `initialize`, `notifications/initialized` and `tools/list` against the API, prints the tools it found, makes one real `audit_search` call, and re-runs the handshake *without* the key to confirm the endpoint still answers 401 to anonymous callers. If it passes, the API side is correct and anything left is on the Hermes machine or in the network path between them.

The credential is deliberately separate from user login: a user JWT cannot open `/mcp`, and the service key cannot authenticate against the normal API. A leaked agent credential therefore cannot reach users, chat or settings, and everything the agent reads is attributed to the agent in the trail.

Ask Hermes *"who logged in during the last 24 hours?"* and it should call `audit_search` with `range: "last24h"`, `category: "auth"` and report back the rows it got — the same rows the Audit page shows for that preset.

## Logging

Logs go to `api/UserService/logs/demoai-YYYYMMDD.log`, rolling daily and keeping 31 files.

Every request carries a correlation id (`X-Correlation-Id`), generated by the browser and echoed back in the response. All lines that request produces — auth, SQL, Hermes calls — share that id:

```
[14:31:54 ERR] 6c513801f6c8 An exception occurred while saving changes...
 ---> SqlException: String or binary data would be truncated in 'NormalizedUserName'
[14:31:55 ERR] 6c513801f6c8 HTTP PUT /api/users/3ed297da-... responded 500 in 889.6 ms
```

Open **Logs** in the UI to watch them live: choose a file, filter by minimum level, or paste a correlation id into the search box. The page replays recent history on open, then streams new lines as they are written.

Verbosity is configuration-driven — `Serilog:MinimumLevel` in `appsettings.json`. The Development profile additionally logs EF SQL statements and Hermes HTTP traffic at Information level, which is what you want while debugging the connection to a remote agent.

## Container deployment

Three containers: SQL Server, the API, and the Angular SPA behind nginx (which takes over the
reverse-proxying that `proxy.conf.json` does during `ng serve`).

```bash
copy .env.example .env      # fill in MSSQL_SA_PASSWORD, JWT_KEY, SERVICE_KEY
docker compose up -d --build
```

| Service | URL | Notes |
|---|---|---|
| client | `http://localhost:8081/` | the app; proxies `/api` to the API |
| api | `http://localhost:8080/` | Swagger at `/swagger`, **MCP for Hermes at `/mcp`** |
| mssql | `localhost:1433` | published by default; delete that port mapping to keep it inside the compose network |

SQL Server is the demanding container here: give Docker about 4 GB of memory (Docker Desktop →
Settings → Resources), otherwise the database container is killed while starting and the API never
becomes healthy.

Point Hermes at `http://<this machine>:8080/mcp` with `X-Service-Key` set to the same `SERVICE_KEY`
value from `.env`. `HERMES_ENDPOINT` in `.env` is the other direction — where the API sends chat and
schedule requests; use `http://host.docker.internal:8642/v1` if Hermes runs on the Docker host, or
`http://<hermes-ip>:8642/v1` if it runs elsewhere.

Things worth knowing before you debug a cold container:

- **No secrets in images.** `.dockerignore` excludes `hermes-settings.json` and `.env`, so in the
  container every secret arrives as an environment variable: `ConnectionStrings__Default`, `JWT_KEY`,
  `SERVICE_KEY`, `Hermes__Endpoint`, `Hermes__ApiKey`. That only works because the settings file is
  absent — `Program.cs` applies it *on top of* the environment. If you mount it into a container,
  `endpoint`/`apiKey` there win over what you set in `.env` (the file never overrides `SERVICE_KEY`,
  which the environment always wins).
- **Saving from the Settings page inside a container does not persist.** It writes
  `hermes-settings.json` to the container filesystem, which is thrown away on the next rebuild. Use
  `.env` instead, or mount a volume at `/app`.
- **Schema comes from `db/`, not migrations.** The compose file mounts `db/01_identity_schema.sql`,
  `db/02_audit_schema.sql` and `db/03_chat_schema.sql` (plus a small `CREATE DATABASE` step) into
  `/docker-entrypoint-initdb.d`, which SQL Server runs **only when its data volume is empty**. To
  rebuild the database from scratch: `docker compose down -v && docker compose up -d`. To add a new
  script's tables to an existing volume instead, run that script once against the database (or
  `docker compose exec mssql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -i ...`).
- **Logs survive restarts** via the `api-logs` volume mounted at `/app/logs`, so the in-browser Logs
  page still works and shows history from previous runs.
- **The API listens on plain HTTP**, intentionally: with no HTTPS port available the
  `UseHttpsRedirection()` middleware logs one warning and passes requests through, which is what lets
  Hermes connect without trusting a development certificate. Put TLS in front (nginx, your ingress) if
  traffic ever leaves the LAN.
- `dotnet/aspnet:11.0` base images match the project's `net11.0` target — a net8 image cannot run it.

`scripts/smoke-stack.ps1` proves the stack end to end without Hermes or a browser: containers
healthy, SPA served, nginx proxying `/api`, schema applied, register + login + audit write, and a
real MCP `audit_search` using the key from `.env`.

## Tests

```bash
dotnet test api/Tests
```

67 tests run against an in-memory store with a stubbed HTTP client, so no database or Hermes instance is needed.

## Security notes

This is a development setup, not a deployment recipe:

- The SQL `sa` credentials and the JWT signing key are committed in `appsettings.json`. Move them to environment variables (`JWT_KEY` overrides the key) or a secret store before deploying.
- `hermes-settings.json` stores the Hermes API key unencrypted on disk.
- Tokens expire after one hour with no refresh flow; the UI redirects to login when that happens.
- Reading, editing and deleting accounts require a token. Only `POST /api/users` (register) and `POST /api/users/login` are anonymous, because they are how a session starts.

## Project layout

```
api/UserService      ASP.NET Core Web API — controllers, auth, logging setup, MCP server at /mcp
api/HermesProxy      Class library: HTTP client for the Hermes agent
api/Tests            xUnit tests (WebApplicationFactory + stubbed HttpClient)
client/              Angular 17 standalone SPA
db/                  Identity + audit schema SQL (also what the SQL Server container runs on first start)
docker/              Dockerfile.api, Dockerfile.client, nginx.conf, sql-init/
docker-compose.yml   SQL Server + API + client; secrets come from .env
.env.example         the three secrets the containers need (copy to .env)
hermes/              Hermes-side MCP config: config.yaml, .env.example, README.md
scripts/             check-mcp.ps1 (MCP handshake probe), smoke-stack.ps1 (compose smoke test)
```

See `ProjectPlan.md` for the phase-by-phase status and known gaps.
