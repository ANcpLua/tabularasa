"""Unit and end-to-end tests for scripts/inventar.py.

Every test states the concrete defect that makes it fail (red).
"""
from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import pathlib
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest

REPO_ROOT = pathlib.Path(__file__).resolve().parents[1]
SCRIPT_PATH = REPO_ROOT / "scripts" / "inventar.py"
FIXTURE_DIR = REPO_ROOT / "tests" / "fixtures" / "altbestand"
EXAMPLE_REPORT = REPO_ROOT / "docs" / "ist-inventar" / "00-technik.md"

spec = importlib.util.spec_from_file_location("inventar", SCRIPT_PATH)
assert spec and spec.loader
inventar = importlib.util.module_from_spec(spec)
sys.modules["inventar"] = inventar
spec.loader.exec_module(inventar)


def _snapshot_tree(root: pathlib.Path) -> dict[str, bytes]:
    """Return relative POSIX path -> SHA-256 digest of every file under root."""
    snap: dict[str, bytes] = {}
    for cur, dirs, files in os.walk(root):
        dirs.sort()
        files.sort()
        for name in files:
            p = pathlib.Path(cur) / name
            rel = p.relative_to(root).as_posix()
            snap[rel] = hashlib.sha256(p.read_bytes()).digest()
    return snap


def _chmod_tree(root: pathlib.Path, *, readonly: bool) -> None:
    """Recursively make files and directories read-only (or restore owner write)."""
    if readonly:
        for cur, dirs, files in os.walk(root, topdown=False):
            for name in files:
                os.chmod(pathlib.Path(cur) / name, stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH)
            for name in dirs:
                os.chmod(pathlib.Path(cur) / name, stat.S_IRUSR | stat.S_IXUSR | stat.S_IRGRP | stat.S_IXGRP)
        os.chmod(root, stat.S_IRUSR | stat.S_IXUSR | stat.S_IRGRP | stat.S_IXGRP)
    else:
        os.chmod(root, stat.S_IRWXU)
        for cur, dirs, files in os.walk(root, topdown=True):
            for name in dirs:
                os.chmod(pathlib.Path(cur) / name, stat.S_IRWXU)
            for name in files:
                os.chmod(pathlib.Path(cur) / name, stat.S_IRUSR | stat.S_IWUSR)


