# DiffWatch

overview (write up)

### Tech Stack

- **Backend & Workers:** .NET 10, ASP.NET Core Minimal APIs, SignalR (`/hubs/watch-updates`)
- **Frontend:** Blazor WebAssembly (.NET 10) hosted by `DiffWatch.Server`
- **Database:** PostgreSQL 17, EF Core + Npgsql (code-first migrations + `FOR UPDATE SKIP LOCKED` worker claims)
- **Capture & Diffing (planned):** `Microsoft.Playwright` (Chromium), `SixLabors.ImageSharp`, `DiffPlex`
- **Alerting (planned):** `MailKit` (SMTP)
- **Testing:** xUnit v3, `Testcontainers.PostgreSql` (Microsoft.Testing.Platform runner)

## Solution Layout

```text
DiffWatch.slnx
├── src/
│   ├── DiffWatch.Server   # ASP.NET Core API, SignalR hub, EF Core DbContext & migrations, Blazor host
│   ├── DiffWatch.Client   # Blazor UI
│   └── DiffWatch.Shared   # Shared domain enums and contracts
└── tests/
    └── DiffWatch.Tests    # Unit tests and Testcontainers PostgreSQL integration tests
```

## Prerequisites

- **Docker** and **Docker Compose** (for running the app and PostgreSQL)
- **.NET 10 SDK** *(optional — only needed to build or run tests directly outside Docker)*

## Configuration

Copy `.env.example` to `.env` and fill in your values. The server validates required options on startup and fails fast if any required value is missing or invalid.

```bash
cp .env.example .env
```

## Quick Start (Docker Compose)

```bash
cp .env.example .env
# Edit .env with your desired credentials/SMTP settings
docker compose up --build
```

- Web UI: <http://localhost:8080>
- Health endpoint (verifies database connectivity): <http://localhost:8080/api/health>

Database migrations run automatically on server startup before serving requests.

To stop and clean up containers (add `-v` to wipe database and snapshot volumes):

```bash
docker compose down
```
