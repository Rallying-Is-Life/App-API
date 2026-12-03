# App-API — Development Instructions

**Repository:** `App-API`  
**Role:** Public rally data API + self-service user profile  
**BDH Context:** See root `AGENTS.md` and BDH documents

---

## Application Overview

| Aspect | Detail |
|--------|--------|
| **Framework** | ASP.NET Core 10 Web API |
| **Auth** | Entra/CIAM JWT Bearer; `[AllowAnonymous]` on public endpoints |
| **Storage** | Azure Table Storage (read + profile writes to `tblPeople`) |
| **Clients** | App-FrontEnd (HTTP), public API consumers |
| **Deploy** | Azure Web App Linux (`dev-rallyingislife-api` / `rallyingislife-api`) |

---

## Key Architecture Constraints

1. **Independent Table Storage access** — App-API and App-Admin share the same 14 tables but define entities independently. No shared library. See BDH: [[ARCHITECTURE.md]] §Storage Model.
2. **App-FrontEnd consumes via HTTP only** — Never add direct storage access here for FE consumption.
3. **No App-Admin → App-API calls** — Leaderboard recomputation happens in App-Admin directly on Table Storage.
4. **Per-request `TableClient` is a known issue** — See ROADMAP R-11 (centralize via `TableClientFactory`).
5. **Full-table scans on public endpoints** — `/cars`, `/clubs`, `/rallies`, `/stats` load entire tables. See ROADMAP R-13.

---

## Project Structure

```
App-API/
├── Controllers/          # API endpoints (19 controllers)
├── Models/               # Table entities + response DTOs
├── Authorization/        # ScopePolicy / ScopeHandler
├── Program.cs            # Entry point, auth config, middleware
├── App-API.csproj        # Project file (net10.0)
└── appsettings*.json     # Logging only (no secrets)
```

### Controllers (Public Endpoints — `[AllowAnonymous]`)
- `RalliesController` — `/rallies` (paged)
- `ClubsController` — `/clubs` (paged)
- `CarsController` — `/cars` (paged, search) — **returns `CarTableEntity` with VIN**
- `RallyProfilesController` — `/profiles/rally`, `/profiles/rally/stages`, `/profiles/stage`
- `CarProfileController` — `/profiles/car`
- `ClubProfilesController` — `/profiles/club`
- `PersonProfileController` — `/profiles/person`
- `RescueProfilesController` / `RecoveryProfilesController` — `/profiles/rescue|recovery`
- `EntriesController` — `/entries/seeded|unseeded`, `/helpneeded/cars`
- `LeaderboardController` — `/leaderboard`, `/leaderboard/entrant`, `/leaderboard/stage`, `/leaderboard/retirements`
- `RescueController` / `RecoveryController` — `/rescue`, `/recovery`
- `PeopleController` — `/people`
- `StatsController` — `/stats`

### Protected Endpoints
- `UserProfileController` — `GET/PATCH /api/userprofile` (`[Authorize]`, uses token `oid`)

---

## Authentication & Authorization

### JWT Bearer Configuration (`Program.cs:15-63`)
- **Authority:** Entra ID (`login.microsoftonline.com`) or CIAM (`{tenant}.ciamlogin.com`)
- **Valid Issuers:** Entra ID authority or CIAM `{tenantId}.ciamlogin.com/{tenantId}/v2.0`
- **Audiences:** `Auth__Audience`, `Auth__ClientId`, `ClientID` (distinct, case-insensitive)
- **Scope Validation:** Custom `ScopePolicy`/`ScopeHandler` checks `scp` claim for `Api.Read`/`Api.Write` (bare or URI-suffixed)

### Policies (`Program.cs:55-63`)
- `Read` — requires `Api.Read` scope
- `Write` — requires `Api.Write` scope
- **Fallback Policy:** Authenticated + `Api.Read` scope

### Known Gap
- `UserProfileController` has `[Authorize]` but **no explicit scope requirement** — relies on fallback policy. See ROADMAP R-14 / TECHNICAL_BASELINE §4.10.

