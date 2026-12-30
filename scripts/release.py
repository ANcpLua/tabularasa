#!/usr/bin/env python3
"""Self-regulating release helper for tabularasa.

Updates VERSION, prepends a new Keep-a-Changelog release block into CHANGELOG.md with a
FIFO cap (default: keep the 10 latest releases while preserving `## [Unreleased]` and
`## History`), commits the release, creates an annotated `vX.Y.Z` tag, and optionally pushes.

Cross-platform (Windows 11 / macOS / Linux), Python standard library only.
"""
from __future__ import annotations

import argparse
import datetime
import pathlib
import re
import subprocess
import sys
import urllib.parse

SEMVER_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)$")
VALID_SECTIONS = ("Added", "Changed", "Fixed", "Removed")
RELEASE_BLOCK_RE = re.compile(
    r"<!-- RELEASE START: (?P<ver>[^>]+) -->\n.*?<!-- RELEASE END: (?P=ver) -->",
    flags=re.DOTALL,
)
DEFAULT_HEADER = """# Changelog

All notable changes to this project are documented here.
Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) · Versioning: [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
This file keeps at most the **10 latest releases** (FIFO eviction via `scripts/release.py`); older releases remain available via `git tag` and Forgejo Releases.

## [Unreleased]
"""
DEFAULT_FOOTER = """## History

Older releases evicted past the 10-release cap remain in `git tag` and Forgejo Releases.
"""


def parse_semver(raw: str) -> tuple[int, int, int]:
    cleaned = raw.strip().removeprefix("v")
    match = SEMVER_RE.match(cleaned)
    if not match:
        raise ValueError(f"invalid SemVer version: {raw!r} (expected MAJOR.MINOR.PATCH)")
    return int(match.group(1)), int(match.group(2)), int(match.group(3))


def compute_next_version(current: str, bump: str) -> str:
    major, minor, patch = parse_semver(current)
    if bump == "patch":
        return f"{major}.{minor}.{patch + 1}"
    if bump == "minor":
        return f"{major}.{minor + 1}.0"
    if bump == "major":
        return f"{major + 1}.0.0"
    target = parse_semver(bump)
    if target <= (major, minor, patch):
        raise ValueError(
            f"target version {bump!r} must be strictly greater than current version {current!r}"
        )
    return f"{target[0]}.{target[1]}.{target[2]}"


def format_release_block(
    version: str,
    release_date: str,
    sections: dict[str, list[str]],
) -> str:
    lines = [f"<!-- RELEASE START: {version} -->", f"## [{version}] - {release_date}"]
    non_empty = False
    for section in VALID_SECTIONS:
        items = [item.strip() for item in sections.get(section, []) if item.strip()]
        if not items:
            continue
        non_empty = True
        lines.append("")
        lines.append(f"### {section}")
        lines.append("")
        for item in items:
            prefix = "" if item.startswith("- ") else "- "
            lines.append(f"{prefix}{item}")
    if not non_empty:
        raise ValueError("at least one changelog item is required")
    lines.append(f"<!-- RELEASE END: {version} -->")
    return "\n".join(lines)


def update_changelog_text(
    existing: str,
    new_block: str,
    *,
    max_entries: int = 10,
) -> tuple[str, list[str]]:
    """Prepend `new_block` and FIFO-evict releases beyond `max_entries`.

    Returns `(updated_text, evicted_versions)`.
    """
    if max_entries < 1:
        raise ValueError("max_entries must be >= 1")

    if not existing.strip():
        header = DEFAULT_HEADER.rstrip()
        footer = DEFAULT_FOOTER.rstrip()
        entries: list[tuple[str, str]] = []
    else:
        matches = list(RELEASE_BLOCK_RE.finditer(existing))
        history_match = re.search(r"(?m)^## History\b", existing)

        if matches:
            header = existing[: matches[0].start()].rstrip()
            after_last = existing[matches[-1].end() :].strip()
            footer = after_last if after_last else DEFAULT_FOOTER.rstrip()
            entries = [(m.group("ver").strip(), m.group(0)) for m in matches]
        elif history_match:
            header = existing[: history_match.start()].rstrip()
            footer = existing[history_match.start() :].rstrip()
            entries = []
        else:
            header = existing.rstrip()
            footer = DEFAULT_FOOTER.rstrip()
            entries = []

    new_match = RELEASE_BLOCK_RE.match(new_block)
    if not new_match:
        raise ValueError("new_block must be wrapped in RELEASE START/END markers")
    new_version = new_match.group("ver").strip()
    if any(ver == new_version for ver, _ in entries):
        raise ValueError(f"version {new_version} already exists in CHANGELOG.md")

    combined = [(new_version, new_block), *entries]
    kept = combined[:max_entries]
    evicted = [ver for ver, _ in combined[max_entries:]]

    body = "\n\n".join(block for _, block in kept)
    parts = [header, body]
    if footer:
        parts.append(footer)
    return "\n\n".join(parts) + "\n", evicted


def git(repo: pathlib.Path, *args: str, check: bool = True) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        ["git", "--no-pager", "-C", str(repo), *args],
        capture_output=True,
        text=True,
        check=check,
    )


def is_github_remote(url: str) -> bool:
    """Return True when `url` points to github.com (HTTPS, HTTP, SSH, or SCP syntax)."""
    cleaned = url.strip()
    scp_match = re.match(r"^[^@/\s]+@([^:/\s]+):", cleaned)
    if scp_match:
        host = scp_match.group(1).lower()
    else:
        host = (urllib.parse.urlsplit(cleaned).hostname or "").lower()
    host = host.rstrip(".")
    return host == "github.com" or host.endswith(".github.com")