class InventarFixtureTests(unittest.TestCase):
    def _run(self, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(SCRIPT_PATH), *args],
            cwd=REPO_ROOT,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )

    def test_projects_kinds_support_dates_and_cycles_on_fixture(self) -> None:
        """Fails if project kinds, .NET support-end dates, or circular ProjectReferences are misreported."""
        res = self._run(str(FIXTURE_DIR), "--json")
        self.assertEqual(res.returncode, 0, res.stderr)
        data = json.loads(res.stdout)

        by_path = {p["path"]: p for p in data["projects"]}
        self.assertEqual(by_path["src/LagerAlt.Desktop/LagerAlt.Desktop.csproj"]["kind"], "WPF")
        self.assertEqual(by_path["src/LagerAlt.Desktop/LagerAlt.Desktop.csproj"]["target_frameworks"], ["net48"])
        self.assertEqual(by_path["src/LagerAlt.Web/LagerAlt.Web.csproj"]["kind"], "Blazor")
        self.assertEqual(by_path["src/LagerAlt.Api/LagerAlt.Api.csproj"]["kind"], "API")
        self.assertEqual(by_path["src/LagerAlt.Kern/LagerAlt.Kern.csproj"]["kind"], "Bibliothek")
        self.assertEqual(by_path["tests/LagerAlt.Tests/LagerAlt.Tests.csproj"]["kind"], "Test")
        self.assertEqual(by_path["mobile/LagerAlt.Scanner/build.gradle.kts"]["kind"], "Kotlin")

        self.assertEqual(data["support_date"], "2026-12-30")
        self.assertIn("releases-index.json", data["support_source"])
        self.assertTrue(any("2026-11-10" in s for s in by_path["src/LagerAlt.Kern/LagerAlt.Kern.csproj"]["support_notes"]))
        self.assertTrue(any("2028-11-14" in s for s in by_path["src/LagerAlt.Api/LagerAlt.Api.csproj"]["support_notes"]))

        self.assertEqual(
            data["cycles"],
            [[
                "src/LagerAlt.Daten/LagerAlt.Daten.csproj",
                "src/LagerAlt.Kern/LagerAlt.Kern.csproj",
                "src/LagerAlt.Daten/LagerAlt.Daten.csproj",
            ]],
        )

    def test_packages_conflicts_missing_dlls_and_ordered_compile_blockers(self) -> None:
        """Fails if version conflicts, missing HintPath DLLs, paid vendors, or ordered 'vermutlich' blockers break."""
        res_json = self._run(str(FIXTURE_DIR), "--json")
        self.assertEqual(res_json.returncode, 0, res_json.stderr)
        data = json.loads(res_json.stdout)

        # Version conflict on Newtonsoft.Json (12.0.3 vs 13.0.3)
        self.assertIn("Newtonsoft.Json", data["version_conflicts"])
        self.assertEqual(sorted(data["version_conflicts"]["Newtonsoft.Json"].keys()), ["12.0.3", "13.0.3"])

        # Missing DLLs and missing ProjectReference
        missing_dll_names = sorted(d["name"] for d in data["missing_dlls"])
        self.assertEqual(missing_dll_names, ["DevExpress.Xpf.Grid.v22.2", "Intern.AltHelfer"])
        self.assertEqual(len(data["missing_project_refs"]), 1)
        self.assertIn("LagerAlt.Fehlend.csproj", data["missing_project_refs"][0]["include"])

        # Paid packages without source in nuget.config
        unbacked_paid = {item["package"]: item["vendor"] for item in data["paid_without_nuget_source"]}
        self.assertEqual(
            unbacked_paid,
            {"DevExpress.Wpf.Core": "DevExpress", "Telerik.UI.for.Blazor": "Telerik"},
        )

        # Markdown must contain 'vermutlich' and list blockers in order: DLLs -> Projekte -> bezahlte Pakete
        res_md = self._run(str(FIXTURE_DIR))
        self.assertEqual(res_md.returncode, 0, res_md.stderr)
        md = res_md.stdout
        self.assertIn("Warum es vermutlich nicht kompiliert", md)
        idx_dll = md.index("Vermutlich fehlende DLLs")
        idx_proj = md.index("Vermutlich fehlende Projekte")
        idx_paid = md.index("Vermutlich fehlende Paketquelle für bezahlte Pakete")
        self.assertLess(idx_dll, idx_proj)
        self.assertLess(idx_proj, idx_paid)

    def test_sql_danger_detection_and_comment_string_immunity(self) -> None:
        """Fails if comments/strings cause false SQL, smell, or test hits, or if +/$"" SQL danger is missed."""
        res = self._run(str(FIXTURE_DIR), "--json")
        self.assertEqual(res.returncode, 0, res.stderr)
        data = json.loads(res.stdout)

        sql_by_line = {(h["file"], h["line"]): h for h in data["sql_hits"]}
        # Commented-out SELECT in ArtikelLogik.cs and English "Please select a record from the list" must not match.
        self.assertEqual(len(sql_by_line), 4)

        static_select = sql_by_line[("src/LagerAlt.Daten/BestandRepository.cs", 8)]
        self.assertEqual((static_select["kind"], static_select["is_dangerous"]), ("SELECT", False))
        self.assertEqual(static_select["tables"], ["dbo.Bestand", "dbo.Lagerorte"])

        concat_select = sql_by_line[("src/LagerAlt.Daten/BestandRepository.cs", 17)]
        self.assertEqual((concat_select["kind"], concat_select["is_dangerous"]), ("SELECT", True))
        self.assertIn("+", concat_select["composition"])

        interp_update = sql_by_line[("src/LagerAlt.Daten/BestandRepository.cs", 22)]
        self.assertEqual((interp_update["kind"], interp_update["is_dangerous"]), ("UPDATE", True))
        self.assertIn('$""', interp_update["composition"])

        static_insert = sql_by_line[("src/LagerAlt.Daten/BestandRepository.cs", 27)]
        self.assertEqual((static_insert["kind"], static_insert["is_dangerous"]), ("INSERT", False))
        self.assertEqual(static_insert["tables"], ["dbo.Buchungen"])

        # Smells: comments/strings in ArtikelLogik.cs and BestandListe.razor must NOT trigger false positives.
        smells = data["smells"]
        self.assertEqual([(h["file"], h["line"]) for h in smells["async_void"]], [
            ("src/LagerAlt.Desktop/MainWindow.xaml.cs", 8),
            ("src/LagerAlt.Web/Components/BestandListe.razor", 5),
        ])
        self.assertEqual([(h["file"], h["line"]) for h in smells["empty_catch"]], [
            ("src/LagerAlt.Daten/BestandRepository.cs", 37),
        ])
        self.assertEqual([(h["file"], h["line"]) for h in smells["datetime_now"]], [
            ("src/LagerAlt.Kern/ArtikelLogik.cs", 21),
        ])
        self.assertEqual([(h["file"], h["line"]) for h in smells["thread_sleep"]], [
            ("src/LagerAlt.Desktop/MainWindow.xaml.cs", 10),
        ])
        self.assertEqual([(h["file"], h["line"], h["detail"]) for h in smells["blocking_task"]], [
            ("src/LagerAlt.Daten/BestandRepository.cs", 34, ".Wait()"),
            ("src/LagerAlt.Daten/BestandRepository.cs", 35, ".Result"),
        ])

        # Tests: 3 xUnit (commented [Fact] and string "[Fact]" ignored) + 1 Kotlin @Test = 4
        self.assertEqual(data["total_tests"], 4)

    def test_example_report_matches_live_output(self) -> None:
        """Fails if docs/ist-inventar/00-technik.md drifts from running scripts/inventar.py on the fixture."""
        res = self._run("tests/fixtures/altbestand")
        self.assertEqual(res.returncode, 0, res.stderr)
        expected = EXAMPLE_REPORT.read_text(encoding="utf-8")
        self.assertEqual(res.stdout, expected)


