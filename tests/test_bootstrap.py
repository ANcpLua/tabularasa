"""Tests for Windows bootstrap, offline NuGet packaging, and Forgejo CI workflow.

Each test states the concrete regression that makes it fail.
"""
from __future__ import annotations

import os
import pathlib
import re
import shutil
import stat
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET

REPO_ROOT = pathlib.Path(__file__).resolve().parents[1]
BOOTSTRAP_SCRIPT = REPO_ROOT / "scripts" / "bootstrap.ps1"
PAKETE_SCRIPT = REPO_ROOT / "scripts" / "pakete.ps1"
CI_WORKFLOW = REPO_ROOT / ".forgejo" / "workflows" / "ci.yml"


def find_powershell() -> str:
    """Locate pwsh (including the local macOS runtime) or Windows PowerShell 5.1."""
    for candidate in (
        shutil.which("pwsh"),
        str(pathlib.Path.home() / ".local" / "share" / "powershell" / "runtime" / "pwsh"),
        shutil.which("powershell") if os.name == "nt" else None,
    ):
        if candidate and pathlib.Path(candidate).is_file():
            return candidate
    raise unittest.SkipTest("Neither pwsh nor powershell found on this machine.")


def write_fake_command(bin_dir: pathlib.Path, name: str, posix_body: str, cmd_body: str) -> pathlib.Path:
    """Create a hermetic shim executable in bin_dir for POSIX or Windows."""
    if os.name == "nt":
        path = bin_dir / f"{name}.cmd"
        path.write_text(f"@echo off\r\n{cmd_body}\r\n", encoding="ascii")
        return path
    path = bin_dir / name
    path.write_text(f"#!/bin/sh\n{posix_body}\n", encoding="ascii")
    path.chmod(path.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
    return path


def extract_ci_run_blocks(workflow_text: str) -> list[tuple[str, str]]:
    """Extract (step_name, script_text) pairs from .forgejo/workflows/ci.yml without PyYAML."""
    lines = workflow_text.splitlines()
    blocks: list[tuple[str, str]] = []
    current_name = "<unnamed>"
    idx = 0
    while idx < len(lines):
        line = lines[idx]
        name_match = re.match(r"^\s*-\s+name:\s*(.+?)\s*$", line)
        if name_match:
            current_name = name_match.group(1)
            idx += 1
            continue
        single_run = re.match(r"^\s*run:\s*(.+?)\s*$", line)
        if single_run and single_run.group(1) != "|":
            blocks.append((current_name, single_run.group(1)))
            idx += 1
            continue
        block_run = re.match(r"^(\s*)run:\s*\|\s*$", line)
        if block_run:
            base_indent = len(block_run.group(1))
            idx += 1
            body_lines: list[str] = []
            content_indent: int | None = None
            while idx < len(lines):
                cur = lines[idx]
                if cur.strip() == "":
                    body_lines.append("")
                    idx += 1
                    continue
                indent = len(cur) - len(cur.lstrip(" "))
                if indent <= base_indent:
                    break
                if content_indent is None:
                    content_indent = indent
                body_lines.append(cur[content_indent:])
                idx += 1
            blocks.append((current_name, "\n".join(body_lines) + "\n"))
            continue
        idx += 1
    return blocks


PS51_AST_AUDIT = r"""
param([Parameter(Mandatory)][string]$TargetPath)
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($TargetPath, [ref]$tokens, [ref]$errors)
$issues = New-Object System.Collections.ArrayList
foreach ($err in $errors) {
    [void]$issues.Add("ParseError line $($err.Extent.StartLineNumber): $($err.Message)")
}
$allNodes = $ast.FindAll({ $true }, $true)
foreach ($node in $allNodes) {
    $typeName = $node.GetType().Name
    if ($typeName -eq 'TernaryExpressionAst') {
        [void]$issues.Add("PS7-only ternary operator at line $($node.Extent.StartLineNumber)")
    } elseif ($typeName -eq 'PipelineChainAst') {
        [void]$issues.Add("PS7-only pipeline chain (&&/||) at line $($node.Extent.StartLineNumber)")
    } elseif ($typeName -eq 'BinaryExpressionAst' -and $node.Operator -eq 'QuestionQuestion') {
        [void]$issues.Add("PS7-only null-coalescing (??) at line $($node.Extent.StartLineNumber)")
    } elseif ($typeName -eq 'AssignmentStatementAst' -and $node.Operator -eq 'QuestionQuestionEquals') {
        [void]$issues.Add("PS7-only null-coalescing assignment (??=) at line $($node.Extent.StartLineNumber)")
    } elseif ($typeName -eq 'CommandAst') {
        $cmdName = $node.GetCommandName()
        if ($cmdName -eq 'ConvertFrom-Json') {
            foreach ($el in $node.CommandElements) {
                if ($el.GetType().Name -eq 'CommandParameterAst' -and $el.ParameterName -eq 'AsHashtable') {
                    [void]$issues.Add("PS7-only ConvertFrom-Json -AsHashtable at line $($node.Extent.StartLineNumber)")
                }
            }
        } elseif ($cmdName -eq 'Join-Path') {
            $argCount = 0
            for ($i = 1; $i -lt $node.CommandElements.Count; $i++) {
                $el = $node.CommandElements[$i]
                if ($el.GetType().Name -eq 'CommandParameterAst') {
                    if ($el.ParameterName -eq 'AdditionalChildPath') {
                        [void]$issues.Add("PS7-only Join-Path -AdditionalChildPath at line $($node.Extent.StartLineNumber)")
                    }
                    continue
                }
                $argCount++
            }
            if ($argCount -gt 2) {
                [void]$issues.Add("PS7-only Join-Path with >2 arguments at line $($node.Extent.StartLineNumber)")
            }
        }
    }
}
if ($issues.Count -gt 0) {
    $issues -join "`n" | Write-Error
    exit 1
}
"""


class WindowsScriptsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.pwsh = find_powershell()

    def _run_ps_file(
        self,
        script_path: pathlib.Path,
        *args: str,
        env_overrides: dict[str, str] | None = None,
        cwd: pathlib.Path | None = None,
    ) -> subprocess.CompletedProcess[str]:
        env = os.environ.copy()
        if env_overrides:
            env.update(env_overrides)
        return subprocess.run(
            [self.pwsh, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(script_path), *args],
            cwd=str(cwd or REPO_ROOT),
            env=env,
            capture_output=True,
            text=True,
            check=False,
        )

    def _audit_ps51(self, script_path: pathlib.Path) -> subprocess.CompletedProcess[str]:
        with tempfile.TemporaryDirectory(prefix="tabularasa-psaudit-") as tmp:
            audit_script = pathlib.Path(tmp) / "audit.ps1"
            audit_script.write_text(PS51_AST_AUDIT, encoding="ascii")
            return self._run_ps_file(audit_script, "-TargetPath", str(script_path))

    def test_ps1_files_and_ci_steps_are_ascii_or_utf8_bom_and_ps51_safe(self) -> None:
        """Fails if any .ps1 file or CI run block uses UTF-8 without BOM, PS7-only syntax (??, &&, ?:, -AsHashtable, 3-arg Join-Path), or has a syntax error."""
        ps1_files = sorted((REPO_ROOT / "scripts").glob("*.ps1"))
        self.assertGreaterEqual(len(ps1_files), 2)

        for ps1 in ps1_files:
            with self.subTest(script=ps1.name):
                raw = ps1.read_bytes()
                is_ascii = all(b < 128 for b in raw)
                has_utf8_bom = raw.startswith(b"\xef\xbb\xbf")
                self.assertTrue(
                    is_ascii or has_utf8_bom,
                    f"{ps1.name} must be pure ASCII or UTF-8 with BOM for Windows PowerShell 5.1",
                )
                audit = self._audit_ps51(ps1)
                self.assertEqual(audit.returncode, 0, f"{ps1.name} failed PS 5.1 AST audit:\n{audit.stderr}")

        ci_raw = CI_WORKFLOW.read_bytes()
        self.assertTrue(
            all(b < 128 for b in ci_raw),
            "ci.yml must stay pure ASCII so Windows PowerShell 5.1 fallback cannot garble characters",
        )
        run_blocks = extract_ci_run_blocks(ci_raw.decode("ascii"))
        self.assertGreaterEqual(len(run_blocks), 6)
        with tempfile.TemporaryDirectory(prefix="tabularasa-ci-ast-") as tmp:
            for idx, (step_name, body) in enumerate(run_blocks):
                with self.subTest(ci_step=step_name):
                    tmp_ps1 = pathlib.Path(tmp) / f"step_{idx}.ps1"
                    tmp_ps1.write_text(body, encoding="ascii")
                    audit = self._audit_ps51(tmp_ps1)
                    self.assertEqual(audit.returncode, 0, f"CI step '{step_name}' failed PS 5.1 AST audit:\n{audit.stderr}")

    def test_bootstrap_detects_dotnet8_as_too_old_and_accepts_dotnet10_without_container_requirement(self) -> None:
        """Fails if bootstrap.ps1 skips Microsoft.DotNet.SDK.10 when only .NET 8 SDK is installed, reinstalls on .NET 10+, or forces Docker/Podman by default."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-boot-sdk-") as tmp:
            root = pathlib.Path(tmp)
            scripts_dir = root / "scripts"
            scripts_dir.mkdir()
            copied_bootstrap = scripts_dir / "bootstrap.ps1"
            shutil.copy2(BOOTSTRAP_SCRIPT, copied_bootstrap)

            bin_dir = root / "bin"
            bin_dir.mkdir()
            winget_log = root / "winget.log"

            write_fake_command(bin_dir, "git", "exit 1", "exit /b 1")
            write_fake_command(bin_dir, "pwsh", "exit 0", "exit /b 0")
            write_fake_command(bin_dir, "python", 'printf "Python 3.13.1\\n"; exit 0', "echo Python 3.13.1 & exit /b 0")
            write_fake_command(
                bin_dir,
                "winget",
                f'printf "%s\\n" "$*" >> "{winget_log}"\ncase "$1" in list) exit 1 ;; *) exit 0 ;; esac',
                f'echo %* >> "{winget_log}"\r\nif "%1"=="list" exit /b 1\r\nexit /b 0',
            )

            # Case 1: Only .NET 8 SDK installed -> must request Microsoft.DotNet.SDK.10 and NOT Podman/Docker.
            write_fake_command(
                bin_dir,
                "dotnet",
                'printf "8.0.404 [C:\\\\Program Files\\\\dotnet\\\\sdk]\\n"; exit 0',
                "echo 8.0.404 [C:\\Program Files\\dotnet\\sdk] & exit /b 0",
            )
            res8 = self._run_ps_file(
                copied_bootstrap,
                "-SkipRefTrace",
                env_overrides={"PATH": str(bin_dir)},
                cwd=root,
            )
            self.assertEqual(res8.returncode, 0, res8.stderr)
            calls = winget_log.read_text(encoding="utf-8") if winget_log.exists() else ""
            self.assertIn("install --id Microsoft.DotNet.SDK.10", calls)
            self.assertNotIn("Microsoft.DotNet.SDK.11", calls)
            self.assertNotIn("RedHat.Podman", calls)
            self.assertNotIn("Docker.DockerDesktop", calls)

            # Case 1b: dotnet present with empty --list-sdks (runtime only, no SDK) -> must install SDK 10.
            winget_log.unlink()
            write_fake_command(bin_dir, "dotnet", "exit 0", "exit /b 0")
            res_empty = self._run_ps_file(
                copied_bootstrap,
                "-SkipRefTrace",
                env_overrides={"PATH": str(bin_dir)},
                cwd=root,
            )
            self.assertEqual(res_empty.returncode, 0, res_empty.stderr)
            self.assertIn("install --id Microsoft.DotNet.SDK.10", winget_log.read_text(encoding="utf-8"))

            # Case 2: .NET 8 and .NET 10 SDK both installed -> must skip installing Microsoft.DotNet.SDK.10.
            winget_log.unlink()
            write_fake_command(
                bin_dir,
                "dotnet",
                'printf "8.0.404 [C:\\\\Program Files\\\\dotnet\\\\sdk]\\n10.0.100 [C:\\\\Program Files\\\\dotnet\\\\sdk]\\n"; exit 0',
                "echo 8.0.404 [C:\\Program Files\\dotnet\\sdk]\r\necho 10.0.100 [C:\\Program Files\\dotnet\\sdk]\r\nexit /b 0",
            )
            res10 = self._run_ps_file(
                copied_bootstrap,
                "-SkipRefTrace",
                env_overrides={"PATH": str(bin_dir)},
                cwd=root,
            )
            self.assertEqual(res10.returncode, 0, res10.stderr)
            calls10 = winget_log.read_text(encoding="utf-8") if winget_log.exists() else ""
            self.assertNotIn("Microsoft.DotNet.SDK.10", calls10)
            self.assertIn("[ok] .NET 10 SDK ready", res10.stdout)

    def test_bootstrap_continues_without_winget_or_when_winget_fails_and_rejects_python_store_stub(self) -> None:
        """Fails if bootstrap.ps1 aborts when winget is missing/blocked/unprivileged, fails to reject the Windows Python Store alias, or omits non-admin fallback instructions."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-boot-nowinget-") as tmp:
            root = pathlib.Path(tmp)
            scripts_dir = root / "scripts"
            scripts_dir.mkdir()
            copied_bootstrap = scripts_dir / "bootstrap.ps1"
            shutil.copy2(BOOTSTRAP_SCRIPT, copied_bootstrap)

            bin_dir = root / "bin"
            bin_dir.mkdir()
            # Windows ships a python.exe Store stub that exists on PATH but exits 9009 without Python 3.
            write_fake_command(
                bin_dir,
                "python",
                'printf "Python was not found; run without arguments to install from the Microsoft Store.\\n" >&2; exit 9009',
                "echo Python was not found 1>&2 & exit /b 9009",
            )

            # Subtest A: winget completely absent from PATH.
            res_missing = self._run_ps_file(
                copied_bootstrap,
                "-SkipRefTrace",
                env_overrides={"PATH": str(bin_dir)},
                cwd=root,
            )
            self.assertEqual(res_missing.returncode, 0, res_missing.stderr)
            self.assertIn("Missing tools (how to install without admin rights):", res_missing.stdout)
            self.assertIn("dotnet-install.ps1", res_missing.stdout)
            self.assertIn("PortableGit", res_missing.stdout)
            self.assertIn("Microsoft Store", res_missing.stdout)
            self.assertIn("- Python 3:", res_missing.stdout)
            self.assertIn("- .NET 10 SDK:", res_missing.stdout)
            self.assertIn("- Git:", res_missing.stdout)

            # Subtest B: winget present but blocked / lacks admin rights (exits 5 on every call).
            winget_log = root / "blocked-winget.log"
            write_fake_command(
                bin_dir,
                "winget",
                f'printf "%s\\n" "$*" >> "{winget_log}"; exit 5',
                f'echo %* >> "{winget_log}" & exit /b 5',
            )
            res_blocked = self._run_ps_file(
                copied_bootstrap,
                "-SkipRefTrace",
                env_overrides={"PATH": str(bin_dir)},
                cwd=root,
            )
            self.assertEqual(res_blocked.returncode, 0, res_blocked.stderr)
            attempted = winget_log.read_text(encoding="utf-8")
            # Must not abort after the first failed winget call: every missing tool must be tried.
            # (When tests run under pwsh itself, pwsh prepends its own folder to PATH so pwsh is already ready.)
            for pkg_id in ("Git.Git", "Microsoft.DotNet.SDK.10", "Python.Python.3.13"):
                self.assertIn(f"install --id {pkg_id}", attempted)
            self.assertIn("dotnet-install.ps1", res_blocked.stdout)

    def test_bootstrap_pins_winget_source_and_treats_already_installed_codes_as_ok(self) -> None:
        """Fails if bootstrap.ps1 queries msstore (missing --source winget) or treats winget's already-installed / no-applicable-upgrade exit codes as failures."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-boot-winget-src-") as tmp:
            root = pathlib.Path(tmp)
            scripts_dir = root / "scripts"
            scripts_dir.mkdir()
            copied_bootstrap = scripts_dir / "bootstrap.ps1"
            shutil.copy2(BOOTSTRAP_SCRIPT, copied_bootstrap)

            # Check every winget invocation uses --source winget and never disables TLS/hash verification.
            text = copied_bootstrap.read_text(encoding="ascii")
            self.assertNotIn("--ignore-security-hash", text)
            self.assertNotIn("--source msstore", text)
            self.assertNotIn("'msstore'", text)

            # Run bootstrap.ps1 with an in-process PowerShell winget function returning real Windows HRESULTs:
            # -1978335189 (0x8A15002B UPDATE_NOT_APPLICABLE) and -1978335135 (0x8A150061 PACKAGE_ALREADY_INSTALLED).
            for code in (-1978335189, -1978335135):
                with self.subTest(exit_code=code):
                    log_path = root / f"winget-{code}.log"
                    wrapper = root / f"run-{code}.ps1"
                    wrapper.write_text(
                        f"$logPath = '{log_path.as_posix()}'\n"
                        "function global:winget {\n"
                        "    Add-Content -Path $logPath -Value ($args -join ' ')\n"
                        "    if ($args.Count -gt 0 -and $args[0] -eq 'list') { $global:LASTEXITCODE = 1; return }\n"
                        f"    $global:LASTEXITCODE = {code}\n"
                        "}\n"
                        f"& '{copied_bootstrap.as_posix()}' -SkipRefTrace\n",
                        encoding="ascii",
                    )
                    bin_dir = root / f"bin-{code}"
                    bin_dir.mkdir()
                    write_fake_command(bin_dir, "python", 'printf "Python 3.13.1\\n"; exit 0', "echo Python 3.13.1 & exit /b 0")
                    write_fake_command(
                        bin_dir,
                        "dotnet",
                        'printf "10.0.100 [C:\\\\Program Files\\\\dotnet\\\\sdk]\\n"; exit 0',
                        "echo 10.0.100 [C:\\Program Files\\dotnet\\sdk] & exit /b 0",
                    )
                    res = self._run_ps_file(
                        wrapper,
                        env_overrides={"PATH": str(bin_dir)},
                        cwd=root,
                    )
                    self.assertEqual(res.returncode, 0, res.stderr)
                    calls = [line for line in log_path.read_text(encoding="utf-8").splitlines() if line.strip()]
                    self.assertGreaterEqual(len(calls), 2, f"Expected winget list + install calls, got: {calls}")
                    for line in calls:
                        self.assertIn("--source winget", line, f"winget call missing --source winget: {line}")
                    self.assertNotIn("Missing tools", res.stdout)
                    self.assertNotIn("winget install failed", res.stdout)

    def test_bootstrap_protect_template_origin_locks_public_github_remote(self) -> None:
        """Fails if Protect-TemplateOrigin stops renaming a public ANcpLua/tabularasa origin to push-blocked vorlage or mutates remotes during -DryRun."""
        git_exe = shutil.which("git")
        self.assertIsNotNone(git_exe, "git must be installed")
        with tempfile.TemporaryDirectory(prefix="tabularasa-boot-origin-") as tmp:
            repo = pathlib.Path(tmp) / "repo"
            repo.mkdir()
            (repo / "scripts").mkdir()
            copied_bootstrap = repo / "scripts" / "bootstrap.ps1"
            shutil.copy2(BOOTSTRAP_SCRIPT, copied_bootstrap)

            subprocess.run([git_exe, "init", "-b", "main"], cwd=repo, check=True, capture_output=True)
            subprocess.run(
                [git_exe, "remote", "add", "origin", "https://github.com/ANcpLua/tabularasa.git"],
                cwd=repo,
                check=True,
                capture_output=True,
            )

            # Isolated bin with ONLY a wrapper to real git (no winget, no other tools).
            bin_dir = pathlib.Path(tmp) / "bin"
            bin_dir.mkdir()
            write_fake_command(bin_dir, "git", f'exec "{git_exe}" "$@"', f'"{git_exe}" %*')

            # -DryRun must not touch remotes.
            dry = self._run_ps_file(
                copied_bootstrap,
                "-DryRun",
                "-SkipRefTrace",
                env_overrides={"PATH": str(bin_dir)},
                cwd=repo,
            )
            self.assertEqual(dry.returncode, 0, dry.stderr)
            remotes_after_dry = subprocess.run(
                [git_exe, "-C", str(repo), "remote"], check=True, capture_output=True, text=True
            ).stdout.splitlines()
            self.assertEqual(remotes_after_dry, ["origin"])

            # Real run locks origin -> vorlage with push blocked.
            real = self._run_ps_file(
                copied_bootstrap,
                "-SkipRefTrace",
                env_overrides={"PATH": str(bin_dir)},
                cwd=repo,
            )
            self.assertEqual(real.returncode, 0, real.stderr)
            remotes = subprocess.run(
                [git_exe, "-C", str(repo), "remote"], check=True, capture_output=True, text=True
            ).stdout.splitlines()
            self.assertEqual(remotes, ["vorlage"])
            push_url = subprocess.run(
                [git_exe, "-C", str(repo), "remote", "get-url", "--push", "vorlage"],
                check=True,
                capture_output=True,
                text=True,
            ).stdout.strip()
            self.assertEqual(push_url, "GESPERRT-oeffentliches-GitHub")

    def test_pakete_use_configures_sole_local_source_and_rejects_missing_or_empty_folder(self) -> None:
        """Fails if pakete.ps1 -Use accepts missing/empty folders, leaves nuget.org or packageSourceMapping active, or breaks XML escaping on special characters in paths."""
        with tempfile.TemporaryDirectory(prefix="tabularasa-pakete-use-") as tmp:
            root = pathlib.Path(tmp) / "repo"
            scripts_dir = root / "scripts"
            scripts_dir.mkdir(parents=True)
            copied_pakete = scripts_dir / "pakete.ps1"
            shutil.copy2(PAKETE_SCRIPT, copied_pakete)

            # Missing folder must fail loudly.
            missing_dir = pathlib.Path(tmp) / "does-not-exist"
            res_missing = self._run_ps_file(copied_pakete, "-Use", str(missing_dir), cwd=root)
            self.assertNotEqual(res_missing.returncode, 0)
            self.assertFalse((root / "nuget.config").exists())

            # Empty folder (no .nupkg) must fail loudly.
            empty_dir = pathlib.Path(tmp) / "empty-feed"
            empty_dir.mkdir()
            res_empty = self._run_ps_file(copied_pakete, "-Use", str(empty_dir), cwd=root)
            self.assertNotEqual(res_empty.returncode, 0)
            self.assertFalse((root / "nuget.config").exists())

            # Valid folder with '&' and space in name must produce valid XML with sole local source.
            feed_dir = pathlib.Path(tmp) / "pakete & lokal"
            feed_dir.mkdir()
            (feed_dir / "dummy.1.0.0.nupkg").write_bytes(b"PK\x05\x06" + b"\x00" * 18)

            res_ok = self._run_ps_file(copied_pakete, "-Use", str(feed_dir), cwd=root)
            self.assertEqual(res_ok.returncode, 0, res_ok.stderr)

            nuget_config = root / "nuget.config"
            self.assertTrue(nuget_config.is_file())
            xml_text = nuget_config.read_text(encoding="utf-8")
            self.assertNotIn("nuget.org", xml_text.lower())

            tree = ET.fromstring(xml_text)
            sources = tree.find("packageSources")
            self.assertIsNotNone(sources)
            assert sources is not None
            self.assertIsNotNone(sources.find("clear"))
            adds = sources.findall("add")
            self.assertEqual(len(adds), 1)
            self.assertEqual(pathlib.Path(adds[0].attrib["value"]).resolve(), feed_dir.resolve())

            mapping = tree.find("packageSourceMapping")
            self.assertIsNotNone(mapping)
            assert mapping is not None
            self.assertIsNotNone(mapping.find("clear"))

            disabled = tree.find("disabledPackageSources")
            self.assertIsNotNone(disabled)
            assert disabled is not None
            self.assertIsNotNone(disabled.find("clear"))

    def test_ci_workflow_follows_forgejo17_windows_rules_and_git_checkout_step_works(self) -> None:
        """Fails if ci.yml introduces internet actions (uses:), Forgejo-unsupported directives, drops OpenAPI/Python/Release checks, or if its git checkout script fails on a reused dirty workspace."""
        text = CI_WORKFLOW.read_text(encoding="ascii")

        self.assertRegex(text, r"(?m)^\s*runs-on:\s*windows\s*$")
        self.assertIn('MSBUILDDISABLENODEREUSE: "1"', text)
        self.assertNotRegex(text, r"(?m)^\s*-?\s*uses:")
        self.assertNotRegex(text, r"(?m)^\s*permissions:")
        self.assertNotRegex(text, r"(?m)^\s*container:")
        self.assertNotIn("::set-output", text)
        self.assertNotIn("::set-env", text)
        self.assertNotIn("::add-path", text)
        self.assertIn("dotnet build tabularasa.slnx --configuration Release --no-restore -nr:false", text)
        self.assertIn("openapi/tabularasa.json", text)
        self.assertIn("dotnet test --solution tabularasa.slnx --configuration Release --no-build", text)
        self.assertIn("unittest discover -s tests", text)

        # Execute the exact Checkout step script against a real local bare git repo in a dirty workspace.
        run_blocks = dict(extract_ci_run_blocks(text))
        checkout_key = next(k for k in run_blocks if k.startswith("Checkout"))
        checkout_script = run_blocks[checkout_key]

        git_exe = shutil.which("git")
        self.assertIsNotNone(git_exe, "git must be installed")
        with tempfile.TemporaryDirectory(prefix="tabularasa-ci-checkout-") as tmp:
            base = pathlib.Path(tmp)
            seed = base / "seed"
            bare_parent = base / "server" / "org"
            bare_parent.mkdir(parents=True)
            bare = bare_parent / "app.git"
            work = base / "work"
            work.mkdir()

            subprocess.run([git_exe, "init", "-b", "main", str(seed)], check=True, capture_output=True)
            subprocess.run([git_exe, "-C", str(seed), "config", "user.name", "CI"], check=True, capture_output=True)
            subprocess.run([git_exe, "-C", str(seed), "config", "user.email", "ci@example.invalid"], check=True, capture_output=True)
            (seed / "README.md").write_text("hello from bare repo\n", encoding="utf-8")
            subprocess.run([git_exe, "-C", str(seed), "add", "README.md"], check=True, capture_output=True)
            subprocess.run([git_exe, "-C", str(seed), "commit", "-m", "init"], check=True, capture_output=True)
            sha = subprocess.run(
                [git_exe, "-C", str(seed), "rev-parse", "HEAD"], check=True, capture_output=True, text=True
            ).stdout.strip()

            subprocess.run([git_exe, "init", "--bare", str(bare)], check=True, capture_output=True)
            subprocess.run([git_exe, "-C", str(seed), "push", str(bare), "main:main"], check=True, capture_output=True)

            # Dirty workspace leftover from a previous host-runner job must be removed by checkout.
            (work / "stale-leftover.txt").write_text("must be cleaned", encoding="utf-8")
            step_ps1 = base / "checkout.ps1"
            step_ps1.write_text(checkout_script, encoding="ascii")

            server_url = (base / "server").as_uri()
            res = self._run_ps_file(
                step_ps1,
                env_overrides={
                    "FORGEJO_SERVER_URL": server_url,
                    "FORGEJO_REPOSITORY": "org/app",
                    "FORGEJO_SHA": sha,
                    "FORGEJO_REF": "refs/heads/main",
                    "FORGEJO_EVENT_NAME": "push",
                    "CI_TOKEN": "dummy-token-for-header-check",
                },
                cwd=work,
            )
            self.assertEqual(res.returncode, 0, f"Checkout failed:\nSTDOUT:\n{res.stdout}\nSTDERR:\n{res.stderr}")
            self.assertEqual((work / "README.md").read_text(encoding="utf-8"), "hello from bare repo\n")
            self.assertFalse((work / "stale-leftover.txt").exists())
            checked_sha = subprocess.run(
                [git_exe, "-C", str(work), "rev-parse", "HEAD"], check=True, capture_output=True, text=True
            ).stdout.strip()
            self.assertEqual(checked_sha, sha)


if __name__ == "__main__":
    unittest.main()
