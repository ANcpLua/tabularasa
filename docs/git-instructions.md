# Git, Changelog, and Forgejo Wiki Workflow

## Everyday commits (no PR overhead by default)

- Keep commits small, focused, and green locally (`dotnet test --solution tabularasa.slnx --configuration Release`)
  before pushing directly to `main`. (Open a feature branch + Forgejo pull request whenever you want explicit
  review on a larger change.)
- Right after pushing, watch CI with `python forge.py read wait` (from the `forgejo` skill). Automated review
  rules live in [REVIEW.md](../REVIEW.md) (start with push-status visibility on `main`, add branch protection later).
- Never commit secrets, connection strings, real customer/company data, or per-developer `*.local.md` memory files.

## Self-regulating SemVer & FIFO-10 `CHANGELOG.md`

Do **not** tag or mutate `CHANGELOG.md` on every push. Everyday commits stay untagged.

- `0.0.x` — initial scaffolding before the first vertical slice runs end-to-end.
- `0.X.0` (minor) — a user story / vertical slice is complete, a schema migration lands, or substantial code
  accumulates since the last tag.
- `0.x.Y` (patch) — bug fixes, SQL/UI polish, or doc/test fixes on an already tagged scope.
- `1.0.0` — first production cutover against the real target database.

When a release cut is due (`python scripts/release.py --status` after a slice or >= 5 non-trivial commits):

```powershell
python scripts/release.py --bump minor --section Added --item "Short summary of the change" --push
```

`scripts/release.py` prepends the newest release at the top of `CHANGELOG.md` and evicts the oldest entry
once the file exceeds **10 releases** (FIFO cap; older releases remain in Git tags and Forgejo Releases).

## Forgejo Wiki

Forgejo provides a Git-backed Wiki with native Mermaid rendering for every repository. After updating
architecture (`docs/arc42/`), legacy inventory (`docs/ist-inventar/`), or cutting a release in `CHANGELOG.md`,
sync the summary to the repository's Forgejo Wiki:

- **Via `forge.py` (Forgejo plugin, recommended):**
  ```powershell
  python forge.py write wiki Changelog --file CHANGELOG.md
  ```
  Creates, updates, or leaves the page untouched when unchanged. Full wiki reference:
  `skills/forgejo/references/wiki.md` in the Forgejo plugin.
- **Via Git:** `git clone <forgejo-repo-url>.wiki.git` (offline-friendly, full Git history).
