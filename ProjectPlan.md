# Demo AI Project Plan

## Overview
This repository contains a full‑stack solution that exposes an **ASP.NET Core Web API** for user CRUD, authentication (JWT), and proxying to the Hermes AI agent. The front end is an Angular 17 SPA that consumes the API, provides login, user management, settings for Hermes connection, and a chat window.

## Project Structure
```
DemoAI/
├─ DemoAIDemo.sln              # Solution file (UserService, HermesProxy, Tests)
├─ ProjectPlan.md
├─ .gitignore
└─ api/
    ├─ UserService/             # ASP.NET Core Web API (net8.0) — the main app
    │   ├─ Program.cs           # Startup: Identity + JWT bearer auth + Swagger + Hermes typed client
    │   ├─ ApplicationDbContext.cs   # IdentityDbContext<IdentityUser> (SQL Server / LocalDB)
    │   ├─ UsersController.cs   # User CRUD + POST /api/users/login + POST /api/users/token-login
    │   ├─ ChatController.cs    # POST /api/chat → HermesClient.SendChatAsync  [Authorize]
    │   ├─ SchedulesController.cs  # POST /api/schedules → HermesClient.CreateScheduleAsync  [Authorize]
    │   ├─ Dtos.cs              # RegisterDto, EditDto, LoginDto, TokenLoginDto
    │   ├─ appsettings.json     # ConnectionStrings:Default (LocalDB), Jwt:Key
    │   └─ Properties/launchSettings.json   # https://localhost:56261 / http://localhost:56262
    ├─ HermesProxy/             # classlib (net8.0) — HTTP client for the Hermes AI agent
    │   ├─ HermesClient.cs      # SendChatAsync, CreateScheduleAsync, in-memory refresh-token store
    │   └─ HermesProxy.csproj
    └─ Tests/                   # xUnit test project (net8.0)
        ├─ Tests.csproj         # WebApplicationFactory + EF InMemory provider
        └─ UsersControllerTests.cs
```
> `client/` holds the Angular 17 SPA (Phase 5). `db/01_identity_schema.sql` creates the Identity tables in the `DemoAI` SQL Server database.

## Phase‑by‑Phase Plan
| Phase | Goal | Deliverables | Next Action |
|-------|------|--------------|-------------|
| **1 – Scaffold API** | Create solution, projects, DbContext, Program.cs | `UserService` project, `Program.cs`, `appsettings.json` | ✅ Done
| **2 – Hermes Proxy** | Implement `HermesClient`, in‑memory token store | `HermesProxy.csproj`, `HermesClient.cs` | ✅ Done
| **3 – Endpoints** | Chat & schedule controllers that forward to Hermes | `ChatController.cs`, `SchedulesController.cs` | ✅ Done
| **4 – Unit Tests** | Verify CRUD and proxy behavior | Test project (`api/Tests`) | To‑do
| **5 – Angular Client** | Login, user CRUD, settings, chat UI | Components, services, routing | ✅ Written (`client/`) — run `npm install` then `ng serve`
| **6 – Docker & CI** | Containerize API, set up GitHub Actions | `Dockerfile`, `.github/workflows/ci.yml` | Optional
| **7 – Documentation** | README + usage instructions | `README.md` | Optional

## How to Run Locally (API)
```bash
cd D:\Development\DemoAI\api\UserService
# Create tables first: run db/01_identity_schema.sql against the DemoAI database (SQL Server EMAAN-PC)
# Run the API
dotnet run
```
The Swagger UI is available at `https://localhost:56261/swagger` (ports come from `Properties/launchSettings.json`).

## How to Run Locally (Angular)
```bash
cd D:\Development\DemoAI\client
npm install
ng serve --open
```
It will connect to the API on port 4200 via proxy configured in `proxy.conf.json`.

---
Feel free to ask for any adjustments or next steps!