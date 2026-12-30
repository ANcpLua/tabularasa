"""Unit and git-integration tests for scripts/release.py and remote push-lock safety."""
from __future__ import annotations

import importlib.util
import pathlib
import subprocess
import sys
import tempfile
import unittest

REPO_ROOT = pathlib.Path(__file__).resolve().parents[1]
SCRIPT_PATH = REPO_ROOT / "scripts" / "release.py"

spec = importlib.util.spec_from_file_location("release", SCRIPT_PATH)
assert spec and spec.loader
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class ReleaseLogicTests(unittest.TestCase):
    def test_compute_next_version_handles_bumps_and_rejects_downgrades(self) -> None:
        self.assertEqual(release.compute_next_version("0.0.1", "patch"), "0.0.2")
        self.assertEqual(release.compute_next_version("0.0.1", "minor"), "0.1.0")
        self.assertEqual(release.compute_next_version("0.1.4", "major"), "1.0.0")
        self.assertEqual(release.compute_next_version("0.1.0", "0.2.5"), "0.2.5")

        for bad in ("0.1.0", "0.0.9", "not-a-version"):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    release.compute_next_version("0.1.0", bad)

    def test_is_github_remote_detects_https_and_ssh_and_allows_private_forgejo(self) -> None:
        for gh_url in (
            "https://github.com/ANcpLua/tabularasa.git",
            "https://GitHub.com/ANcpLua/tabularasa",
            "git@github.com:ANcpLua/tabularasa.git",
            "ssh://git@github.com/ANcpLua/tabularasa.git",
            "https://enterprise.github.com/org/repo.git",
        ):
            with self.subTest(url=gh_url):
                self.assertTrue(release.is_github_remote(gh_url))

        for non_gh in (
            "https://forgejo.internal/team/app.git",
            "git@forgejo.internal:team/app.git",
            "http://127.0.0.1:3000/org/app.git",
            "GESPERRT-oeffentliches-GitHub",
        ):
            with self.subTest(url=non_gh):
                self.assertFalse(release.is_github_remote(non_gh))

    def test_changelog_fifo_evicts_oldest_and_keeps_unreleased_and_history(self) -> None:
        text = ""
        evicted_all: list[str] = []
        for idx in range(1, 13):
            ver = f"0.{idx}.0"
            block = release.format_release_block(ver, f"2026-12-{idx:02d}", {"Added": [f"Slice {idx}"]})
            text, evicted = release.update_changelog_text(text, block, max_entries=10)
            evicted_all.extend(evicted)

        self.assertEqual(evicted_all, ["0.1.0", "0.2.0"])
        self.assertIn("## [Unreleased]", text)
        self.assertIn("## History", text)
        self.assertIn("## [0.12.0]", text)
        self.assertIn("## [0.3.0]", text)
        self.assertNotIn("## [0.2.0]", text)
        self.assertNotIn("## [0.1.0]", text)

        # Duplicate version is rejected loudly.
        dup = release.format_release_block("0.12.0", "2026-12-29", {"Fixed": ["Dup"]})
        with self.assertRaises(ValueError):
            release.update_changelog_text(text, dup, max_entries=10)


class ReleaseCliGitTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="tabularasa-release-")
        self.addCleanup(self._tmp.cleanup)
        self.repo = pathlib.Path(self._tmp.name)
        self._git("init", "-b", "main")
        self._git("config", "user.name", "Test User")
        self._git("config", "user.email", "test@example.invalid")
        (self.repo / "VERSION").write_text("0.0.1\n", encoding="utf-8")
        (self.repo / "CHANGELOG.md").write_text(
            (REPO_ROOT / "CHANGELOG.md").read_text(encoding="utf-8"),
            encoding="utf-8",
        )
        self._git("add", "VERSION", "CHANGELOG.md")
        self._git("commit", "-m", "initial")

    def _git(self, *args: str, cwd: pathlib.Path | None = None, check: bool = True) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            ["git", "--no-pager", "-C", str(cwd or self.repo), *args],
            check=check,
            capture_output=True,
            text=True,
        )

    def _run(self, *args: str, repo: pathlib.Path | None = None) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(SCRIPT_PATH), "--repo", str(repo or self.repo), *args],
            capture_output=True,
            text=True,
            check=False,
        )

    def test_dry_run_and_dirty_guard_and_real_tag(self) -> None:
        # Dry run writes nothing.
        dry = self._run("--bump", "minor", "--section", "Added", "--item", "First slice", "--dry-run")
        self.assertEqual(dry.returncode, 0, dry.stderr)
        self.assertEqual((self.repo / "VERSION").read_text(encoding="utf-8").strip(), "0.0.1")

        # Dirty working tree blocks release by default.
        (self.repo / "untracked.txt").write_text("wip", encoding="utf-8")
        dirty = self._run("--bump", "minor", "--section", "Added", "--item", "First slice")
        self.assertEqual(dirty.returncode, 1)
        (self.repo / "untracked.txt").unlink()

        # Real release updates VERSION + CHANGELOG.md, commits, and creates annotated tag v0.1.0.
        cut = self._run(
            "--bump", "minor",
            "--section", "Added",
            "--item", "First vertical slice",
            "--date", "2026-12-29",
        )
        self.assertEqual(cut.returncode, 0, cut.stderr)
        self.assertEqual((self.repo / "VERSION").read_text(encoding="utf-8").strip(), "0.1.0")
        changelog = (self.repo / "CHANGELOG.md").read_text(encoding="utf-8")
        self.assertIn("## [0.1.0] - 2026-12-29", changelog)
        self.assertIn("- First vertical slice", changelog)
        self.assertEqual(self._git("tag", "--list").stdout.strip(), "v0.1.0")
        self.assertEqual(self._git("cat-file", "-t", "v0.1.0").stdout.strip(), "tag")

        # Status reflects the new tag with 0 commits since tag.
        status = self._run("--status")
        self.assertEqual(status.returncode, 0, status.stderr)
        self.assertIn("Last tag: v0.1.0", status.stdout)
        self.assertIn("Commits since tag (0):", status.stdout)

    def test_push_blocks_github_origin_without_public_flag_and_leaves_repo_clean(self) -> None:
        self._git("remote", "add", "origin", "https://github.com/ANcpLua/tabularasa.git")
        blocked = self._run("--bump", "patch", "--section", "Fixed", "--item", "Should block", "--push")
        self.assertEqual(blocked.returncode, 1)
        self.assertIn("github.com", blocked.stderr.lower())
        self.assertIn("--public", blocked.stderr)
        # Guard ran before mutating files or creating a tag.
        self.assertEqual((self.repo / "VERSION").read_text(encoding="utf-8").strip(), "0.0.1")
        self.assertEqual(self._git("tag", "--list").stdout.strip(), "")

    def test_fresh_clone_with_vorlage_lock_blocks_push_and_allows_fetch_and_private_origin(self) -> None:
        with tempfile.TemporaryDirectory(prefix="tabularasa-clone-") as tmp:
            root = pathlib.Path(tmp)
            template_bare = root / "template.git"
            private_bare = root / "forgejo.git"
            clone_dir = root / "work"

            subprocess.run(["git", "init", "--bare", "-b", "main", str(template_bare)], check=True, capture_output=True)
            subprocess.run(["git", "init", "--bare", "-b", "main", str(private_bare)], check=True, capture_output=True)
            self._git("push", str(template_bare), "main:main")
            subprocess.run(["git", "clone", "-b", "main", str(template_bare), str(clone_dir)], check=True, capture_output=True)
            self._git("config", "user.name", "Test User", cwd=clone_dir)
            self._git("config", "user.email", "test@example.invalid", cwd=clone_dir)

            # Apply the exact two lock lines from README / bootstrap.ps1.
            self._git("remote", "rename", "origin", "vorlage", cwd=clone_dir)
            self._git("remote", "set-url", "--push", "vorlage", "GESPERRT-oeffentliches-GitHub", cwd=clone_dir)

            # Default push and explicit push to vorlage both fail immediately.
            self.assertNotEqual(self._git("push", cwd=clone_dir, check=False).returncode, 0)
            self.assertNotEqual(self._git("push", "vorlage", "main", cwd=clone_dir, check=False).returncode, 0)

            # Fetch from vorlage still works.
            self.assertEqual(self._git("fetch", "vorlage", cwd=clone_dir, check=False).returncode, 0)

            # release.py --push also fails cleanly while no private origin exists.
            no_origin = self._run("--bump", "patch", "--section", "Fixed", "--item", "No origin", "--push", repo=clone_dir)
            self.assertEqual(no_origin.returncode, 1)
            self.assertEqual((clone_dir / "VERSION").read_text(encoding="utf-8").strip(), "0.0.1")

            # Adding private Forgejo origin lets both git push and release.py --push succeed.
            self._git("remote", "add", "origin", str(private_bare), cwd=clone_dir)
            self.assertEqual(self._git("push", "-u", "origin", "main", cwd=clone_dir, check=False).returncode, 0)
            rel = self._run("--bump", "patch", "--section", "Fixed", "--item", "Private release", "--push", repo=clone_dir)
            self.assertEqual(rel.returncode, 0, rel.stderr)
            self.assertIn("v0.0.2", self._git("tag", "--list", cwd=private_bare).stdout)


if __name__ == "__main__":
    unittest.main()