---

## Storage Access Patterns

### Table Client Creation (Current — Per Request)
```csharp
var client = new TableClient(
    new Uri(Environment.GetEnvironmentVariable("azureStorageUri")),
    TableNames.tblRallyDetails,
    new DefaultAzureCredential());
```

### Required Environment Variables
| Variable | Purpose |
|----------|---------|
| `azureStorageUri` | Table Storage endpoint (e.g., `https://<account>.table.core.windows.net`) |
| `TenantID` / `Auth__TenantId` | Entra/CIAM tenant |
| `ClientID` / `Auth__ClientId` / `Auth__Audience` | API audience/client ID |
| `ClientSecret` / `Auth__ClientSecret` | Client secret (for Microsoft.Identity.Web mapping) |
| `CiamTenantName` | CIAM tenant subdomain (optional) |
| `feRallyingIsLifeBaseURL` | CORS origin for App-FrontEnd |

### Partition/Row Key Conventions (Verified)
| Table | Partition Key | Row Key | Notes |
|-------|--------------|---------|-------|
| `tblRallyDetails` | `rallyOverview` | Rally ID | Queried by RowKey only (no PK filter) |
| `tblRallyStages` | Rally ID | `stage-XXX` | |
| `tblEventEntries` | Rally ID | Entrant GUID | |
| `tblStageResults` | Rally ID | `entrantID_stageSeq_type` | StageSequence parsed in memory |
| `tblRallyLeaderboard` | Rally ID | Entrant GUID | |
| `tblCars` | `car` | Car GUID | |
| `tblPeople` | `personOverview` / GUID | Person ID / Entra OID | User profile uses GUID partition |
| `tblClubDetails` | `clubOverview` | Club ID | |
| `tblRescueRecoveryUnits` | `rescueUnit` / `recoveryUnit` | Unit ID | Two entity types |

---

## Known Issues (from Technical Baseline)

| Issue | Classification | Reference |
|-------|----------------|-----------|
| VIN exposed on public `/cars` | **Verified Fact** + **Potential Vulnerability** | §4.2, R-02/R-03 |
| Full-table scans on public endpoints | **Architectural Risk** + **Potential Vulnerability** | A-06, R-13 |
| RowKey-only filters on `tblRallyDetails` | **Verified Fact** | §2.3 |
| Per-request `TableClient` construction | **Engineering Improvement** | A-04, R-11 |
| N+1 queries (People, Leaderboard) | **Engineering Improvement** | A-05, R-12 |
| OData filter string interpolation | **Potential Vulnerability** | §4.5, R-08 |
| Inconsistent error contracts | **Engineering Improvement** | A-08, R-14 |
| No automated tests | **Engineering Improvement** | A-07, R-21 |
| No API versioning | **Architectural Risk** | A-03 |

---

## Development Commands

```bash
# Restore
dotnet restore App-API.slnx

# Build
dotnet build App-API.slnx -c Release

# Publish
dotnet publish App-API.csproj -c Release -o ./publish

# Format (once .editorconfig exists)
dotnet format App-API.slnx --verify-no-changes

# Run locally
dotnet run --project App-API.csproj
```

---

## Testing (Not Yet Implemented)

See ROADMAP R-21. Priority areas:
- Leaderboard calculation logic
- OData filter escaping
- Authentication scope policies
- DTO serialization contracts
- Table query filter builders

---

## Deployment

| Environment | Branch | App Service | Slot |
|-------------|--------|-------------|------|
| Development | `Development` | `dev-rallyingislife-api` | Production |
| Production | `main` | `rallyingislife-api` | Production |

Workflow: `.github/workflows/development_dev-rallyingislife-api.yml` / `main_rallyingislife-api.yml`

---

## Links

- Root `AGENTS.md` — Common workflow and standards
- BDH: [[ARCHITECTURE.md]] — Data flows and storage model
- BDH: [[TECHNICAL_BASELINE.md]] — Classified findings
- BDH: [[ROADMAP.md]] — Prioritised recommendations