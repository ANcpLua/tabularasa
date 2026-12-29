# tabularasa — Agent Contract (Antigravity App / agy)

Clean-slate C#/.NET workspace (Blazor + ASP.NET Core + Raw SQL/Dapper, no Entity Framework) backed by a
replaceable local Docker test database and private Forgejo hosting.

## Operating rules

1. **Read-only on any legacy codebase ("mud").** Never edit, refactor, or run `dotnet build` on a broken
   legacy checkout. Ignore all comments (missing or misleading); extract facts exclusively from real code
   paths, types, conditionals, and SQL queries, always citing `file:line`. When legacy projects do not
   compile due to missing proprietary packages, inspect existing compiled DLLs and package APIs read-only
   with `ref` (`RefTrace`: `ref assembly`, `ref reflection`, `ref shapes`, `ref api`).
2. **Clean-room new code.** Do not leak legacy table or column names into `Tabularasa.Domain`. Keep the
   domain pure (zero database or UI packages).
3. **No Entity Framework.** Data access uses parameterized Raw SQL + Dapper over `IDbConnectionFactory`
   and idempotent numbered `.sql` files in `sql/migrations/` + `sql/seed/`.
4. **Never commit secrets or real company/customer data.** Only synthetic test data belongs in `sql/seed/`.
5. **Private Forgejo only — never push private work to public GitHub.** Before the first push in any clone,
   run `git remote -v` and confirm `origin` points to the private Forgejo server (and `vorlage` has push
   blocked to `GESPERRT-oeffentliches-GitHub`). `docs/ist-inventar/` and anything derived from a legacy
   codebase never leave private Forgejo. Use plain `git` locally and the Forgejo plugin (`forge.py` /
   `forgejo-runner`) or `tea` for remote PRs, CI runs, and issues.

## Self-regulating versioning & FIFO-10 changelog contract

Do **not** bump the version or tag on every push. Everyday commits stay untagged.

- `0.0.x` — initial scaffolding before the first vertical slice runs end-to-end.
- `0.X.0` (minor) — a user story / vertical slice is complete, a new module or schema migration lands, or
  substantial code has accumulated since the last tag.
- `0.x.Y` (patch) — bug fixes, SQL/UI polish, or doc/test corrections on an already tagged scope.
- `1.0.0` — first production cutover against the real target database.

**Agent duty:** Run `python scripts/release.py --status` after completing a slice or once >= 5 non-trivial
commits have accumulated since the last tag, and proactively propose the next version (`minor` vs `patch`).
Once approved, cut the release with `python scripts/release.py` (updates `VERSION`, prepends the entry to
`CHANGELOG.md` keeping at most 10 releases via FIFO eviction, commits, tags `vX.Y.Z`, and pushes when
`--push` is passed).

## Additional Instructions

- Git, FIFO-10 changelog, and Forgejo Wiki workflow: [docs/git-instructions.md](docs/git-instructions.md)
- `src/` C# architecture contract: [src/CLAUDE.md](src/CLAUDE.md)

## Individual Preferences

- For Antigravity (`agy`), keep personal preferences and notes in your global `~/.gemini/GEMINI.md`
  (always loaded outside the repository; `agy 1.6.5` does not auto-load `GEMINI.local.md`).
- For Claude Code, project-scoped personal notes go in `CLAUDE.local.md` (auto-loaded and `.gitignore`d),
  and `@~/.claude/my-project-instructions.md` prompts once on first launch (declining keeps it disabled).
