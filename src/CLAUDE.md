# src — C# Architecture Contract

Code under `src/` is pure, mud-free C#/.NET (KISS, SOLID, interface-centered, zero warnings):

- **`Tabularasa.Domain`**: domain models, value objects, and repository/service interfaces only — zero
  database, web, or UI NuGet packages.
- **`Tabularasa.Data`**: parameterized Raw SQL + Dapper over `IDbConnectionFactory`, no Entity Framework,
  idempotent numbered `.sql` migrations under `sql/migrations/`.
- **Tests**: cover every new slice or fix under `tests/` (`MSTest.Sdk` / Microsoft.Testing.Platform) before
  committing.
- **Releases & Changelog**: mutate `CHANGELOG.md` (FIFO cap of 10: drop oldest past 10, prepend newest at top)
  only at milestone cuts via `python scripts/release.py`, not on every commit.

# Additional Instructions
- git workflow @../docs/git-instructions.md

# Individual Preferences
- @~/.claude/my-project-instructions.md
