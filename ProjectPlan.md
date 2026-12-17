# Demo AI Project Plan

## Overview
This repository contains a full‑stack solution that exposes an **ASP.NET Core Web API** for user CRUD, authentication (JWT), and proxying to the Hermes AI agent. The front end is an Angular 17 SPA that consumes the API, provides login, user management, settings for Hermes connection, and a chat window.

## Project Structure
```
DemoAI/
├─ api/                 # .NET Core solution (API & libraries)
│   ├─ UserService.csproj
│   ├─ Program.cs
│   ├─ ApplicationDbContext.cs
│   ├─ appsettings.json
│   ├─ UsersController.cs
│   ├─ Dtos.cs
│   ├─ HermesProxy.csproj
│   ├─ HermesClient.cs
│   ├─ ChatController.cs
│   └─ SchedulesController.cs
├─ client/               # Angular 17 app
│   ├─ src/
│   │   ├─ app/
│   │   │   ├─ auth.service.ts
│   │   │   ├─ user.service.ts
│   │   │   ├─ chat.component.ts/.html
│   │   │   └─ settings.component.ts/.html
│   └─ angular.json
└─ ProjectPlan.md
```

## Phase‑by‑Phase Plan
| Phase | Goal | Deliverables | Next Action |
|-------|------|--------------|-------------|
| **1 – Scaffold API** | Create solution, projects, DbContext, Program.cs | `UserService` project, `Program.cs`, `appsettings.json` | ✅ Done
| **2 – Hermes Proxy** | Implement `HermesClient`, in‑memory token store | `HermesProxy.csproj`, `HermesClient.cs` | ✅ Done
| **3 – Endpoints** | Chat & schedule controllers that forward to Hermes | `ChatController.cs`, `SchedulesController.cs` | ✅ Done
| **4 – Unit Tests** | Verify CRUD and proxy behavior | Test project (`api/Tests`) | To‑do
| **5 – Angular Client** | Login, user CRUD, settings, chat UI | Components, services, routing | To‑do
| **6 – Docker & CI** | Containerize API, set up GitHub Actions | `Dockerfile`, `.github/workflows/ci.yml` | Optional
| **7 – Documentation** | README + usage instructions | `README.md` | Optional

## How to Run Locally (API)
```bash
cd D:\Development\DemoAI\api\UserService
# Apply migrations (requires SQL Server or LocalDB)
dotnet ef database update
# Run the API
dotnet run
```
The Swagger UI is available at `https://localhost:5001/swagger`.

## How to Run Locally (Angular)
```bash
cd D:\Development\DemoAI\client
npm install
ng serve --open
```
It will connect to the API on port 4200 via proxy configured in `proxy.conf.json`.

---
Feel free to ask for any adjustments or next steps!