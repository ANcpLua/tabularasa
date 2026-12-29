# tabularasa

Clean-slate starter and playbook for moving from a broken legacy codebase ("mud") to a clean C#/.NET
application (**Blazor + ASP.NET Core + Raw SQL/Dapper**, no Entity Framework, replaceable Docker test DB,
private **Forgejo**).

## 3-Phase Playbook (Windows 11 + Antigravity App)

### Phase 0 — Idempotent Windows 11 Bootstrap

```powershell
pwsh -File .\scripts\bootstrap.ps1
# Optional: add Microsoft Kiota if external/non-Blazor API clients are needed
pwsh -File .\scripts\bootstrap.ps1 -IncludeKiota
```

Sign in to the **Antigravity App** with your company account and connect `git` / `tea` to private Forgejo.

### Phase 1 — Read-Only Legacy Discovery (No Build, Ignore Comments)

1. Clone the legacy repo into a separate folder — never build or edit it.
2. Run the read-only prompt in [workflows/discovery-prompt.md](workflows/discovery-prompt.md) against that
   folder to populate the five files under `docs/ist-inventar/`:
   - `01-kontext.md` — actors, external systems, auth, interfaces (+ Mermaid diagram)
   - `02-glossar.md` — real domain terms + legacy naming traps
   - `03-workflows.md` — end-to-end business flows
   - `04-geschaeftsregeln.md` — numbered rules (`BR-001`…) with `file:line` and decision column
   - `05-schmerzpunkte.md` — libraries/stack + "do not repeat" anti-patterns for ADRs
3. Commit and push the inventory + diagrams to your private Forgejo repo.

### Phase 2 — Clean-Slate Build & Self-Regulating Releases

1. Mark each `BR-xxx` (`Übernehmen` / `Neu denken` / `Weglassen`) and fill the lean 6-chapter target
   architecture under `docs/arc42/`.
2. Start a clean local test DB:
   ```powershell
   Copy-Item docker\.env.example docker\.env
   docker compose --env-file docker\.env -f docker\compose.mssql.yml up -d
   # Or PostgreSQL:
   # docker compose --env-file docker\.env -f docker\compose.postgres.yml up -d
   ```
3. Build and test the C# solution + release script tests:
   ```powershell
   dotnet test --solution tabularasa.slnx
   python -m unittest discover -s tests
   ```
4. Check release readiness and cut a versioned tag + FIFO-10 `CHANGELOG.md` entry when a milestone lands:
   ```powershell
   python scripts/release.py --status
   python scripts/release.py --bump minor --section Added --item "First vertical slice for work items" --push
   ```

## Solution Layout

```text
tabularasa/
├── GEMINI.md                     # Agent contract & self-regulating versioning rules
├── VERSION / CHANGELOG.md        # Current version + FIFO-cap-10 changelog
├── scripts/
│   ├── bootstrap.ps1             # Idempotent Windows 11 winget setup
│   └── release.py                # FIFO-10 changelog mutator + VERSION + annotated git tag
├── workflows/discovery-prompt.md # Read-only mud scan prompt (ignores comments)
├── docs/ist-inventar/            # 5 structured legacy-discovery templates
├── docs/arc42/                   # 6 lean architecture chapters + ADR template
├── docker/                       # Local MSSQL & PostgreSQL compose files
├── sql/migrations/ & sql/seed/   # Idempotent Raw SQL schema & synthetic test data
├── src/
│   ├── Tabularasa.Domain/        # Pure domain types + repository ports (zero DB/UI deps)
│   └── Tabularasa.Data/          # Raw SQL + Dapper + SHA-256-checked SQL migration runner
└── tests/
    ├── Tabularasa.Data.Tests/    # MSTest (MTP) integration tests against real SQLite SQL
    └── test_release.py           # Unit tests for scripts/release.py
```