def check_push_remote(repo: pathlib.Path, *, allow_public: bool = False) -> str:
    """Verify `origin` exists and block accidental pushes to public github.com unless `--public` is set."""
    res = git(repo, "remote", "get-url", "--push", "origin", check=False)
    push_url = res.stdout.strip()
    if res.returncode != 0 or not push_url:
        raise ValueError(
            "remote 'origin' is not configured; add your private Forgejo remote first "
            "(git remote add origin <forgejo-url>)"
        )
    if is_github_remote(push_url) and not allow_public:
        raise ValueError(
            f"refusing to push to public GitHub remote ({push_url}); "
            "repoint 'origin' to your private Forgejo repository or pass --public explicitly"
        )
    return push_url


def release_status(repo: pathlib.Path) -> dict[str, object]:
    version_file = repo / "VERSION"
    current = version_file.read_text(encoding="utf-8").strip() if version_file.exists() else "0.0.0"
    tag_res = git(repo, "describe", "--tags", "--abbrev=0", check=False)
    last_tag = tag_res.stdout.strip() if tag_res.returncode == 0 else None
    rev_range = f"{last_tag}..HEAD" if last_tag else "HEAD"
    log_res = git(repo, "log", rev_range, "--oneline", check=False)
    commits = [line for line in log_res.stdout.splitlines() if line.strip()] if log_res.returncode == 0 else []
    dirty = bool(git(repo, "status", "--porcelain", check=False).stdout.strip())
    return {
        "current_version": current,
        "last_tag": last_tag,
        "commits_since_tag": commits,
        "dirty": dirty,
    }


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Self-regulating FIFO-10 release tool.")
    parser.add_argument("--repo", type=pathlib.Path, default=pathlib.Path(__file__).resolve().parents[1])
    parser.add_argument("--status", action="store_true", help="Show commits since last tag and exit.")
    parser.add_argument("--bump", help="patch | minor | major | explicit X.Y.Z")
    parser.add_argument("--section", default="Added", choices=VALID_SECTIONS)
    parser.add_argument("--item", action="append", default=[], help="Changelog bullet (repeatable).")
    parser.add_argument("--max-entries", type=int, default=10, help="Max releases retained in CHANGELOG.md.")
    parser.add_argument("--date", default=datetime.date.today().isoformat(), help="Release date YYYY-MM-DD.")
    parser.add_argument("--push", action="store_true", help="Push commit and tag to origin.")
    parser.add_argument("--public", action="store_true", help="Explicitly allow --push to a github.com remote.")
    parser.add_argument("--dry-run", action="store_true", help="Preview changes without modifying files or git.")
    parser.add_argument("--allow-dirty", action="store_true", help="Allow running with uncommitted changes.")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    repo = args.repo.resolve()

    if args.status:
        info = release_status(repo)
        commits = info["commits_since_tag"]
        assert isinstance(commits, list)
        print(f"VERSION:  {info['current_version']}")
        print(f"Last tag: {info['last_tag'] or '(none)'}")
        print(f"Dirty:    {'yes' if info['dirty'] else 'no'}")
        print(f"Commits since tag ({len(commits)}):")
        for line in commits[:20]:
            print(f"  {line}")
        if len(commits) >= 5:
            print("Hint: >= 5 commits since last tag — consider cutting a patch or minor release.")
        return 0

    if not args.bump:
        print("release.py: pass --status or --bump patch|minor|major|X.Y.Z", file=sys.stderr)
        return 2

    info = release_status(repo)
    if info["dirty"] and not args.allow_dirty and not args.dry_run:
        print("release.py: working tree has uncommitted changes (commit first or pass --allow-dirty)", file=sys.stderr)
        return 1

    try:
        current = str(info["current_version"])
        next_ver = compute_next_version(current, args.bump)
        tag_name = f"v{next_ver}"

        if git(repo, "rev-parse", "-q", "--verify", f"refs/tags/{tag_name}", check=False).returncode == 0:
            raise ValueError(f"tag {tag_name} already exists")

        if args.push and not args.dry_run:
            check_push_remote(repo, allow_public=args.public)

        block = format_release_block(next_ver, args.date, {args.section: args.item})
        changelog_path = repo / "CHANGELOG.md"
        existing = changelog_path.read_text(encoding="utf-8") if changelog_path.exists() else ""
        updated, evicted = update_changelog_text(existing, block, max_entries=args.max_entries)
    except ValueError as err:
        print(f"release.py: {err}", file=sys.stderr)
        return 1

    if args.dry_run:
        print(f"[dry-run] {current} -> {next_ver} (tag {tag_name}, evicted={evicted})")
        print(block)
        return 0

    (repo / "VERSION").write_text(f"{next_ver}\n", encoding="utf-8")
    changelog_path.write_text(updated, encoding="utf-8")

    git(repo, "add", "VERSION", "CHANGELOG.md")
    git(repo, "commit", "-m", f"release: {tag_name}")
    git(repo, "tag", "-a", tag_name, "-m", f"Release {tag_name}")
    if args.push:
        git(repo, "push", "origin", "HEAD", tag_name)

    msg = f"released {tag_name}"
    if evicted:
        msg += f" (evicted from CHANGELOG.md: {', '.join(evicted)})"
    print(msg)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
