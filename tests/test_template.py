"""Unit and end-to-end tests for scripts/build_template.py and templates/bereich."""
from __future__ import annotations

import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

REPO_ROOT = pathlib.Path(__file__).resolve().parents[1]
BUILD_SCRIPT = REPO_ROOT / "scripts" / "build_template.py"
TEMPLATES_DIR = REPO_ROOT / "templates"

COPY_IGNORE_NAMES = frozenset({
    ".git",
    "bin",
    "obj",
    "TestResults",
    ".vs",
    "__pycache__",
})

FOREIGN_HARDCODED_MIGRATION_ASSERT = (
    'Assert.AreSequenceEqual(["001_init.sql", "002_work_item_version.sql"], firstRun);'
)


def copy_solution_to(dest: pathlib.Path) -> None:
    """Copy the repository without build outputs or .git so tests run in isolation."""
    def ignore(_src: str, names: list[str]) -> set[str]:
        return {name for name in names if name in COPY_IGNORE_NAMES or name.endswith(".sqlite")}

    shutil.copytree(REPO_ROOT, dest, ignore=ignore, dirs_exist_ok=True)


def run_build_template(repo: pathlib.Path, *extra_args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, str(BUILD_SCRIPT), "--repo", str(repo), *extra_args],
        capture_output=True,
        text=True,
        check=False,
    )


def run_dotnet(args: list[str], *, cwd: pathlib.Path, heavy: bool = False) -> subprocess.CompletedProcess[str]:
    heavy_bin = shutil.which("heavy") if heavy else None
    cmd = [heavy_bin, "dotnet", *args] if heavy_bin else ["dotnet", *args]
    env = os.environ.copy()
    env.setdefault("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
    env.setdefault("DOTNET_NOLOGO", "1")

    for attempt in range(6):
        result = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True, check=False, env=env)
        if heavy_bin and result.returncode == 75 and attempt < 5:
            time.sleep(2)
            continue
        return result
    return result  # pragma: no cover


def install_template_in_hive(templates_dir: pathlib.Path, hive_dir: pathlib.Path, cwd: pathlib.Path) -> None:
    res = run_dotnet(
        ["new", "install", str(templates_dir), "--debug:custom-hive", str(hive_dir)],
        cwd=cwd,
        heavy=False,
    )
    if res.returncode != 0:
        raise AssertionError(f"dotnet new install failed (rc={res.returncode}):\n{res.stdout}\n{res.stderr}")


