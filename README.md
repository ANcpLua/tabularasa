# tabularasa

Clean-slate starter and playbook for moving from a broken legacy codebase ("mud") to a clean C#/.NET
application (**Blazor + ASP.NET Core + Raw SQL/Dapper**, no Entity Framework, replaceable Docker test DB,
private **Forgejo**).

## 3-Phase Playbook (Windows 11 + Antigravity App)

### Phase 0 — Idempotent Windows 11 Bootstrap

On a fresh Windows 11 laptop (`pwsh` is not installed yet and Windows PowerShell 5.1 blocks scripts by default):

```powershell
winget install --id Git.Git -e
# Open a new PowerShell window so git is on PATH
git clone https://github.com/ANcpLua/tabularasa.git
cd tabularasa

# Immediately lock public GitHub template remote and switch origin to your private Forgejo repo
git remote rename origin vorlage
git remote set-url --push vorlage GESPERRT-oeffentliches-GitHub
git remote add origin <Adresse-eures-privaten-Forgejo-Repos>
git remote -v
git push -u origin main

powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap.ps1
# Optional: add Microsoft Kiota or choose Docker Desktop / no container runtime:
# powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap.ps1 -IncludeKiota -ContainerRuntime podman
```

`bootstrap.ps1` also checks `origin` automatically before running `winget` and applies the `vorlage` push lock
itself if you skip the remote commands above. `release.py --push` additionally refuses any `github.com` remote
unless `--public` is passed explicitly. `-ExecutionPolicy Bypass` applies to that single run only. The script
installs `Git`, `PowerShell 7` (`pwsh`), `.NET 11 SDK`, `Python 3`, `uv`, `tea`, `Podman` (free default; pass
`-ContainerRuntime docker|none` to change), and `RefTrace` (`ref`).

Sign in to the **Antigravity App** with your company account and connect `git` / `forge.py` / `tea` to private Forgejo.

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

1. Mark each `BR-xxx` (`Übernehmen` / `Neu denken` / `Weglassen`) and fill the lean 12-chapter arc42 target
   architecture under [docs/arc42/README.md](docs/arc42/README.md).
2. Start a clean local test DB:
   ```powershell
   Copy-Item docker\.env.example docker\.env
   podman compose --env-file docker\.env -f docker\compose.mssql.yml up -d
   # Or PostgreSQL / Docker:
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
5. **Strict CI Review ([REVIEW.md](REVIEW.md)):** For week one without pull requests, run the Forgejo plugin's
   `review.py` on every push to `main` so each commit gets a visible red/green status without blocking anyone.
   Start with visibility first, and turn on branch protection (the lock) later once the team wants it.

## Solution Layout

```text
tabularasa/
├── GEMINI.md / CLAUDE.md         # Agent contracts & self-regulating versioning rules
├── REVIEW.md                     # Strict Forgejo CI review rules (read from target branch)
├── VERSION / CHANGELOG.md        # Current version + FIFO-cap-10 changelog
├── scripts/
│   ├── bootstrap.ps1             # Idempotent Windows 11 winget setup
│   └── release.py                # FIFO-10 changelog mutator + VERSION + annotated git tag
├── workflows/discovery-prompt.md # Read-only mud scan prompt (ignores comments)
├── docs/ist-inventar/            # 5 structured legacy-discovery templates
├── docs/arc42/                   # 12 lean arc42 chapters + C4 views + ADR template
├── docker/                       # Local MSSQL & PostgreSQL compose files
├── sql/migrations/ & sql/seed/   # Idempotent Raw SQL schema & synthetic test data
├── src/
│   ├── Tabularasa.Domain/        # Pure domain types + repository ports (zero DB/UI deps)
│   └── Tabularasa.Data/          # Raw SQL + Dapper + SHA-256-checked SQL migration runner
└── tests/
    ├── Tabularasa.Data.Tests/    # MSTest (MTP) integration tests against real SQLite SQL
    └── test_release.py           # Unit tests for scripts/release.py
```
