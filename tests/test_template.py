"""`dotnet new bereich`: the copy of WorkItem is current, bad names are refused, and new areas build and pass their tests."""
from __future__ import annotations

import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

REPO = pathlib.Path(__file__).resolve().parents[1]


def dotnet(*args: str, cwd: pathlib.Path) -> subprocess.CompletedProcess[str]:
    env = os.environ | {"DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "DOTNET_CLI_UI_LANGUAGE": "en"}
    return subprocess.run(["dotnet", *args], cwd=cwd, env=env, capture_output=True, text=True, encoding="utf-8", check=False)


class TemplateTests(unittest.TestCase):
    def setUp(self) -> None:
        folder = tempfile.TemporaryDirectory(prefix="tabularasa-template-", ignore_cleanup_errors=True)
        self.addCleanup(folder.cleanup)
        self.root = pathlib.Path(folder.name).resolve()

    def new_area(self, name: str, plural: str, cwd: pathlib.Path) -> subprocess.CompletedProcess[str]:
        hive = ["--debug:custom-hive", str(self.root / "hive")]  # nothing is installed for the person who runs the test
        if not (self.root / "hive").exists():
            installed = dotnet("new", "install", str(REPO / "templates"), *hive, cwd=self.root)
            self.assertEqual(0, installed.returncode, installed.stdout + installed.stderr)
        return dotnet("new", "bereich", "--name", name, "--plural", plural, *hive, cwd=cwd)

    def test_the_copy_of_work_item_is_current(self) -> None:
        check = subprocess.run(
            [sys.executable, str(REPO / "scripts" / "build_template.py"), "--check"], capture_output=True, text=True, check=False)
        self.assertEqual(0, check.returncode, check.stderr + "Run python scripts/build_template.py")

    def test_a_bad_name_is_refused_and_leaves_no_file(self) -> None:
        refused = [
            ("Händler", "Haendler"), ("Vertrag", "Verträge"), ("kunde", "Kunden"),  # letters
            ("Auftrag", "Order"), ("Auftrag", "ORDER"), ("Auswahl", "Select"),  # the table could not be created
            ("Status", "Zustaende"), ("Foo", "Status"), ("Result", "Results"), ("MyWork", "WorkItems"),  # does not compile
        ]
        for name, plural in refused:
            with self.subTest(name=name, plural=plural):
                empty = pathlib.Path(tempfile.mkdtemp(dir=self.root))
                result = self.new_area(name, plural, empty)
                self.assertNotEqual(0, result.returncode, result.stdout)
                self.assertIn("ASCII-PascalCase", result.stdout + result.stderr)
                self.assertEqual([], [file for file in empty.rglob("*") if file.is_file()])

    def test_new_areas_build_and_pass_their_tests(self) -> None:
        solution = self.root / "solution"
        shutil.copytree(REPO, solution, ignore=shutil.ignore_patterns(".git", "bin", "obj", "TestResults", "*.local.db"))
        areas = [("Kunde", "Kunden", "kunden"), ("WartungsVertrag", "WartungsVertraege", "wartungs-vertraege")]
        program = solution / "src" / "Tabularasa.Api" / "Program.cs"
        for name, plural, route in areas:
            created = self.new_area(name, plural, solution)
            self.assertEqual(0, created.returncode, created.stdout + created.stderr)
            registration = f"builder.Services.Add{plural}();"
            self.assertIn(registration, created.stdout)
            anchor = "builder.Services.AddWorkItems();\n"
            text = program.read_text(encoding="utf-8")
            self.assertIn(anchor, text)
            program.write_text(text.replace(anchor, anchor + registration + "\n"), encoding="utf-8")

            controller = solution / "src" / "Tabularasa.Api" / "Controllers" / f"{plural}Controller.cs"
            self.assertIn(f'[Route("api/{route}")]', controller.read_text(encoding="utf-8"))
            left = [file for file in solution.rglob(f"*{name}*.cs") if re.search(r"(?i)work[ _-]?item", file.read_text(encoding="utf-8"))]
            self.assertEqual([], left, "still names WorkItem")

        tested = dotnet("test", "--solution", "tabularasa.slnx", cwd=solution)  # warnings are errors
        wrong = re.findall(r"^(?:failed (?:.*\n){12}|.*: error .*)", tested.stdout, re.MULTILINE)
        self.assertEqual(0, tested.returncode, "\n".join(wrong) or tested.stdout[-3000:])
        paths = json.loads((solution / "openapi" / "tabularasa.json").read_text(encoding="utf-8"))["paths"]
        self.assertLessEqual({"/api/kunden", "/api/wartungs-vertraege"}, paths.keys())


if __name__ == "__main__":
    unittest.main()