class TemplateGeneratorTests(unittest.TestCase):
    def test_check_exits_zero_when_synced_and_one_on_drift(self) -> None:
        """Turns red if templates/bereich drifts from WorkItem or --check fails to catch edits."""
        live_check = run_build_template(REPO_ROOT, "--check")
        self.assertEqual(live_check.returncode, 0, f"{live_check.stdout}\n{live_check.stderr}")

        with tempfile.TemporaryDirectory(prefix="tabularasa-tmpl-drift-") as raw_tmp:
            tmp_repo = pathlib.Path(raw_tmp).resolve()
            copy_solution_to(tmp_repo)

            # Mutate the living exemplar without regenerating templates/bereich.
            work_item = tmp_repo / "src" / "Tabularasa.Domain" / "WorkItem.cs"
            work_item.write_text(
                work_item.read_text(encoding="utf-8") + "\n// exemplar drift\n",
                encoding="utf-8",
            )
            drift = run_build_template(tmp_repo, "--check")
            self.assertEqual(drift.returncode, 1, "expected --check to fail after WorkItem.cs drifted")
            self.assertIn("DRIFT: src/Tabularasa.Domain/WorkItem.cs", drift.stderr)

            # Regenerating fixes drift; an extra stale file inside templates/bereich also fails --check.
            regen = run_build_template(tmp_repo)
            self.assertEqual(regen.returncode, 0, regen.stderr)
            self.assertEqual(run_build_template(tmp_repo, "--check").returncode, 0)

            stale = tmp_repo / "templates" / "bereich" / "src" / "Tabularasa.Domain" / "Stale.cs"
            stale.write_text("// stale\n", encoding="utf-8")
            extra_drift = run_build_template(tmp_repo, "--check")
            self.assertEqual(extra_drift.returncode, 1)
            self.assertIn("EXTRA: src/Tabularasa.Domain/Stale.cs", extra_drift.stderr)

    def test_generator_discovers_new_slice_files_and_fails_loudly_on_unhandled_references(self) -> None:
        """Turns red if new WorkItem files/migrations are ignored or hidden WorkItem files are silently dropped."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-tmpl-evo-") as raw_tmp:
            tmp_repo = pathlib.Path(raw_tmp).resolve()
            copy_solution_to(tmp_repo)

            # 1. A newly added WorkItem*.cs file and a new ALTER TABLE migration are picked up automatically.
            extra_slice = tmp_repo / "src" / "Tabularasa.Domain" / "WorkItemNote.cs"
            extra_slice.write_text(
                "namespace Tabularasa.Domain;\n\npublic sealed record WorkItemNote(string Text);\n",
                encoding="utf-8",
            )
            extra_mig = tmp_repo / "sql" / "migrations" / "003_work_item_note.sql"
            extra_mig.write_text(
                "ALTER TABLE work_items ADD note VARCHAR(500) NULL;\n",
                encoding="utf-8",
            )

            regen = run_build_template(tmp_repo)
            self.assertEqual(regen.returncode, 0, regen.stderr)
            self.assertTrue(
                (tmp_repo / "templates" / "bereich" / "src" / "Tabularasa.Domain" / "WorkItemNote.cs").is_file()
            )
            tmpl_sql = (
                tmp_repo / "templates" / "bereich" / "sql" / "migrations" / "MIGRATION_STAMP_work_items.sql"
            ).read_text(encoding="utf-8")
            self.assertIn("note VARCHAR(500) NULL", tmpl_sql)

            # 2. A file referencing WorkItem without 'WorkItem' in its filename must fail loudly.
            hidden = tmp_repo / "src" / "Tabularasa.Application" / "HiddenHelper.cs"
            hidden.write_text(
                "using Tabularasa.Domain;\nnamespace Tabularasa.Application;\n"
                "internal static class HiddenHelper { public static string Describe(WorkItem i) => i.Code; }\n",
                encoding="utf-8",
            )
            failed = run_build_template(tmp_repo)
            self.assertEqual(failed.returncode, 1, "expected unhandled WorkItem-coupled file to fail loudly")
            self.assertIn("HiddenHelper.cs", failed.stderr)
            hidden.unlink()

            # 3. Changing a Kiota test method in WorkItemsApiTests.cs must fail loudly rather than drift silently.
            api_tests = tmp_repo / "tests" / "Tabularasa.Api.Tests" / "WorkItemsApiTests.cs"
            original_api = api_tests.read_text(encoding="utf-8")
            api_tests.write_text(
                original_api.replace('Title = "Erfassen"', 'Title = "Geaendert"'),
                encoding="utf-8",
            )
            kiota_drift = run_build_template(tmp_repo)
            self.assertEqual(kiota_drift.returncode, 1, "expected modified Kiota API test to fail loudly")
            self.assertIn("AWorkItem_IsCreatedReadMovedAndDeleted", kiota_drift.stderr)
            api_tests.write_text(original_api, encoding="utf-8")

            # 4. If WorkItemsRegistration.cs lives in src/Tabularasa.Api/, it is copied directly and loose
            #    Program.cs registrations fail loudly.
            reg_src = tmp_repo / "src" / "Tabularasa.Api" / "WorkItemsRegistration.cs"
            reg_src.write_text(
                "using Tabularasa.Application;\nusing Tabularasa.Data;\nusing Tabularasa.Domain;\n\n"
                "namespace Tabularasa.Api;\n\n"
                "internal static class WorkItemsRegistration\n{\n"
                "    public static IServiceCollection AddWorkItems(this IServiceCollection services)\n"
                "    {\n"
                "        services.AddSingleton<IWorkItemRepository, WorkItemRepository>();\n"
                "        services.AddSingleton<IWorkItemService, WorkItemService>();\n"
                "        return services;\n"
                "    }\n}\n",
                encoding="utf-8",
            )
            program = tmp_repo / "src" / "Tabularasa.Api" / "Program.cs"
            original_program = program.read_text(encoding="utf-8")
            # Leaving the old AddSingleton lines alongside WorkItemsRegistration.cs fails loudly.
            loose = run_build_template(tmp_repo)
            self.assertEqual(loose.returncode, 1, "expected loose WorkItem lines in Program.cs to fail loudly")
            self.assertIn("Loose WorkItem registration", loose.stderr)

            updated_program = original_program.replace(
                "builder.Services.AddSingleton<IWorkItemRepository, WorkItemRepository>();\n"
                "builder.Services.AddSingleton<IWorkItemService, WorkItemService>();",
                "builder.Services.AddWorkItems();",
            )
            program.write_text(updated_program, encoding="utf-8")
            clean_reg = run_build_template(tmp_repo)
            self.assertEqual(clean_reg.returncode, 0, clean_reg.stderr)

            # 5. Unsupported SQL statement (e.g. UPDATE work_items) in a migration fails loudly.
            bad_mig = tmp_repo / "sql" / "migrations" / "004_work_item_datafix.sql"
            bad_mig.write_text("UPDATE work_items SET status = 'Done';\n", encoding="utf-8")
            bad_sql = run_build_template(tmp_repo)
            self.assertEqual(bad_sql.returncode, 1, "expected unsupported SQL statement to fail loudly")
            self.assertIn("004_work_item_datafix.sql", bad_sql.stderr)


class TemplateInstantiationTests(unittest.TestCase):
    def test_umlauts_and_invalid_names_fail_with_hint_and_create_no_files(self) -> None:
        """Turns red if umlauts, eszett, lowercase names, or missing --plural silently write broken files."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-tmpl-invalid-") as raw_tmp:
            tmp_root = pathlib.Path(raw_tmp).resolve()
            hive = tmp_root / "hive"
            install_template_in_hive(TEMPLATES_DIR, hive, tmp_root)

            bad_cases = [
                ("umlaut_in_name", ["--name", "Händler", "--plural", "Haendler"], "Umlaute"),
                ("umlaut_in_plural", ["--name", "WartungsVertrag", "--plural", "WartungsVerträge"], "Umlaute"),
                ("eszett_in_name", ["--name", "Straße", "--plural", "Strassen"], "Umlaute"),
                ("lowercase_start", ["--name", "kunde", "--plural", "kunden"], "ASCII-PascalCase"),
                ("missing_name_in_lowercase_dir", ["--plural", "Kunden"], "ASCII-PascalCase"),
                ("missing_plural", ["--name", "Kunde"], "plural"),
            ]
            for case_id, extra_args, expected_hint in bad_cases:
                with self.subTest(case=case_id):
                    out_dir = tmp_root / case_id
                    out_dir.mkdir()
                    res = run_dotnet(
                        ["new", "bereich", *extra_args, "--debug:custom-hive", str(hive)],
                        cwd=out_dir,
                        heavy=False,
                    )
                    self.assertNotEqual(res.returncode, 0, f"{case_id} unexpectedly succeeded:\n{res.stdout}")
                    combined = res.stdout + "\n" + res.stderr
                    self.assertIn(expected_hint, combined)
                    written = [p for p in out_dir.rglob("*") if p.is_file()]
                    self.assertEqual(written, [], f"{case_id} should not write files, wrote: {written}")

    def test_generated_simple_multiword_and_sql_keyword_slices_build_and_pass_tests(self) -> None:
        """Turns red if generated slices fail to compile without warnings, misname routes/tables/codes,
        break on SQL keywords like Order, omit registration output, or fail any layer's tests."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-tmpl-e2e-") as raw_tmp:
            tmp_root = pathlib.Path(raw_tmp).resolve()
            solution_dir = tmp_root / "solution"
            hive = tmp_root / "hive"
            copy_solution_to(solution_dir)
            install_template_in_hive(solution_dir / "templates", hive, solution_dir)

            slices = [
                ("Kunde", "Kunden", "kunde", "kunden", "kunden"),
                ("WartungsVertrag", "WartungsVertraege", "wartungs_vertrag", "wartungs_vertraege", "wartungs-vertraege"),
                ("Order", "Order", "order", "order", "order"),
            ]

            registration_lines: list[str] = []
            for singular, plural, singular_snake, plural_snake, plural_kebab in slices:
                res = run_dotnet(
                    [
                        "new",
                        "bereich",
                        "--name",
                        singular,
                        "--plural",
                        plural,
                        "--debug:custom-hive",
                        str(hive),
                    ],
                    cwd=solution_dir,
                    heavy=False,
                )
                self.assertEqual(res.returncode, 0, f"dotnet new failed for {singular}:\n{res.stdout}\n{res.stderr}")

                expected_reg = f"builder.Services.Add{plural}();"
                self.assertIn(expected_reg, res.stdout, f"missing registration hint for {singular}")
                registration_lines.append(expected_reg)

                # Verify all expected files exist across every layer.
                expected_files = [
                    solution_dir / "src" / "Tabularasa.Contracts" / f"{singular}Contracts.cs",
                    solution_dir / "src" / "Tabularasa.Domain" / f"{singular}.cs",
                    solution_dir / "src" / "Tabularasa.Domain" / f"I{singular}Repository.cs",
                    solution_dir / "src" / "Tabularasa.Application" / f"{singular}Service.cs",
                    solution_dir / "src" / "Tabularasa.Data" / f"{singular}Repository.cs",
                    solution_dir / "src" / "Tabularasa.Api" / "Controllers" / f"{plural}Controller.cs",
                    solution_dir / "src" / "Tabularasa.Api" / "Mapping" / f"{singular}Mapping.cs",
                    solution_dir / "src" / "Tabularasa.Api" / f"{plural}Registration.cs",
                    solution_dir / "tests" / "Tabularasa.Application.Tests" / f"{singular}ServiceTests.cs",
                    solution_dir / "tests" / "Tabularasa.Data.Tests" / f"{singular}RepositoryTests.cs",
                    solution_dir / "tests" / "Tabularasa.Api.Tests" / f"{plural}ApiTests.cs",
                ]
                for path in expected_files:
                    self.assertTrue(path.is_file(), f"missing generated file: {path.relative_to(solution_dir)}")
                    text = path.read_text(encoding="utf-8")
                    self.assertNotRegex(
                        text,
                        r"(?i)work[_ -]?item",
                        f"leftover WorkItem token in {path.relative_to(solution_dir)}",
                    )

                # Check naming conventions across layers.
                controller_text = (
                    solution_dir / "src" / "Tabularasa.Api" / "Controllers" / f"{plural}Controller.cs"
                ).read_text(encoding="utf-8")
                self.assertIn(f'[Route("api/{plural_kebab}")]', controller_text)

                service_text = (
                    solution_dir / "src" / "Tabularasa.Application" / f"{singular}Service.cs"
                ).read_text(encoding="utf-8")
                self.assertIn(f'"{singular_snake}.code_taken"', service_text)
                self.assertIn(f'"{singular_snake}.not_found"', service_text)

                repo_text = (
                    solution_dir / "src" / "Tabularasa.Data" / f"{singular}Repository.cs"
                ).read_text(encoding="utf-8")
                self.assertIn(f'FROM "{plural_snake}"', repo_text)

                # Check migration filename, ordering after 002_work_item_version.sql, and ANSI-quoted table.
                matching_migs = sorted((solution_dir / "sql" / "migrations").glob(f"*_{plural_snake}.sql"))
                self.assertEqual(len(matching_migs), 1, f"expected 1 migration for {plural_snake}, got {matching_migs}")
                mig_file = matching_migs[0]
                self.assertRegex(mig_file.name, rf"^\d{{14}}_{re.escape(plural_snake)}\.sql$")
                self.assertGreater(mig_file.name.casefold(), "002_work_item_version.sql")
                mig_text = mig_file.read_text(encoding="utf-8")
                self.assertIn(f'CREATE TABLE "{plural_snake}"', mig_text)
                self.assertIn(f'CREATE INDEX idx_{plural_snake}_status ON "{plural_snake}" (status);', mig_text)
                self.assertIn("version INT NOT NULL DEFAULT 1", mig_text)

            # 1. Solution builds with zero warnings even before Program.cs is edited.
            build_before = run_dotnet(["build", "tabularasa.slnx"], cwd=solution_dir, heavy=True)
            self.assertEqual(
                build_before.returncode,
                0,
                f"build failed before registration:\n{build_before.stdout}\n{build_before.stderr}",
            )

            # 2. Insert ONLY the registration lines printed by `dotnet new` into Program.cs.
            program_path = solution_dir / "src" / "Tabularasa.Api" / "Program.cs"
            program_text = program_path.read_text(encoding="utf-8")
            anchor = "builder.Services.AddSingleton<IWorkItemService, WorkItemService>();"
            alt_anchor = "builder.Services.AddWorkItems();"
            used_anchor = anchor if anchor in program_text else alt_anchor
            self.assertIn(used_anchor, program_text, "could not locate WorkItem registration anchor in Program.cs")
            injected = used_anchor + "\n" + "\n".join(registration_lines)
            program_path.write_text(program_text.replace(used_anchor, injected, 1), encoding="utf-8")

            # 3. Run the solution test suite (excluding only the single foreign hardcoded 2-migration test
            #    while WorkItemRepositoryTests.cs still hardcodes the 2-file array).
            work_item_repo_tests = (
                solution_dir / "tests" / "Tabularasa.Data.Tests" / "WorkItemRepositoryTests.cs"
            ).read_text(encoding="utf-8")
            test_args = ["test", "--solution", "tabularasa.slnx"]
            if FOREIGN_HARDCODED_MIGRATION_ASSERT in work_item_repo_tests:
                test_args.extend(["--filter", "Name!=MigrationRunnerIsIdempotentAndAppliesOnce"])

            test_run = run_dotnet(test_args, cwd=solution_dir, heavy=True)
            self.assertEqual(
                test_run.returncode,
                0,
                f"dotnet test failed:\n{test_run.stdout}\n{test_run.stderr}",
            )

            # Confirm generated tests actually ran (3 slices * (6 service + 6 repo rows + 3 api) = 45+ new tests).
            succeeded_match = re.search(r"succeeded:\s*(\d+)", test_run.stdout)
            self.assertIsNotNone(succeeded_match, f"could not parse test count from:\n{test_run.stdout}")
            succeeded = int(succeeded_match.group(1))
            self.assertGreaterEqual(succeeded, 60, f"expected >= 60 passing tests across all slices, got {succeeded}")

            # Confirm OpenAPI document built in the temp copy now exposes all three new routes.
            openapi = json.loads((solution_dir / "openapi" / "tabularasa.json").read_text(encoding="utf-8"))
            paths = openapi.get("paths", {})
            for expected_path in ("/api/kunden", "/api/wartungs-vertraege", "/api/order"):
                self.assertIn(expected_path, paths, f"OpenAPI missing generated path {expected_path}")


if __name__ == "__main__":
    unittest.main()