class InventarSafetyAndEncodingTests(unittest.TestCase):
    def _run(self, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(SCRIPT_PATH), *args],
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )

    def test_read_only_target_is_bit_identical_even_when_chmod_readonly(self) -> None:
        """Fails if inventar.py writes/touches anything in the scanned tree, fails on chmod 0555/0444, or allows --out inside target."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-ro-") as tmp:
            tmp_path = pathlib.Path(tmp)
            target = tmp_path / "bestand"
            shutil.copytree(FIXTURE_DIR, target)
            before = _snapshot_tree(target)

            # Passing --out inside a WRITABLE target folder must still be refused by our read-only guard.
            bad_out_writable = self._run(str(target), "--out", str(target / "forbidden-writable.md"))
            self.assertNotEqual(bad_out_writable.returncode, 0)
            self.assertFalse((target / "forbidden-writable.md").exists())

            _chmod_tree(target, readonly=True)
            try:
                # Markdown to stdout, JSON to stdout, and Markdown to an external --out file all succeed read-only.
                out_file = tmp_path / "report.md"
                md_res = self._run(str(target), "--out", str(out_file))
                self.assertEqual(md_res.returncode, 0, md_res.stderr)
                self.assertTrue(out_file.is_file() and out_file.stat().st_size > 200)

                json_res = self._run(str(target), "--json")
                self.assertEqual(json_res.returncode, 0, json_res.stderr)
                self.assertEqual(json.loads(json_res.stdout)["total_tests"], 4)

                # Target directory is bit-for-bit identical before and after.
                after = _snapshot_tree(target)
                self.assertEqual(before, after)
            finally:
                _chmod_tree(target, readonly=False)

    def test_secrets_never_appear_in_markdown_or_json_output(self) -> None:
        """Fails if any password, token, or feed key from appsettings, App.config, .env, nuget.config, or C# leaks into output."""
        # Build synthetic sentinel values at runtime so no literal credentials sit in the repository.
        sentinels = {
            "json_pwd": "SENTINEL" + "-JSON-PASS-9142",
            "xml_pwd": "SENTINEL" + "-XML-PASS-8371",
            "env_pwd": "SENTINEL" + "-ENV-PASS-5529",
            "code_pwd": "SENTINEL" + "-CODE-PASS-6610",
            "sql_tok": "SENTINEL" + "-SQL-TOKEN-7743",
            "feed_key": "SENTINEL" + "-FEED-KEY-3398",
            "feed_cred": "SENTINEL" + "-FEED-CRED-2204",
        }
        with tempfile.TemporaryDirectory(prefix="tabularasa-sec-") as tmp:
            root = pathlib.Path(tmp)
            (root / "App.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>'
                '<ItemGroup><PackageReference Include="DevExpress.Wpf.Core" Version="22.2.6" /></ItemGroup></Project>\n',
                encoding="utf-8",
            )
            (root / "appsettings.json").write_text(
                json.dumps({"ConnectionStrings": {"Prod": f"Server=db.internal;User Id=svc;Password={sentinels['json_pwd']};"}}),
                encoding="utf-8",
            )
            (root / "App.config").write_text(
                f'<configuration><connectionStrings><add name="Legacy" connectionString="Server=db;Uid=u;Pwd={sentinels["xml_pwd"]}" /></connectionStrings></configuration>\n',
                encoding="utf-8",
            )
            (root / ".env").write_text(
                f"DATABASE_URL=postgresql://svc:{sentinels['env_pwd']}@db.internal:5432/app\n",
                encoding="utf-8",
            )
            (root / "nuget.config").write_text(
                "<configuration>"
                f'<packageSources><add key="DevExpress" value="https://nuget.devexpress.com/{sentinels["feed_key"]}/api/v3/index.json" /></packageSources>'
                f'<packageSourceCredentials><DevExpress><add key="ClearTextPassword" value="{sentinels["feed_cred"]}" /></DevExpress></packageSourceCredentials>'
                "</configuration>\n",
                encoding="utf-8",
            )
            (root / "Repo.cs").write_text(
                "public class Repo {\n"
                f'    private const string Conn = "Server=db.internal;Database=app;Pwd={sentinels["code_pwd"]}";\n'
                f'    private const string Sql = "SELECT id FROM users WHERE api_token = \'{sentinels["sql_tok"]}\'";\n'
                "}\n",
                encoding="utf-8",
            )

            md_res = self._run(str(root))
            self.assertEqual(md_res.returncode, 0, md_res.stderr)
            json_res = self._run(str(root), "--json")
            self.assertEqual(json_res.returncode, 0, json_res.stderr)

            # Connection string locations MUST still be reported (4 places: json, xml, env, cs)
            parsed = json.loads(json_res.stdout)
            self.assertEqual(len(parsed["connection_strings"]), 4)
            # And none of the 7 secret sentinels may appear anywhere in Markdown or JSON
            for label, secret in sentinels.items():
                with self.subTest(secret=label):
                    self.assertNotIn(secret, md_res.stdout)
                    self.assertNotIn(secret, json_res.stdout)

    def test_windows_encodings_crlf_bom_and_long_path_helper(self) -> None:
        """Fails if cp1252, UTF-16 LE/BE, UTF-8 BOM, CRLF line numbers, or Windows \\\\?\\ long-path prefixing break."""
        self.assertEqual(inventar.to_windows_long_path(r"C:\a\b\c.cs"), r"\\?\C:\a\b\c.cs")
        self.assertEqual(inventar.to_windows_long_path(r"\\?\C:\a\b\c.cs"), r"\\?\C:\a\b\c.cs")
        self.assertEqual(inventar.to_windows_long_path(r"\\srv\share\x.cs"), r"\\?\UNC\srv\share\x.cs")

        sample = (
            "// Überschrift\r\n"
            "public class Prüf {\r\n"
            '    string Q() => "SELECT id FROM dbo.Stückliste";\r\n'
            "    void F() { var t = DateTime.Now; }\r\n"
            "}\r\n"
        )
        with tempfile.TemporaryDirectory(prefix="tabularasa-enc-") as tmp:
            root = pathlib.Path(tmp)
            (root / "Cp1252.cs").write_bytes(sample.encode("cp1252"))
            (root / "Utf16Le.cs").write_bytes(sample.encode("utf-16"))
            (root / "Utf16Be.cs").write_bytes(b"\xfe\xff" + sample.encode("utf-16-be"))
            (root / "Utf8Bom.cs").write_bytes(b"\xef\xbb\xbf" + sample.encode("utf-8"))

            for name in ("Cp1252.cs", "Utf16Le.cs", "Utf16Be.cs", "Utf8Bom.cs"):
                decoded = inventar.read_text_auto(root / name)
                self.assertIsNotNone(decoded)
                assert decoded is not None
                self.assertIn("Überschrift", decoded)
                self.assertIn("Stückliste", decoded)
                self.assertNotIn("\r", decoded)

            report = inventar.scan_inventory(root)
            hits = sorted((h.file, h.line) for h in report.smells["datetime_now"])
            self.assertEqual(
                hits,
                [("Cp1252.cs", 4), ("Utf16Be.cs", 4), ("Utf16Le.cs", 4), ("Utf8Bom.cs", 4)],
            )

    def test_lexer_handles_interpolated_holes_raw_strings_and_verbatim_keywords(self) -> None:
        """Fails if code inside $\"{...}\" holes is missed, raw/verbatim strings leak false hits, or @if counts as a branch."""
        src = (
            'public class C {\n'
            '    void M(int @if, string x) {\n'
            '        var a = @"DateTime.Now; Thread.Sleep(1); catch {}";\n'
            '        var b = """SELECT * FROM FakeInCode? no, real SQL below""";\n'
            '        var c = $"now={DateTime.Now}";\n'
            '        var d = $"SELECT * FROM Orders WHERE id = {x}" + " AND active = 1";\n'
            '    }\n'
            '}\n'
        )
        tokens = inventar.tokenize_csharp(src)
        sql_hits: list[inventar.SqlHit] = []
        conn_hits: list[inventar.ConnectionStringHit] = []
        smells: dict[str, list[inventar.SmellHit]] = {
            "async_void": [], "empty_catch": [], "datetime_now": [], "thread_sleep": [], "blocking_task": [],
        }
        branches, _ = inventar.analyze_tokens(
            tokens, "C.cs", lang="cs", project_test_fws=[],
            sql_hits=sql_hits, conn_hits=conn_hits, smells=smells,
        )
        # @if must NOT count as a branch
        self.assertEqual(branches, 0)
        # Only DateTime.Now inside $"{DateTime.Now}" on line 5 must fire; verbatim @"..." on line 3 must NOT fire
        self.assertEqual([(h.file, h.line) for h in smells["datetime_now"]], [("C.cs", 5)])
        self.assertEqual(smells["thread_sleep"], [])
        self.assertEqual(smells["empty_catch"], [])
        # Line 6 $"SELECT ... {x}" + " AND active = 1" must still combine and flag $""
        line6_sql = [h for h in sql_hits if h.line == 6]
        self.assertEqual(len(line6_sql), 1)
        self.assertEqual((line6_sql[0].kind, line6_sql[0].tables, line6_sql[0].is_dangerous), ("SELECT", ["Orders"], True))

    def test_legacy_csproj_target_framework_not_overridden_by_parent_directory_build_props(self) -> None:
        """Fails if an ancestor Directory.Build.props overrides a legacy MSBuild <TargetFrameworkVersion> project or injects packages."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-tfm-") as tmp:
            root = pathlib.Path(tmp)
            (root / "Directory.Build.props").write_text(
                "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
                '<ItemGroup><PackageReference Include="SdkOnlyAnalyzer" Version="1.0.0" /></ItemGroup></Project>\n',
                encoding="utf-8",
            )
            legacy_dir = root / "LegacyWpf"
            legacy_dir.mkdir()
            (legacy_dir / "LegacyWpf.csproj").write_text(
                '<Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">'
                "<PropertyGroup><TargetFrameworkVersion>v4.8</TargetFrameworkVersion></PropertyGroup>"
                '<ItemGroup><Reference Include="PresentationFramework" /></ItemGroup>'
                "</Project>\n",
                encoding="utf-8",
            )
            report = inventar.scan_inventory(root)
            self.assertEqual(len(report.projects), 1)
            self.assertEqual(report.projects[0].kind, "WPF")
            self.assertEqual(report.projects[0].target_frameworks, ["net48"])
            self.assertEqual(report.projects[0].packages, [])

    def test_nuget_config_with_vendor_feed_covers_paid_package_and_version_props_import_resolves(self) -> None:
        """Fails if a configured private vendor feed is ignored or Version.props imports fail to expand package versions."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-nuget-") as tmp:
            root = pathlib.Path(tmp)
            (root / "Version.props").write_text(
                "<Project><PropertyGroup><DxVer>23.1.5</DxVer></PropertyGroup></Project>\n",
                encoding="utf-8",
            )
            (root / "Directory.Packages.props").write_text(
                '<Project><Import Project="$(MSBuildThisFileDirectory)Version.props" />'
                '<ItemGroup><PackageVersion Include="DevExpress.Wpf.Core" Version="$(DxVer)" />'
                '<PackageVersion Include="Telerik.UI.for.Blazor" Version="6.0.0" /></ItemGroup></Project>\n',
                encoding="utf-8",
            )
            (root / "nuget.config").write_text(
                '<configuration><packageSources><clear />'
                '<add key="nuget.org" value="https://api.nuget.org/v3/index.json" />'
                '<add key="DevExpress" value="https://nuget.devexpress.com/private/api/v3/index.json" />'
                "</packageSources></configuration>\n",
                encoding="utf-8",
            )
            (root / "App.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>'
                '<ItemGroup><PackageReference Include="DevExpress.Wpf.Core" />'
                '<PackageReference Include="Telerik.UI.for.Blazor" /></ItemGroup></Project>\n',
                encoding="utf-8",
            )
            report = inventar.scan_inventory(root)
            pkg_vers = {p.name: p.version for p in report.packages}
            self.assertEqual(pkg_vers["DevExpress.Wpf.Core"], "23.1.5")
            # DevExpress has a vendor source; Telerik does not.
            unbacked = [pkg for pkg, _, _ in report.paid_without_nuget_source]
            self.assertEqual(unbacked, ["Telerik.UI.for.Blazor"])


if __name__ == "__main__":
    unittest.main()
