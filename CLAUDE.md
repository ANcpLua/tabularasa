# tabularasa — Agent Contract (Claude Code)

Clean-slate C#/.NET workspace (Blazor + ASP.NET Core + Raw SQL/Dapper, no Entity Framework) backed by a
replaceable local test database (Podman/Docker) and private Forgejo hosting.

## Operating rules

1. **Read-only on any legacy codebase ("mud").** Never edit, refactor, or run `dotnet build` on a broken
   legacy checkout. Ignore comments; derive facts from real code paths, SQL queries, `.xaml` files, and
   read-only `ref` (`RefTrace`) inspection of compiled DLLs, always citing `file:line`.
2. **Clean-room new code.** Keep `Tabularasa.Domain` pure (zero database or UI dependencies). Prefer KISS,
   SOLID, interface-centered C# with zero compiler/analyzer warnings (`TreatWarningsAsErrors=true`).
3. **No Entity Framework.** Data access uses parameterized Raw SQL + Dapper over `IDbConnectionFactory`
   and idempotent numbered `.sql` files in `sql/migrations/` + `sql/seed/`.
4. **Never commit secrets or real company/customer data.** Only synthetic test data belongs in `sql/seed/`.
5. **Private Forgejo only — never push private work to public GitHub.** Before the first push in any clone,
   run `git remote -v` and confirm `origin` points to the private Forgejo server (and `vorlage` has push
   blocked to `GESPERRT-oeffentliches-GitHub`). `docs/ist-inventar/` and anything derived from a legacy
   codebase never leave private Forgejo.
6. **CHANGELOG & Forgejo Wiki.** Keep `CHANGELOG.md` capped at 10 entries (FIFO: prepend newest, drop oldest
   past 10 via `python scripts/release.py`) and mirror key team docs to the repository's Forgejo Wiki.

# Additional Instructions
- git workflow @docs/git-instructions.md

# Individual Preferences
- @~/.claude/my-project-instructions.md (Claude asks once on first launch whether to load this file; declining keeps it off without asking again)
- Project-specific personal notes for Claude Code go in `CLAUDE.local.md` (auto-loaded by Claude Code and `.gitignore`d). For Antigravity (`agy`), personal preferences belong in `~/.gemini/GEMINI.md` (loaded globally outside the repository).
