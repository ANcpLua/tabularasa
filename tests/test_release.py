"""Unit and git-integration tests for scripts/release.py."""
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

    def _git(self, *args: str) -> str:
        res = subprocess.run(
            ["git", "--no-pager", "-C", str(self.repo), *args],
            check=True,
            capture_output=True,
            text=True,
        )
        return res.stdout.strip()

    def _run(self, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(SCRIPT_PATH), "--repo", str(self.repo), *args],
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
        self.assertEqual(self._git("tag", "--list"), "v0.1.0")
        self.assertEqual(self._git("cat-file", "-t", "v0.1.0"), "tag")

        # Status reflects the new tag with 0 commits since tag.
        status = self._run("--status")
        self.assertEqual(status.returncode, 0, status.stderr)
        self.assertIn("Last tag: v0.1.0", status.stdout)
        self.assertIn("Commits since tag (0):", status.stdout)


if __name__ == "__main__":
    unittest.main()
