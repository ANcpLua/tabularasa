#!/usr/bin/env python3
"""Read-only technical inventory for legacy .NET / C# / Kotlin codebases.

Scans a directory without building, restoring, modifying any file in the target tree,
or making network calls. Produces a Markdown or JSON report covering projects,
target-framework support dates, package/DLL issues, likely compile blockers,
SQL & connection string locations (never secret values), code smells, and tests.

Python 3.11+, standard library only, Windows-safe (long paths, cp1252, UTF-16, CRLF, BOM).
"""
from __future__ import annotations

import argparse
from collections import defaultdict
from dataclasses import asdict, dataclass, field
import fnmatch
import json
import os
from pathlib import Path
import re
import sys
import urllib.parse
import xml.etree.ElementTree as ET

# Source and retrieval date for .NET end-of-support dates.
SUPPORT_SOURCE = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json"
SUPPORT_DATE = "2026-12-30"

# Base TFM -> (end-of-support ISO date, status note as of SUPPORT_DATE).
DOTNET_SUPPORT_END: dict[str, tuple[str, str]] = {
    "net8.0": ("2026-11-10", "beendet (LTS)"),
    "net9.0": ("2026-11-10", "beendet (STS)"),
    "net10.0": ("2028-11-14", "aktiv (LTS)"),
    "net11.0": ("2028-11-14", "aktiv (STS)"),
}

# Commercial / paid third-party packages & DLL prefixes (lowercase).
PAID_PACKAGE_VENDORS: tuple[tuple[str, tuple[str, ...]], ...] = (
    ("DevExpress", ("devexpress.", "devextreme.")),
    ("Telerik", ("telerik.", "kendo.")),
    ("Syncfusion", ("syncfusion.",)),
    ("Infragistics", ("infragistics.",)),
    ("ComponentOne / MESCIUS", ("c1.", "grapecity.", "mescius.")),
    ("Actipro", ("actiprosoftware.",)),
    ("Stimulsoft", ("stimulsoft.",)),
    ("Aspose", ("aspose.",)),
    ("GemBox", ("gembox.",)),
    ("TX Text Control", ("txtextcontrol.",)),
    ("combit List & Label", ("combit.",)),
    ("Iron Software", ("ironpdf", "ironxl", "ironocr", "ironbarcode", "ironsoftware.")),
    ("SpreadsheetGear", ("spreadsheetgear",)),
    ("LEADTOOLS", ("leadtools.",)),
    ("MindFusion", ("mindfusion.",)),
    ("Nevron", ("nevron.",)),
)

SKIP_DIRS: frozenset[str] = frozenset({
    ".git",
    ".hg",
    ".svn",
    ".vs",
    ".idea",
    "bin",
    "obj",
    "node_modules",
    ".gradle",
    "packages",
    "TestResults",
    ".nuget",
    "__pycache__",
    ".venv",
    ".mypy_cache",
    ".pytest_cache",
})

TEST_PACKAGE_MARKERS: dict[str, str] = {
    "mstest": "MSTest",
    "mstest.sdk": "MSTest",
    "mstest.testframework": "MSTest",
    "mstest.testadapter": "MSTest",
    "xunit": "xUnit",
    "xunit.v3": "xUnit",
    "xunit.core": "xUnit",
    "xunit.extensibility.core": "xUnit",
    "nunit": "NUnit",
    "tunit": "TUnit",
    "tunit.core": "TUnit",
    "tunit.engine": "TUnit",
    "microsoft.net.test.sdk": "Test-SDK",
    "microsoft.testing.platform": "MTP",
}

TEST_PACKAGE_PREFIXES: tuple[tuple[str, str], ...] = (
    ("xunit.v3.", "xUnit"),
    ("mstest.", "MSTest"),
    ("tunit.", "TUnit"),
    ("nunit.", "NUnit"),
)

TEST_PLUMBING_MARKERS: frozenset[str] = frozenset({"Test-SDK", "MTP"})

BLAZOR_PACKAGE_PREFIXES: tuple[str, ...] = (
    "microsoft.aspnetcore.components.webassembly",
    "microsoft.aspnetcore.components.web",
    "mudblazor",
    "radzen.blazor",
    "devexpress.blazor",
    "telerik.ui.for.blazor",
    "syncfusion.blazor",
    "blazorise",
    "blazored.",
)

CS_MODIFIERS: frozenset[str] = frozenset({
    "public",
    "private",
    "protected",
    "internal",
    "static",
    "unsafe",
    "extern",
    "partial",
    "virtual",
    "override",
    "new",
    "sealed",
    "abstract",
})

CS_BRANCH_KEYWORDS: frozenset[str] = frozenset({
    "if",
    "for",
    "foreach",
    "while",
    "case",
    "catch",
    "when",
})

CS_BRANCH_OPS: frozenset[str] = frozenset({"&&", "||", "??", "??="})

KT_BRANCH_KEYWORDS: frozenset[str] = frozenset({
    "if",
    "for",
    "while",
    "when",
    "catch",
})

KT_BRANCH_OPS: frozenset[str] = frozenset({"&&", "||", "?:"})

MSBUILD_PROP_RE = re.compile(r"\$\(([A-Za-z_][A-Za-z0-9_]*)\)")
CONN_KV_RE = re.compile(
    r"(?i)(?:^|[;\s])("
    r"server|data\s+source|initial\s+catalog|database|user\s+id|uid|password|pwd|"
    r"integrated\s+security|trusted_connection|host|port|username|"
    r"trustservercertificate|multipleactiveresultsets|persist\s+security\s+info|"
    r"attachdbfilename|pooling|provider"
    r")\s*="
)
CONN_URI_RE = re.compile(
    r"(?i)\b(?:jdbc:[a-z0-9]+:|postgresql://|postgres://|mssql://|sqlserver://|"
    r"mongodb(?:\+srv)?://|amqps?://|rediss?://)"
)
ENV_CONN_KEY_RE = re.compile(r"(?i)(?:connection_?string|database_?url|db_?conn|sql_?conn)")
JSON_KEY_STRING_RE = re.compile(r'"([^"\\]+)"\s*:\s*"((?:[^"\\]|\\.)*)"')
JSON_KEY_OPEN_OBJ_RE = re.compile(r'"([^"\\]+)"\s*:\s*\{')

SQL_KEYWORDS_NOT_TABLES: frozenset[str] = frozenset({
    "select", "from", "where", "join", "inner", "left", "right", "full", "outer",
    "cross", "on", "and", "or", "not", "in", "is", "null", "as", "set", "values",
    "into", "order", "group", "by", "having", "limit", "offset", "fetch", "top",
    "distinct", "all", "union", "except", "intersect", "case", "when", "then",
    "else", "end", "exists", "if", "begin", "commit", "rollback", "declare",
    "return", "returning", "output", "using", "option", "with", "nolock",
    "the", "a", "an", "this", "that", "your", "our", "my", "any", "each", "some",
})

SQL_AFTER_TABLE_OK: frozenset[str] = frozenset({
    "where", "inner", "left", "right", "full", "outer", "cross", "join",
    "order", "group", "having", "limit", "offset", "fetch", "union", "except",
    "intersect", "set", "values", "output", "returning", "using", "option",
    "on", "with", "as", "for", "go", "and", "or",
})

ENGLISH_REJECT_SELECT_RE = re.compile(
    r"(?i)^select\s+(?:a|an|the|this|that|your|our|my|one|any|some|multiple|new)\s+[a-z]+\s+from\b"
)


# --- Data models ------------------------------------------------------------------


@dataclass(frozen=True)
class Token:
    kind: str  # IDENT, VERBATIM_IDENT, STRING, CHAR, NUMBER, OP, PUNCT
    text: str
    line: int
    has_interpolation_hole: bool = False
    inner_tokens: tuple["Token", ...] = ()


@dataclass
class PackageUsage:
    name: str
    version: str
    project: str
    source: str  # PackageReference, packages.config, Directory.Build.props, Gradle
    paid_vendor: str | None = None


@dataclass
class DllReference:
    name: str
    hint_path: str
    resolved_rel_path: str
    exists: bool
    project: str
    paid_vendor: str | None = None


@dataclass
class MissingProjectRef:
    project: str
    include: str
    expected_rel_path: str


@dataclass
class NugetSource:
    config_file: str
    key: str
    display_location: str
    is_nuget_org: bool
    is_local: bool
    local_exists: bool
    vendor_match: str | None


@dataclass
class ProjectInfo:
    path: str
    name: str
    kind: str
    target_frameworks: list[str]
    support_notes: list[str]
    project_references: list[str] = field(default_factory=list)
    missing_project_references: list[MissingProjectRef] = field(default_factory=list)
    packages: list[PackageUsage] = field(default_factory=list)
    dll_references: list[DllReference] = field(default_factory=list)
    test_frameworks: list[str] = field(default_factory=list)
    parse_error: str | None = None


@dataclass
class SqlHit:
    file: str
    line: int
    kind: str
    tables: list[str]
    composition: str  # statisch, Gefahr (+), Gefahr ($""), Gefahr (+, $""), Gefahr (string.Format)
    is_dangerous: bool


@dataclass
class ConnectionStringHit:
    file: str
    line: int
    source: str
    key_name: str | None = None


@dataclass
class FileMetric:
    file: str
    lines: int
    branches: int


@dataclass
class SmellHit:
    file: str
    line: int
    kind: str
    detail: str = ""


@dataclass
class TestProjectSummary:
    project: str
    frameworks: list[str]
    test_files: int
    test_count: int


@dataclass
class InventoryReport:
    target_display: str
    support_source: str
    support_date: str
    projects: list[ProjectInfo]
    cycles: list[list[str]]
    packages: list[PackageUsage]
    version_conflicts: dict[str, dict[str, list[str]]]
    dll_references: list[DllReference]
    missing_dlls: list[DllReference]
    paid_packages: list[PackageUsage]
    paid_dlls: list[DllReference]
    nuget_sources: list[NugetSource]
    missing_project_refs: list[MissingProjectRef]
    paid_without_nuget_source: list[tuple[str, str, list[str]]]  # (pkg, vendor, projects)
    sql_hits: list[SqlHit]
    connection_strings: list[ConnectionStringHit]
    largest_files: list[FileMetric]
    most_branching_files: list[FileMetric]
    smells: dict[str, list[SmellHit]]
    test_projects: list[TestProjectSummary]
    total_tests: int
    scanned_code_files: int
    skipped_generated_files: int


# --- Windows-safe read-only file helpers ------------------------------------------


def to_windows_long_path(path_str: str) -> str:
    """Prefix an absolute Windows path with \\\\?\\ so paths >260 chars still open."""
    if path_str.startswith("\\\\?\\"):
        return path_str
    if path_str.startswith("\\\\"):
        return "\\\\?\\UNC\\" + path_str.lstrip("\\")
    return "\\\\?\\" + path_str


def _fs_path(path: Path) -> str:
    resolved = os.path.abspath(str(path))
    if os.name == "nt":
        return to_windows_long_path(resolved)
    return resolved


def _is_file(path: Path) -> bool:
    return os.path.isfile(_fs_path(path))


def _is_dir(path: Path) -> bool:
    return os.path.isdir(_fs_path(path))


def decode_bytes_auto(raw: bytes) -> str | None:
    """Decode UTF-8 (with/without BOM), UTF-16 LE/BE, UTF-32, or cp1252. Returns None for binary."""
    if raw.startswith((b"\xff\xfe\x00\x00", b"\x00\x00\xfe\xff")):
        text = raw.decode("utf-32", errors="replace")
    elif raw.startswith((b"\xff\xfe", b"\xfe\xff")):
        text = raw.decode("utf-16", errors="replace")
    elif raw.startswith(b"\xef\xbb\xbf"):
        text = raw.decode("utf-8-sig", errors="replace")
    else:
        if b"\x00" in raw:
            # Heuristic for BOM-less UTF-16: alternating NUL bytes in sample.
            sample = raw[:256]
            even_nuls = sum(1 for b in sample[0::2] if b == 0)
            odd_nuls = sum(1 for b in sample[1::2] if b == 0)
            half = max(1, len(sample) // 2)
            if odd_nuls > half * 0.6 and even_nuls < half * 0.2:
                text = raw.decode("utf-16-le", errors="replace")
            elif even_nuls > half * 0.6 and odd_nuls < half * 0.2:
                text = raw.decode("utf-16-be", errors="replace")
            else:
                return None
        else:
            try:
                text = raw.decode("utf-8")
            except UnicodeDecodeError:
                try:
                    text = raw.decode("cp1252")
                except UnicodeDecodeError:
                    text = raw.decode("latin-1")

    return text.lstrip("\ufeff").replace("\r\n", "\n").replace("\r", "\n")


def read_text_auto(path: Path) -> str | None:
    """Strictly read-only file read supporting BOM, UTF-16, cp1252, CRLF, and Windows long paths."""
    try:
        with open(_fs_path(path), "rb") as handle:
            raw = handle.read()
    except OSError:
        return None
    return decode_bytes_auto(raw)


def rel_posix(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return path.as_posix()


def walk_repo_files(root: Path) -> list[Path]:
    """Deterministically collect all regular files under root without following symlinks."""
    collected: list[Path] = []
    stack: list[Path] = [root]
    while stack:
        current = stack.pop()
        try:
            with os.scandir(_fs_path(current)) as it:
                entries = list(it)
        except OSError:
            continue

        entry_names = {e.name.lower() for e in entries}
        has_gradle = "build.gradle" in entry_names or "build.gradle.kts" in entry_names

        dirs: list[Path] = []
        files: list[Path] = []
        for entry in entries:
            try:
                if entry.is_symlink():
                    continue
                if entry.is_dir(follow_symlinks=False):
                    if entry.name in SKIP_DIRS:
                        continue
                    if has_gradle and entry.name == "build":
                        continue
                    dirs.append(current / entry.name)
                elif entry.is_file(follow_symlinks=False):
                    files.append(current / entry.name)
            except OSError:
                continue

        files.sort(key=lambda p: (p.name.lower(), p.name))
        collected.extend(files)
        dirs.sort(key=lambda p: (p.name.lower(), p.name), reverse=True)
        stack.extend(dirs)

    return collected


# --- Target framework support & paid vendor classification ------------------------


def normalize_tfm(raw: str) -> str:
    cleaned = raw.strip()
    if re.fullmatch(r"v\d+(?:\.\d+)+", cleaned, flags=re.IGNORECASE):
        digits = cleaned[1:].replace(".", "")
        return f"net{digits}"
    return cleaned


def describe_tfm_support(tfm: str) -> str:
    cleaned = normalize_tfm(tfm)
    if not cleaned:
        return "unbekannt"
    if "$(" in cleaned:
        return "unbekannt (MSBuild-Variable)"
    lower = cleaned.lower()
    base = lower.split("-", 1)[0]

    if base in DOTNET_SUPPORT_END:
        end_date, status = DOTNET_SUPPORT_END[base]
        return f"{end_date}, {status}"
    if re.fullmatch(r"net[1-7]\.0", base) or base.startswith("netcoreapp"):
        return "beendet (älter als .NET 8)"
    if re.fullmatch(r"net(?:462|47|471|472|48|481)", base):
        return ".NET Framework (Windows-Lebenszyklus)"
    if re.fullmatch(r"net(?:20|30|35|40|45|451|452|46|461)", base):
        return "beendet (.NET Framework < 4.6.2)"
    if base.startswith("netstandard"):
        return ".NET Standard (Laufzeit-abhängig)"
    if base.startswith(("jvm", "kotlin")):
        return "nicht .NET (JVM/Kotlin)"
    return "unbekannt"


def match_paid_vendor(name: str) -> str | None:
    lower = name.strip().lower()
    if not lower:
        return None
    for vendor, prefixes in PAID_PACKAGE_VENDORS:
        for prefix in prefixes:
            bare = prefix.rstrip(".")
            if lower == bare or lower.startswith(prefix):
                return vendor
    return None


def match_vendor_in_source(key: str, location: str) -> str | None:
    haystack = f"{key} {location}".lower()
    for vendor, prefixes in PAID_PACKAGE_VENDORS:
        tokens = {vendor.lower().split()[0]} | {p.rstrip(".") for p in prefixes if len(p.rstrip(".")) >= 4}
        if any(tok in haystack for tok in tokens):
            return vendor
    return None


# --- XML / MSBuild / Gradle / NuGet parsing ---------------------------------------


def _local_tag(tag: str) -> str:
    return tag.rsplit("}", 1)[-1] if "}" in tag else tag


def _parse_xml_text(text: str) -> ET.Element | None:
    try:
        return ET.fromstring(text)
    except ET.ParseError:
        return None


def _expand_msbuild_props(value: str, props: dict[str, str]) -> str:
    def repl(match: re.Match[str]) -> str:
        name = match.group(1)
        return props.get(name, props.get(name.lower(), match.group(0)))

    prev = value
    for _ in range(4):
        updated = MSBUILD_PROP_RE.sub(repl, prev)
        if updated == prev:
            break
        prev = updated
    return prev


def _extract_msbuild_props(elem: ET.Element, file_path: Path | None = None, _depth: int = 0) -> dict[str, str]:
    props: dict[str, str] = {}
    if file_path is not None and _depth < 3:
        # Load simple relative <Import Project="Version.props" /> / $(MSBuildThisFileDirectory)...
        for node in elem.iter():
            if _local_tag(node.tag) != "Import":
                continue
            raw_proj = (node.attrib.get("Project") or "").strip()
            if not raw_proj or "getpathoffileabove" in raw_proj.lower():
                continue
            expanded = raw_proj.replace("$(MSBuildThisFileDirectory)", "").replace("\\", "/")
            if "$(" in expanded:
                continue
            imp_path = Path(os.path.normpath(str(file_path.parent / expanded)))
            if imp_path != file_path and _is_file(imp_path):
                imp_text = read_text_auto(imp_path)
                imp_elem = _parse_xml_text(imp_text) if imp_text else None
                if imp_elem is not None:
                    props.update(_extract_msbuild_props(imp_elem, imp_path, _depth + 1))

    for pg in elem.iter():
        if _local_tag(pg.tag) != "PropertyGroup":
            continue
        for child in pg:
            key = _local_tag(child.tag)
            val = (child.text or "").strip()
            if val:
                props[key] = val
                props[key.lower()] = val
    return props


def _imports_parent_file(elem: ET.Element, filename: str) -> bool:
    needle = filename.lower()
    for node in elem.iter():
        if _local_tag(node.tag) == "Import":
            proj = (node.attrib.get("Project") or "").lower()
            if needle in proj and ("getpathoffileabove" in proj or ".." in proj):
                return True
    return False


def _collect_props_chain(
    start_dir: Path,
    root: Path,
    props_by_dir: dict[Path, tuple[ET.Element, Path]],
    filename: str,
) -> list[tuple[ET.Element, Path]]:
    """Return MSBuild props elements in parent-to-child order matching MSBuild's nearest-file rule."""
    nearest: tuple[ET.Element, Path] | None = None
    cur = start_dir
    while True:
        if cur in props_by_dir:
            nearest = props_by_dir[cur]
            break
        if cur == root or cur.parent == cur:
            break
        cur = cur.parent

    if nearest is None:
        return []

    chain = [nearest]
    while _imports_parent_file(chain[-1][0], filename):
        parent_dir = chain[-1][1].parent.parent
        found: tuple[ET.Element, Path] | None = None
        scan = parent_dir
        while True:
            if scan in props_by_dir:
                found = props_by_dir[scan]
                break
            if scan == root or scan.parent == scan:
                break
            scan = scan.parent
        if found is None or found[1] == chain[-1][1]:
            break
        chain.append(found)

    chain.reverse()
    return chain


def _extract_cpm_versions(
    start_dir: Path,
    root: Path,
    pkg_props_by_dir: dict[Path, tuple[ET.Element, Path]],
    inherited_props: dict[str, str],
) -> tuple[dict[str, str], list[tuple[str, str]]]:
    """Return (package_id_lower -> version, global_package_refs) from Directory.Packages.props."""
    chain = _collect_props_chain(start_dir, root, pkg_props_by_dir, "Directory.Packages.props")
    props = dict(inherited_props)
    versions: dict[str, str] = {}
    global_refs: list[tuple[str, str]] = []
    for elem, elem_path in chain:
        props.update(_extract_msbuild_props(elem, elem_path))
        for node in elem.iter():
            tag = _local_tag(node.tag)
            if tag == "PackageVersion":
                pkg_id = (node.attrib.get("Include") or node.attrib.get("Update") or "").strip()
                ver = (node.attrib.get("Version") or "").strip()
                if not ver:
                    for ch in node:
                        if _local_tag(ch.tag) == "Version" and ch.text:
                            ver = ch.text.strip()
                if pkg_id and ver:
                    versions[pkg_id.lower()] = _expand_msbuild_props(ver, props)
            elif tag == "GlobalPackageReference":
                pkg_id = (node.attrib.get("Include") or "").strip()
                ver = (node.attrib.get("Version") or "").strip()
                if pkg_id:
                    global_refs.append((pkg_id, _expand_msbuild_props(ver, props)))
    return versions, global_refs


def _extract_package_refs_from_xml(
    elem: ET.Element,
    props: dict[str, str],
    cpm_versions: dict[str, str],
    project_rel: str,
    source_label: str,
) -> list[PackageUsage]:
    found: list[PackageUsage] = []
    for node in elem.iter():
        if _local_tag(node.tag) != "PackageReference":
            continue
        pkg_id = (node.attrib.get("Include") or node.attrib.get("Update") or "").strip()
        if not pkg_id:
            continue
        raw_ver = (
            node.attrib.get("VersionOverride")
            or node.attrib.get("Version")
            or ""
        ).strip()
        if not raw_ver:
            for ch in node:
                if _local_tag(ch.tag) in ("VersionOverride", "Version") and ch.text:
                    raw_ver = ch.text.strip()
                    break
        version = _expand_msbuild_props(raw_ver, props) if raw_ver else cpm_versions.get(pkg_id.lower(), "(unbekannt)")
        found.append(
            PackageUsage(
                name=pkg_id,
                version=version or "(unbekannt)",
                project=project_rel,
                source=source_label,
                paid_vendor=match_paid_vendor(pkg_id),
            )
        )
    return found


def _parse_packages_config(path: Path, project_rel: str) -> list[PackageUsage]:
    text = read_text_auto(path)
    if not text:
        return []
    elem = _parse_xml_text(text)
    if elem is None:
        return []
    out: list[PackageUsage] = []
    for node in elem.iter():
        if _local_tag(node.tag) != "package":
            continue
        pkg_id = (node.attrib.get("id") or "").strip()
        ver = (node.attrib.get("version") or "").strip() or "(unbekannt)"
        if pkg_id:
            out.append(
                PackageUsage(
                    name=pkg_id,
                    version=ver,
                    project=project_rel,
                    source="packages.config",
                    paid_vendor=match_paid_vendor(pkg_id),
                )
            )
    return out


def _sanitize_nuget_source(raw_value: str, config_dir: Path, root: Path) -> tuple[str, bool, bool, bool]:
    """Return (safe_display_location, is_nuget_org, is_local, local_exists). Never leaks credentials."""
    val = raw_value.strip()
    lower = val.lower()
    if lower.startswith(("http://", "https://")):
        parsed = urllib.parse.urlsplit(val)
        host = (parsed.hostname or "").lower()
        is_nuget_org = host == "api.nuget.org" or host.endswith(".nuget.org")
        if is_nuget_org:
            display = f"{parsed.scheme}://{host}{parsed.path}"
        else:
            # Redact path & userinfo so feed API keys embedded in URLs (e.g. DevExpress/Telerik) never leak.
            port_part = f":{parsed.port}" if parsed.port else ""
            display = f"{parsed.scheme}://{host}{port_part}/<pfad-ausgeblendet>"
        return display, is_nuget_org, False, True

    # Local filesystem path (relative to nuget.config or absolute).
    normalized = val.replace("\\", "/")
    candidate = Path(normalized) if os.path.isabs(normalized) else (config_dir / normalized)
    exists = _is_dir(candidate)
    display = rel_posix(candidate.resolve(), root.resolve()) if not os.path.isabs(normalized) else normalized
    return display, False, True, exists


def parse_nuget_configs(files: list[Path], root: Path) -> tuple[list[NugetSource], dict[str, list[str]]]:
    """Parse nuget.config files safely (never reading credentials).

    Returns (active_sources, source_key_lower -> mapped package patterns).
    """
    sources: list[NugetSource] = []
    mappings: dict[str, list[str]] = defaultdict(list)

    for path in files:
        if path.name.lower() != "nuget.config":
            continue
        text = read_text_auto(path)
        if not text:
            continue
        elem = _parse_xml_text(text)
        if elem is None:
            continue

        disabled: set[str] = set()
        for node in elem.iter():
            if _local_tag(node.tag) == "disabledPackageSources":
                for ch in node:
                    if _local_tag(ch.tag) == "add":
                        k = (ch.attrib.get("key") or "").strip().lower()
                        v = (ch.attrib.get("value") or "").strip().lower()
                        if k and v == "true":
                            disabled.add(k)

        local_sources: dict[str, tuple[str, str]] = {}
        for node in elem.iter():
            if _local_tag(node.tag) == "packageSources":
                for ch in node:
                    tag = _local_tag(ch.tag)
                    if tag == "clear":
                        local_sources.clear()
                    elif tag == "remove":
                        k = (ch.attrib.get("key") or "").strip().lower()
                        local_sources.pop(k, None)
                    elif tag == "add":
                        k = (ch.attrib.get("key") or "").strip()
                        v = (ch.attrib.get("value") or "").strip()
                        if k and v:
                            local_sources[k.lower()] = (k, v)

        cfg_rel = rel_posix(path, root)
        for key_low, (key_orig, raw_val) in local_sources.items():
            if key_low in disabled:
                continue
            display, is_org, is_local, local_exists = _sanitize_nuget_source(raw_val, path.parent, root)
            vendor_match = match_vendor_in_source(key_orig, display)
            sources.append(
                NugetSource(
                    config_file=cfg_rel,
                    key=key_orig,
                    display_location=display,
                    is_nuget_org=is_org,
                    is_local=is_local,
                    local_exists=local_exists,
                    vendor_match=vendor_match,
                )
            )

        for node in elem.iter():
            if _local_tag(node.tag) == "packageSourceMapping":
                for ps in node:
                    if _local_tag(ps.tag) != "packageSource":
                        continue
                    ps_key = (ps.attrib.get("key") or "").strip().lower()
                    for pkg_node in ps:
                        if _local_tag(pkg_node.tag) == "package":
                            pat = (pkg_node.attrib.get("pattern") or "").strip().lower()
                            if ps_key and pat:
                                mappings[ps_key].append(pat)

    return sources, dict(mappings)


def _classify_csharp_project(
    sdks: list[str],
    props: dict[str, str],
    packages: list[PackageUsage],
    dll_names: list[str],
    project_files: list[Path],
    has_xaml_item: bool,
) -> tuple[str, list[str]]:
    sdk_low = [s.lower() for s in sdks]
    pkg_lows = {p.name.lower() for p in packages}
    dll_lows = {d.split(",", 1)[0].strip().lower() for d in dll_names}
    exts = {p.suffix.lower() for p in project_files}

    test_fws: list[str] = []
    for pkg in sorted(pkg_lows):
        fw = TEST_PACKAGE_MARKERS.get(pkg)
        if fw is None and "analyzer" not in pkg:
            for pref, pref_fw in TEST_PACKAGE_PREFIXES:
                if pkg.startswith(pref):
                    fw = pref_fw
                    break
        if fw and fw not in test_fws:
            test_fws.append(fw)
    if any("mstest.sdk" in s for s in sdk_low) and "MSTest" not in test_fws:
        test_fws.append("MSTest")
    if props.get("usemicrosofttestingplatform", "").lower() == "true" and not test_fws:
        test_fws.append("MTP")

    real_fws = [fw for fw in test_fws if fw not in TEST_PLUMBING_MARKERS]
    if real_fws:
        test_fws = real_fws

    is_test = (
        props.get("istestproject", "").lower() == "true"
        or bool(test_fws)
    )
    if is_test:
        return "Test", test_fws

    guids = props.get("projecttypeguids", "").lower()
    use_wpf = props.get("usewpf", "").lower() == "true"
    use_winforms = props.get("usewindowsforms", "").lower() == "true"
    output_type = props.get("outputtype", "").lower()

    if (
        use_wpf
        or "{60dc8134-eba5-43b8-bcc9-bb4bc16c2548}" in guids
        or "presentationframework" in dll_lows
        or "presentationcore" in dll_lows
        or has_xaml_item
        or ".xaml" in exts
    ):
        return "WPF", []

    if (
        any("blazorwebassembly" in s for s in sdk_low)
        or ".razor" in exts
        or any(any(p.startswith(pref) for pref in BLAZOR_PACKAGE_PREFIXES) for p in pkg_lows)
    ):
        return "Blazor", []

    if (
        any(s == "microsoft.net.sdk.web" or s.startswith("microsoft.net.sdk.web/") for s in sdk_low)
        or "{349c5851-65df-11da-9384-00065b846f21}" in guids
        or "system.web.http" in dll_lows
        or "microsoft.aspnetcore.openapi" in pkg_lows
        or "microsoft.aspnetcore.mvc" in pkg_lows
    ):
        return "API", []

    if use_winforms or "system.windows.forms" in dll_lows:
        return "WinForms", []

    if output_type in ("exe", "winexe"):
        return "Konsole", []

    return "Bibliothek", []


def _parse_csproj(
    csproj_path: Path,
    root: Path,
    build_props_by_dir: dict[Path, tuple[ET.Element, Path]],
    pkg_props_by_dir: dict[Path, tuple[ET.Element, Path]],
    project_files: list[Path],
) -> ProjectInfo:
    rel = rel_posix(csproj_path, root)
    text = read_text_auto(csproj_path)
    if text is None:
        return ProjectInfo(rel, csproj_path.stem, "Bibliothek", [], ["unbekannt"], parse_error="Datei nicht lesbar")

    elem = _parse_xml_text(text)
    if elem is None:
        return ProjectInfo(rel, csproj_path.stem, "Bibliothek", [], ["unbekannt"], parse_error="Ungültiges XML")

    has_sdk = bool(elem.attrib.get("Sdk")) or any(_local_tag(n.tag) == "Sdk" for n in elem.iter())
    props_chain = (
        _collect_props_chain(csproj_path.parent, root, build_props_by_dir, "Directory.Build.props")
        if has_sdk
        else []
    )
    inherited_props: dict[str, str] = {}
    sdks: list[str] = []
    for prop_elem, prop_path in props_chain:
        inherited_props.update(_extract_msbuild_props(prop_elem, prop_path))
        if prop_elem.attrib.get("Sdk"):
            sdks.append(prop_elem.attrib["Sdk"])

    local_props = _extract_msbuild_props(elem, csproj_path)
    props = {**inherited_props, **local_props}
    if elem.attrib.get("Sdk"):
        sdks.append(elem.attrib["Sdk"])
    for node in elem.iter():
        if _local_tag(node.tag) == "Sdk" and node.attrib.get("Name"):
            sdks.append(node.attrib["Name"])

    cpm_versions, global_pkg_refs = _extract_cpm_versions(csproj_path.parent, root, pkg_props_by_dir, props)

    # Target frameworks: local project definition always beats inherited Directory.Build.props
    raw_tfms = (
        local_props.get("targetframeworks")
        or local_props.get("targetframework")
        or local_props.get("targetframeworkversion")
        or inherited_props.get("targetframeworks")
        or inherited_props.get("targetframework")
        or inherited_props.get("targetframeworkversion")
        or ""
    )
    expanded_tfms = _expand_msbuild_props(raw_tfms, props)
    tfms = [normalize_tfm(t) for t in expanded_tfms.split(";") if t.strip()]
    support_notes = [describe_tfm_support(t) for t in tfms] if tfms else ["unbekannt"]

    # Packages (Directory.Build.props + csproj + packages.config + GlobalPackageReference)
    packages: list[PackageUsage] = []
    seen_pkgs: set[tuple[str, str]] = set()

    def add_pkg(pkg: PackageUsage) -> None:
        key = (pkg.name.lower(), pkg.version)
        if key not in seen_pkgs:
            seen_pkgs.add(key)
            packages.append(pkg)

    for prop_elem, _ in props_chain:
        for p in _extract_package_refs_from_xml(prop_elem, props, cpm_versions, rel, "Directory.Build.props"):
            add_pkg(p)
    for p in _extract_package_refs_from_xml(elem, props, cpm_versions, rel, "PackageReference"):
        add_pkg(p)
    for pkg_id, ver in global_pkg_refs:
        add_pkg(
            PackageUsage(
                name=pkg_id,
                version=ver or "(unbekannt)",
                project=rel,
                source="GlobalPackageReference",
                paid_vendor=match_paid_vendor(pkg_id),
            )
        )
    pkg_cfg = csproj_path.parent / "packages.config"
    if _is_file(pkg_cfg):
        for p in _parse_packages_config(pkg_cfg, rel):
            add_pkg(p)

    # Project references & DLL references & XAML items
    proj_refs: list[str] = []
    missing_proj_refs: list[MissingProjectRef] = []
    dll_refs: list[DllReference] = []
    all_ref_names: list[str] = []
    has_xaml_item = False

    for node in elem.iter():
        tag = _local_tag(node.tag)
        if tag == "ProjectReference":
            inc = (node.attrib.get("Include") or "").strip()
            if not inc:
                continue
            expanded_inc = _expand_msbuild_props(inc, props).replace("\\", "/")
            if "$(" in expanded_inc:
                missing_proj_refs.append(MissingProjectRef(rel, inc, expanded_inc))
                continue
            target = Path(os.path.normpath(str(csproj_path.parent / expanded_inc)))
            target_rel = rel_posix(target, root)
            if _is_file(target):
                proj_refs.append(target_rel)
            else:
                missing_proj_refs.append(MissingProjectRef(rel, inc, target_rel))
        elif tag == "Reference":
            inc = (node.attrib.get("Include") or "").strip()
            if inc:
                all_ref_names.append(inc)
            hint = ""
            for ch in node:
                if _local_tag(ch.tag) == "HintPath" and ch.text:
                    hint = ch.text.strip()
                    break
            if hint:
                expanded_hint = _expand_msbuild_props(hint, props).replace("\\", "/")
                if "$(" in expanded_hint:
                    exists = False
                    resolved_rel = expanded_hint
                else:
                    target = Path(os.path.normpath(str(csproj_path.parent / expanded_hint)))
                    exists = _is_file(target)
                    resolved_rel = rel_posix(target, root)
                short_name = inc.split(",", 1)[0].strip() if inc else Path(expanded_hint).stem
                vendor = match_paid_vendor(short_name) or match_paid_vendor(Path(expanded_hint).stem)
                dll_refs.append(
                    DllReference(
                        name=short_name,
                        hint_path=hint,
                        resolved_rel_path=resolved_rel,
                        exists=exists,
                        project=rel,
                        paid_vendor=vendor,
                    )
                )
        elif tag in ("Page", "ApplicationDefinition"):
            inc = (node.attrib.get("Include") or "").lower()
            if inc.endswith(".xaml"):
                has_xaml_item = True

    kind, test_fws = _classify_csharp_project(sdks, props, packages, all_ref_names, project_files, has_xaml_item)
    return ProjectInfo(
        path=rel,
        name=csproj_path.stem,
        kind=kind,
        target_frameworks=tfms,
        support_notes=support_notes,
        project_references=proj_refs,
        missing_project_references=missing_proj_refs,
        packages=packages,
        dll_references=dll_refs,
        test_frameworks=test_fws,
    )


GRADLE_DEP_RE = re.compile(
    r"""(?m)\b(?:implementation|api|compileOnly|runtimeOnly|testImplementation|testRuntimeOnly)\s*\(?\s*["']([^:"'\s]+:[^:"'\s]+)(?::([^"'\s]+))?["']"""
)
GRADLE_PROJ_REF_RE = re.compile(r"""\bproject\s*\(\s*["']:([^"']+)["']\s*\)""")
GRADLE_JVM_RE = re.compile(r"""(?:jvmToolchain\s*\(\s*(\d+)\s*\)|jvmTarget(?:\s*=\s*|\.\s*set\s*\(\s*JvmTarget\.JVM_)["']?(\d+(?:\.\d+)?)["']?)""")


def _parse_gradle_kotlin_project(
    gradle_path: Path,
    root: Path,
    project_files: list[Path],
    all_gradle_dirs: dict[str, Path],
) -> ProjectInfo | None:
    text = read_text_auto(gradle_path)
    if text is None:
        return None
    has_kt = any(p.suffix.lower() == ".kt" for p in project_files)
    mentions_kotlin = bool(re.search(r"(?i)\bkotlin\b", text))
    if not has_kt and not mentions_kotlin:
        return None
    # Skip pure root aggregator build.gradle.kts with no Kotlin sources and only apply false plugins.
    if not has_kt and "apply false" in text and "dependencies" not in text:
        return None

    rel = rel_posix(gradle_path, root)
    jvm_match = GRADLE_JVM_RE.search(text)
    if jvm_match:
        ver = jvm_match.group(1) or jvm_match.group(2)
        tfms = [f"JVM {ver} (Kotlin)"]
    else:
        tfms = ["Kotlin/JVM"]
    support_notes = [describe_tfm_support(t) for t in tfms]

    packages: list[PackageUsage] = []
    test_fws: list[str] = []
    for match in GRADLE_DEP_RE.finditer(text):
        coord = match.group(1)
        ver = match.group(2) or "(BOM/unbekannt)"
        packages.append(
            PackageUsage(
                name=coord,
                version=ver,
                project=rel,
                source="Gradle",
                paid_vendor=match_paid_vendor(coord),
            )
        )
        coord_low = coord.lower()
        if "junit" in coord_low and "JUnit" not in test_fws:
            test_fws.append("JUnit")
        elif "kotlin-test" in coord_low and "kotlin-test" not in test_fws:
            test_fws.append("kotlin-test")
        elif "kotest" in coord_low and "Kotest" not in test_fws:
            test_fws.append("Kotest")

    proj_refs: list[str] = []
    missing_refs: list[MissingProjectRef] = []
    for match in GRADLE_PROJ_REF_RE.finditer(text):
        sub_key = match.group(1).replace(":", "/").strip("/")
        target_gradle = all_gradle_dirs.get(sub_key.lower())
        if target_gradle is not None:
            proj_refs.append(rel_posix(target_gradle, root))
        else:
            missing_refs.append(MissingProjectRef(rel, f":{match.group(1)}", sub_key))

    return ProjectInfo(
        path=rel,
        name=gradle_path.parent.name,
        kind="Kotlin",
        target_frameworks=tfms,
        support_notes=support_notes,
        project_references=proj_refs,
        missing_project_references=missing_refs,
        packages=packages,
        dll_references=[],
        test_frameworks=test_fws,
    )


def find_cycles(edges: dict[str, list[str]], limit: int = 50) -> list[list[str]]:
    """Find deduplicated elementary directed cycles in the project dependency graph."""
    nodes = sorted(edges.keys())
    found: list[list[str]] = []
    seen: set[tuple[str, ...]] = set()

    for start in nodes:
        if len(found) >= limit:
            break
        stack: list[tuple[str, list[str]]] = [(start, [start])]
        while stack and len(found) < limit:
            curr, path = stack.pop()
            for nxt in sorted(edges.get(curr, [])):
                if nxt == start:
                    cyc = path + [start]
                    key = tuple(path)
                    if key not in seen:
                        seen.add(key)
                        found.append(cyc)
                elif nxt > start and nxt not in path:
                    stack.append((nxt, path + [nxt]))

    found.sort()
    return found


# --- Small C# / Kotlin Lexer (comments & strings never cause false code hits) -----


def _count_newlines(chunk: str) -> int:
    return chunk.count("\n")


def tokenize_csharp(source: str, start_line: int = 1) -> list[Token]:
    """Single-pass O(n) C# lexer handling comments, raw/verbatim/interpolated strings, and preprocessor lines."""
    tokens: list[Token] = []
    n = len(source)
    i = 0
    line = start_line
    at_line_start = True

    def lex_interpolated_hole(pos: int, cur_line: int, close_braces: int) -> tuple[int, int, list[Token]]:
        """Lex C# tokens inside an interpolation hole until matching closing brace(s) or format ':'."""
        inner_parts: list[str] = []
        hole_start_line = cur_line
        brace_depth = 0
        paren_depth = 0
        bracket_depth = 0
        in_format = False
        p = pos

        while p < n:
            ch = source[p]
            # Check closing braces at depth 0
            if brace_depth == 0 and paren_depth == 0 and bracket_depth == 0:
                if source.startswith("}" * close_braces, p):
                    p += close_braces
                    break
                if ch == ":" and not in_format:
                    in_format = True
                    p += 1
                    continue

            if in_format:
                if ch == "\n":
                    cur_line += 1
                p += 1
                continue

            # Skip comments inside hole
            if ch == "/" and p + 1 < n and source[p + 1] == "/":
                end = source.find("\n", p + 2)
                if end == -1:
                    p = n
                    break
                inner_parts.append("\n")
                cur_line += 1
                p = end + 1
                continue
            if ch == "/" and p + 1 < n and source[p + 1] == "*":
                end = source.find("*/", p + 2)
                if end == -1:
                    cur_line += _count_newlines(source[p:])
                    p = n
                    break
                chunk = source[p : end + 2]
                nl = _count_newlines(chunk)
                inner_parts.append("\n" * nl + " ")
                cur_line += nl
                p = end + 2
                continue

            # Skip nested string/char literals inside hole while preserving text for recursive lex
            if ch == '"':
                start_q = p
                p += 1
                while p < n:
                    if source[p] == "\\" and p + 1 < n:
                        if source[p + 1] == "\n":
                            cur_line += 1
                        p += 2
                        continue
                    if source[p] == '"':
                        p += 1
                        break
                    if source[p] == "\n":
                        cur_line += 1
                    p += 1
                inner_parts.append(source[start_q:p])
                continue
            if ch == "'":
                start_q = p
                p += 1
                while p < n:
                    if source[p] == "\\" and p + 1 < n:
                        p += 2
                        continue
                    if source[p] == "'":
                        p += 1
                        break
                    if source[p] == "\n":
                        cur_line += 1
                    p += 1
                inner_parts.append(source[start_q:p])
                continue

            if ch == "{":
                brace_depth += 1
            elif ch == "}":
                brace_depth = max(0, brace_depth - 1)
            elif ch == "(":
                paren_depth += 1
            elif ch == ")":
                paren_depth = max(0, paren_depth - 1)
            elif ch == "[":
                bracket_depth += 1
            elif ch == "]":
                bracket_depth = max(0, bracket_depth - 1)
            elif ch == "\n":
                cur_line += 1

            inner_parts.append(ch)
            p += 1

        inner_src = "".join(inner_parts)
        inner_tokens = tokenize_csharp(inner_src, start_line=hole_start_line) if inner_src.strip() else []
        return p, cur_line, inner_tokens

    while i < n:
        ch = source[i]

        # Whitespace
        if ch in " \t\f\v":
            i += 1
            continue
        if ch == "\n":
            line += 1
            i += 1
            at_line_start = True
            continue

        # Preprocessor directive (#region, #if, #pragma, ...)
        if ch == "#" and at_line_start:
            end = source.find("\n", i)
            if end == -1:
                break
            i = end + 1
            line += 1
            at_line_start = True
            continue

        at_line_start = False

        # Single-line comment
        if ch == "/" and i + 1 < n and source[i + 1] == "/":
            end = source.find("\n", i + 2)
            if end == -1:
                break
            i = end + 1
            line += 1
            at_line_start = True
            continue

        # Multi-line comment
        if ch == "/" and i + 1 < n and source[i + 1] == "*":
            end = source.find("*/", i + 2)
            if end == -1:
                break
            line += _count_newlines(source[i : end + 2])
            i = end + 2
            continue

        # String literals: raw ("""..."""), interpolated raw ($"""..."""), verbatim (@"..."),
        # interpolated ($"...", $@"...", @$"..."), and regular ("...")
        if ch in ('"', "$", "@"):
            # Count leading $ signs for raw or regular interpolated strings
            p = i
            dollars = 0
            verbatim = False
            if source[p] == "@":
                if p + 1 < n and source[p + 1] == "$":
                    verbatim = True
                    dollars = 1
                    p += 2
                elif p + 1 < n and source[p + 1] == '"':
                    verbatim = True
                    p += 1
            elif source[p] == "$":
                while p < n and source[p] == "$":
                    dollars += 1
                    p += 1
                if dollars == 1 and p < n and source[p] == "@":
                    verbatim = True
                    p += 1

            if p < n and source[p] == '"':
                tok_line = line
                # Check raw string literal (3+ consecutive double quotes, not verbatim)
                q_end = p
                while q_end < n and source[q_end] == '"':
                    q_end += 1
                q_count = q_end - p

                if not verbatim and q_count >= 3:
                    # Raw string literal (optionally interpolated if dollars > 0)
                    closing = '"' * q_count
                    p = q_end
                    parts: list[str] = []
                    inner_tokens_all: list[Token] = []
                    has_hole = False
                    while p < n:
                        if source.startswith(closing, p):
                            p += q_count
                            break
                        if dollars > 0 and source[p] == "{":
                            b_end = p
                            while b_end < n and source[b_end] == "{":
                                b_end += 1
                            b_count = b_end - p
                            if b_count >= dollars:
                                extra = b_count - dollars
                                if extra > 0:
                                    parts.append("{" * extra)
                                has_hole = True
                                parts.append("{expr}")
                                p, line, inner = lex_interpolated_hole(b_end, line, dollars)
                                inner_tokens_all.extend(inner)
                                continue
                            parts.append("{" * b_count)
                            p = b_end
                            continue
                        if source[p] == "\n":
                            line += 1
                        parts.append(source[p])
                        p += 1
                    # Optional u8 suffix
                    if p + 1 < n and source[p : p + 2].lower() == "u8":
                        p += 2
                    tokens.append(Token("STRING", "".join(parts), tok_line, has_hole, tuple(inner_tokens_all)))
                    i = p
                    continue

                if verbatim:
                    p += 1
                    parts = []
                    inner_tokens_all = []
                    has_hole = False
                    while p < n:
                        c = source[p]
                        if c == '"':
                            if p + 1 < n and source[p + 1] == '"':
                                parts.append('"')
                                p += 2
                                continue
                            p += 1
                            break
                        if dollars > 0 and c == "{":
                            if p + 1 < n and source[p + 1] == "{":
                                parts.append("{")
                                p += 2
                                continue
                            has_hole = True
                            parts.append("{expr}")
                            p, line, inner = lex_interpolated_hole(p + 1, line, 1)
                            inner_tokens_all.extend(inner)
                            continue
                        if dollars > 0 and c == "}" and p + 1 < n and source[p + 1] == "}":
                            parts.append("}")
                            p += 2
                            continue
                        if c == "\n":
                            line += 1
                        parts.append(c)
                        p += 1
                    if p + 1 < n and source[p : p + 2].lower() == "u8":
                        p += 2
                    tokens.append(Token("STRING", "".join(parts), tok_line, has_hole, tuple(inner_tokens_all)))
                    i = p
                    continue

                # Regular or $"..." string
                p += 1
                parts = []
                inner_tokens_all = []
                has_hole = False
                while p < n:
                    c = source[p]
                    if c == "\\" and p + 1 < n:
                        nxt = source[p + 1]
                        escape_map = {"n": "\n", "r": "\r", "t": "\t", '"': '"', "\\": "\\"}
                        parts.append(escape_map.get(nxt, nxt))
                        if nxt == "\n":
                            line += 1
                        p += 2
                        continue
                    if c == '"':
                        p += 1
                        break
                    if dollars > 0 and c == "{":
                        if p + 1 < n and source[p + 1] == "{":
                            parts.append("{")
                            p += 2
                            continue
                        has_hole = True
                        parts.append("{expr}")
                        p, line, inner = lex_interpolated_hole(p + 1, line, 1)
                        inner_tokens_all.extend(inner)
                        continue
                    if dollars > 0 and c == "}" and p + 1 < n and source[p + 1] == "}":
                        parts.append("}")
                        p += 2
                        continue
                    if c == "\n":
                        line += 1
                        p += 1
                        break
                    parts.append(c)
                    p += 1
                if p + 1 < n and source[p : p + 2].lower() == "u8":
                    p += 2
                tokens.append(Token("STRING", "".join(parts), tok_line, has_hole, tuple(inner_tokens_all)))
                i = p
                continue

            # Verbatim identifier like @if, @class
            if ch == "@" and i + 1 < n and (source[i + 1].isalpha() or source[i + 1] == "_"):
                j = i + 2
                while j < n and (source[j].isalnum() or source[j] == "_"):
                    j += 1
                tokens.append(Token("VERBATIM_IDENT", source[i:j], line))
                i = j
                continue

        # Char literal
        if ch == "'":
            tok_line = line
            p = i + 1
            while p < n:
                if source[p] == "\\" and p + 1 < n:
                    p += 2
                    continue
                if source[p] == "'":
                    p += 1
                    break
                if source[p] == "\n":
                    line += 1
                    p += 1
                    break
                p += 1
            tokens.append(Token("CHAR", source[i:p], tok_line))
            i = p
            continue

        # Identifier / keyword
        if ch.isalpha() or ch == "_":
            j = i + 1
            while j < n and (source[j].isalnum() or source[j] == "_"):
                j += 1
            tokens.append(Token("IDENT", source[i:j], line))
            i = j
            continue

        # Number literal
        if ch.isdigit():
            j = i + 1
            while j < n and (source[j].isalnum() or source[j] in "._"):
                j += 1
            tokens.append(Token("NUMBER", source[i:j], line))
            i = j
            continue

        # Multi-character operators
        three = source[i : i + 3]
        if three == "??=":
            tokens.append(Token("OP", three, line))
            i += 3
            continue

        two = source[i : i + 2]
        if two in ("&&", "||", "??", "?.", "?[", "=>", "+=", "-=", "==", "!=", "<=", ">=", "::"):
            tokens.append(Token("OP", two, line))
            i += 2
            continue

        if ch in "+-*/%&|^!~<>=":
            tokens.append(Token("OP", ch, line))
        else:
            tokens.append(Token("PUNCT", ch, line))
        i += 1

    return tokens


def tokenize_kotlin(source: str, start_line: int = 1) -> list[Token]:
    """Single-pass O(n) Kotlin lexer handling nested block comments and interpolated/raw strings."""
    tokens: list[Token] = []
    n = len(source)
    i = 0
    line = start_line

    while i < n:
        ch = source[i]
        if ch in " \t\f\v":
            i += 1
            continue
        if ch == "\n":
            line += 1
            i += 1
            continue
        if ch == "/" and i + 1 < n and source[i + 1] == "/":
            end = source.find("\n", i + 2)
            if end == -1:
                break
            i = end + 1
            line += 1
            continue
        if ch == "/" and i + 1 < n and source[i + 1] == "*":
            depth = 1
            p = i + 2
            while p < n and depth > 0:
                if source[p : p + 2] == "/*":
                    depth += 1
                    p += 2
                elif source[p : p + 2] == "*/":
                    depth -= 1
                    p += 2
                else:
                    if source[p] == "\n":
                        line += 1
                    p += 1
            i = p
            continue

        # Triple-quoted raw string
        if source.startswith('"""', i):
            tok_line = line
            p = i + 3
            parts: list[str] = []
            has_hole = False
            while p < n:
                if source.startswith('"""', p):
                    p += 3
                    break
                if source[p] == "$" and p + 1 < n and (source[p + 1] == "{" or source[p + 1].isalpha() or source[p + 1] == "_"):
                    has_hole = True
                    parts.append("{expr}")
                    if source[p + 1] == "{":
                        depth = 1
                        p += 2
                        while p < n and depth > 0:
                            if source[p] == "{":
                                depth += 1
                            elif source[p] == "}":
                                depth -= 1
                            elif source[p] == "\n":
                                line += 1
                            p += 1
                    else:
                        p += 2
                        while p < n and (source[p].isalnum() or source[p] == "_"):
                            p += 1
                    continue
                if source[p] == "\n":
                    line += 1
                parts.append(source[p])
                p += 1
            tokens.append(Token("STRING", "".join(parts), tok_line, has_hole))
            i = p
            continue

        # Regular Kotlin string
        if ch == '"':
            tok_line = line
            p = i + 1
            parts = []
            has_hole = False
            while p < n:
                c = source[p]
                if c == "\\" and p + 1 < n:
                    parts.append(source[p + 1])
                    p += 2
                    continue
                if c == '"':
                    p += 1
                    break
                if c == "$" and p + 1 < n and (source[p + 1] == "{" or source[p + 1].isalpha() or source[p + 1] == "_"):
                    has_hole = True
                    parts.append("{expr}")
                    if source[p + 1] == "{":
                        depth = 1
                        p += 2
                        while p < n and depth > 0:
                            if source[p] == "{":
                                depth += 1
                            elif source[p] == "}":
                                depth -= 1
                            elif source[p] == "\n":
                                line += 1
                            p += 1
                    else:
                        p += 2
                        while p < n and (source[p].isalnum() or source[p] == "_"):
                            p += 1
                    continue
                if c == "\n":
                    line += 1
                    p += 1
                    break
                parts.append(c)
                p += 1
            tokens.append(Token("STRING", "".join(parts), tok_line, has_hole))
            i = p
            continue

        if ch == "'":
            tok_line = line
            p = i + 1
            while p < n:
                if source[p] == "\\" and p + 1 < n:
                    p += 2
                    continue
                if source[p] == "'":
                    p += 1
                    break
                p += 1
            tokens.append(Token("CHAR", source[i:p], tok_line))
            i = p
            continue

        if ch.isalpha() or ch == "_":
            j = i + 1
            while j < n and (source[j].isalnum() or source[j] == "_"):
                j += 1
            tokens.append(Token("IDENT", source[i:j], line))
            i = j
            continue

        if ch.isdigit():
            j = i + 1
            while j < n and (source[j].isalnum() or source[j] in "._"):
                j += 1
            tokens.append(Token("NUMBER", source[i:j], line))
            i = j
            continue

        two = source[i : i + 2]
        if two in ("&&", "||", "?:", "?.", "+=", "==", "!=", "<=", ">=", "->"):
            tokens.append(Token("OP", two, line))
            i += 2
            continue

        if ch in "+-*/%&|^!~<>=":
            tokens.append(Token("OP", ch, line))
        else:
            tokens.append(Token("PUNCT", ch, line))
        i += 1

    return tokens


def extract_razor_code_blocks(text: str) -> list[tuple[int, str]]:
    """Extract @code { ... } and @functions { ... } blocks with their 1-based start line."""
    # Blank out Razor comments @* ... *@ preserving newlines so line numbers stay exact.
    cleaned = re.sub(
        r"@\*.*?\*@",
        lambda m: "\n" * m.group(0).count("\n"),
        text,
        flags=re.DOTALL,
    )
    blocks: list[tuple[int, str]] = []
    for match in re.finditer(r"@(?:code|functions)\s*\{", cleaned):
        brace_start = match.end() - 1
        start_line = cleaned.count("\n", 0, brace_start) + 1
        depth = 0
        p = brace_start
        in_str = False
        in_line_comment = False
        in_block_comment = False
        while p < len(cleaned):
            ch = cleaned[p]
            if in_line_comment:
                if ch == "\n":
                    in_line_comment = False
                p += 1
                continue
            if in_block_comment:
                if cleaned[p : p + 2] == "*/":
                    in_block_comment = False
                    p += 2
                    continue
                p += 1
                continue
            if in_str:
                if ch == "\\" and p + 1 < len(cleaned):
                    p += 2
                    continue
                if ch == '"':
                    in_str = False
                p += 1
                continue
            if cleaned[p : p + 2] == "//":
                in_line_comment = True
                p += 2
                continue
            if cleaned[p : p + 2] == "/*":
                in_block_comment = True
                p += 2
                continue
            if ch == '"':
                in_str = True
                p += 1
                continue
            if ch == "{":
                depth += 1
            elif ch == "}":
                depth -= 1
                if depth == 0:
                    blocks.append((start_line, cleaned[brace_start + 1 : p]))
                    break
            p += 1
    return blocks


def is_auto_generated_cs(text: str) -> bool:
    for line in text.splitlines()[:10]:
        stripped = line.strip().lower()
        if stripped.startswith(("//", "/*")) and ("<auto-generated" in stripped or "<autogenerated" in stripped):
            return True
    return False


# --- SQL & Connection String Detection --------------------------------------------


def _clean_table_ident(raw: str) -> str | None:
    cleaned = raw.strip().rstrip(",;)")
    if not cleaned or cleaned.startswith("("):
        return None
    if cleaned == "{expr}" or "{expr}" in cleaned:
        return "(dynamisch)"
    cleaned = cleaned.replace("[", "").replace("]", "").replace('"', "").replace("`", "")
    if not cleaned:
        return None
    low = cleaned.lower()
    if low in SQL_KEYWORDS_NOT_TABLES:
        return None
    if not re.fullmatch(r"[A-Za-z_#@][A-Za-z0-9_.$#-]*", cleaned):
        return None
    return cleaned


def _extract_tables(sql: str, kind: str) -> list[str]:
    tables: list[str] = []

    def add(raw: str) -> None:
        ident = _clean_table_ident(raw)
        if ident and ident not in tables:
            tables.append(ident)

    ident_pat = r"(?:\{expr\}|(?:\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_#@][A-Za-z0-9_$-]*)(?:\.(?:\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_][A-Za-z0-9_$-]*))*)"

    if kind == "SELECT":
        for m in re.finditer(rf"(?i)\b(?:FROM|JOIN)\s+({ident_pat})", sql):
            add(m.group(1))
    elif kind == "INSERT":
        for m in re.finditer(rf"(?i)\bINTO\s+({ident_pat})", sql):
            add(m.group(1))
        for m in re.finditer(rf"(?i)\b(?:FROM|JOIN)\s+({ident_pat})", sql):
            add(m.group(1))
    elif kind == "UPDATE":
        for m in re.finditer(rf"(?i)\bUPDATE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?({ident_pat})", sql):
            add(m.group(1))
        for m in re.finditer(rf"(?i)\b(?:FROM|JOIN)\s+({ident_pat})", sql):
            add(m.group(1))
    elif kind == "DELETE":
        for m in re.finditer(rf"(?i)\b(?:FROM|JOIN)\s+({ident_pat})", sql):
            add(m.group(1))
    elif kind == "MERGE":
        for m in re.finditer(rf"(?i)\bMERGE\s+(?:INTO\s+)?({ident_pat})", sql):
            add(m.group(1))
        for m in re.finditer(rf"(?i)\bUSING\s+({ident_pat})", sql):
            add(m.group(1))
    elif kind in ("CREATE", "ALTER", "DROP", "TRUNCATE"):
        for m in re.finditer(
            rf"(?i)\b(?:TABLE|VIEW|INDEX|PROCEDURE|PROC|FUNCTION|TRIGGER)\s+(?:IF\s+(?:NOT\s+)?EXISTS\s+)?({ident_pat})",
            sql,
        ):
            add(m.group(1))
    elif kind == "EXEC":
        for m in re.finditer(rf"(?i)\bEXEC(?:UTE)?\s+({ident_pat})", sql):
            add(m.group(1))

    return tables


def classify_sql_text(raw_text: str) -> tuple[str, list[str]] | None:
    """Return (SQL kind, tables) if raw_text looks like real SQL, else None."""
    normalized = " ".join(raw_text.split()).strip()
    if len(normalized) < 8:
        return None
    # Strip optional leading SQL session statements like SET NOCOUNT ON; or CTE WITH x AS (...)
    probe = re.sub(r"(?i)^(?:SET\s+NOCOUNT\s+(?:ON|OFF)\s*;\s*)+", "", normalized)
    if re.match(r"(?i)^WITH\s+[A-Za-z_][A-Za-z0-9_]*\s*(?:\([^)]*\)\s*)?AS\s*\(", probe):
        # Find main statement after CTE
        m_main = re.search(r"(?i)\)\s*(SELECT|INSERT|UPDATE|DELETE|MERGE)\b", probe)
        if m_main:
            probe = probe[m_main.start(1) :]

    # SELECT
    if re.match(r"(?i)^SELECT\b", probe):
        if ENGLISH_REJECT_SELECT_RE.match(probe) and not re.search(
            r"(?i)\b(?:WHERE|JOIN|ORDER\s+BY|GROUP\s+BY|HAVING|LIMIT|OFFSET)\b|[*=@\[]", probe
        ):
            return None
        from_match = re.search(
            r"(?i)\bFROM\s+(\{expr\}|\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_#@][A-Za-z0-9_.$#-]*)(?:\s+([A-Za-z_][A-Za-z0-9_]*))?",
            probe,
        )
        if from_match:
            tbl = from_match.group(1).strip("[]\"`").lower()
            next_word = (from_match.group(2) or "").lower()
            if tbl in SQL_KEYWORDS_NOT_TABLES:
                return None
            # Guard against English phrases like "Select items from list box"
            if next_word and next_word not in SQL_AFTER_TABLE_OK:
                has_sql_clues = bool(
                    re.search(r"(?i)\b(?:WHERE|JOIN|ORDER\s+BY|GROUP\s+BY|HAVING|LIMIT|OFFSET|AS|DISTINCT|TOP)\b|[*=@,.(\[]|\{expr\}", probe)
                )
                if not has_sql_clues:
                    return None
            return "SELECT", _extract_tables(probe, "SELECT")
        # Scalar SQL SELECT without FROM (e.g., SELECT SCOPE_IDENTITY(), SELECT @@IDENTITY, SELECT COUNT(*))
        if re.match(r"(?i)^SELECT\s+(?:@@[A-Za-z_]+|SCOPE_IDENTITY\s*\(|LAST_INSERT_ROWID\s*\(|COUNT\s*\(|1\b(?:\s*;|$))", probe):
            return "SELECT", []
        return None

    # INSERT
    if re.match(r"(?i)^INSERT\s+(?:OR\s+(?:IGNORE|REPLACE|ABORT|FAIL|ROLLBACK)\s+)?INTO\s+(?:\{expr\}|[\[\"`A-Za-z_])", probe):
        tables = _extract_tables(probe, "INSERT")
        if not tables and "{expr}" not in probe:
            return None
        return "INSERT", tables

    # UPDATE
    if re.match(r"(?i)^UPDATE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?(?:\{expr\}|[\[\"`A-Za-z_][A-Za-z0-9_.$\[\]\"`-]*)\s+SET\b", probe):
        return "UPDATE", _extract_tables(probe, "UPDATE")

    # DELETE
    del_match = re.match(
        r"(?i)^DELETE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?FROM\s+(\{expr\}|\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_#@][A-Za-z0-9_.$#-]*)(?:\s+([A-Za-z_][A-Za-z0-9_]*))?",
        probe,
    )
    if del_match:
        tbl = del_match.group(1).strip("[]\"`").lower()
        next_word = (del_match.group(2) or "").lower()
        if tbl in SQL_KEYWORDS_NOT_TABLES:
            return None
        if next_word and next_word not in SQL_AFTER_TABLE_OK:
            if not re.search(r"(?i)\b(?:WHERE|JOIN|USING|RETURNING|OUTPUT)\b|[=@\[]|\{expr\}", probe):
                return None
        return "DELETE", _extract_tables(probe, "DELETE")

    # MERGE
    if re.match(r"(?i)^MERGE\s+(?:INTO\s+)?(?:\{expr\}|[\[\"`A-Za-z_]).*\bUSING\b", probe):
        return "MERGE", _extract_tables(probe, "MERGE")

    # DDL: CREATE / ALTER / DROP / TRUNCATE
    ddl_match = re.match(
        r"(?i)^(CREATE|ALTER|DROP|TRUNCATE)\s+(?:OR\s+REPLACE\s+)?(?:TEMP(?:ORARY)?\s+)?(?:UNIQUE\s+)?(?:TABLE|VIEW|INDEX|PROCEDURE|PROC|FUNCTION|TRIGGER|SCHEMA|DATABASE)\b",
        probe,
    )
    if ddl_match:
        kind = ddl_match.group(1).upper()
        return kind, _extract_tables(probe, kind)

    # Stored procedures: EXEC / EXECUTE
    if re.match(r"(?i)^EXEC(?:UTE)?\s+(?:dbo\.|sp_|xp_|[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*)", probe):
        return "EXEC", _extract_tables(probe, "EXEC")

    return None


def looks_like_connection_string(text: str) -> bool:
    if CONN_URI_RE.search(text):
        return True
    keys = {m.group(1).lower().replace(" ", "") for m in CONN_KV_RE.finditer(text)}
    if len(keys) >= 2:
        return True
    if "datasource" in keys and (".db" in text.lower() or ".sqlite" in text.lower() or ":memory:" in text.lower()):
        return True
    return False


def scan_config_connection_strings(path: Path, rel: str) -> list[ConnectionStringHit]:
    """Scan JSON, XML .config, and .env files for connection string locations (never values!)."""
    name_low = path.name.lower()
    suffix_low = path.suffix.lower()
    hits: list[ConnectionStringHit] = []

    if name_low in ("packages.config", "nuget.config"):
        return hits

    text = read_text_auto(path)
    if not text:
        return hits

    if suffix_low == ".json" and ("appsettings" in name_low or "launchsettings" in name_low or "config" in name_low):
        # Track brace depth for "ConnectionStrings": { ... }
        in_conn_obj = False
        conn_depth = 0
        depth = 0
        for lineno, line_text in enumerate(text.splitlines(), start=1):
            open_match = JSON_KEY_OPEN_OBJ_RE.search(line_text)
            if open_match and open_match.group(1).lower() == "connectionstrings":
                in_conn_obj = True
                conn_depth = depth + 1

            for km in JSON_KEY_STRING_RE.finditer(line_text):
                key = km.group(1)
                val = km.group(2)
                if not val.strip():
                    continue
                prefix = line_text[: km.start()]
                cur_depth = depth + prefix.count("{") - prefix.count("}")
                if in_conn_obj and cur_depth >= conn_depth:
                    hits.append(ConnectionStringHit(rel, lineno, "JSON-Konfiguration", f"ConnectionStrings:{key}"))
                elif "connectionstring" in key.lower() or looks_like_connection_string(val):
                    hits.append(ConnectionStringHit(rel, lineno, "JSON-Konfiguration", key))

            depth += line_text.count("{") - line_text.count("}")
            if in_conn_obj and depth < conn_depth:
                in_conn_obj = False
        return hits

    if suffix_low == ".config":
        # Blank XML comments while preserving line numbers
        cleaned = re.sub(
            r"<!--.*?-->",
            lambda m: "\n" * m.group(0).count("\n"),
            text,
            flags=re.DOTALL,
        )
        in_conn_section = False
        for lineno, line_text in enumerate(cleaned.splitlines(), start=1):
            if re.search(r"(?i)<\s*connectionStrings\b", line_text):
                in_conn_section = True
            if in_conn_section and re.search(r"(?i)<\s*add\b", line_text):
                name_m = re.search(r'(?i)\bname\s*=\s*"([^"]+)"', line_text)
                key_name = name_m.group(1) if name_m else None
                hits.append(ConnectionStringHit(rel, lineno, "XML-Konfiguration", key_name))
            elif re.search(r'(?i)\bconnectionString\s*=\s*"[^"]+"', line_text):
                name_m = re.search(r'(?i)\b(?:name|key)\s*=\s*"([^"]+)"', line_text)
                hits.append(ConnectionStringHit(rel, lineno, "XML-Konfiguration", name_m.group(1) if name_m else None))
            elif re.search(r"(?i)<\s*add\b", line_text):
                k_m = re.search(r'(?i)\bkey\s*=\s*"([^"]+)"', line_text)
                v_m = re.search(r'(?i)\bvalue\s*=\s*"([^"]+)"', line_text)
                if k_m and v_m and ("connectionstring" in k_m.group(1).lower() or looks_like_connection_string(v_m.group(1))):
                    hits.append(ConnectionStringHit(rel, lineno, "XML-Konfiguration", k_m.group(1)))
            if re.search(r"(?i)</\s*connectionStrings\s*>", line_text):
                in_conn_section = False
        return hits

    if name_low == ".env" or name_low.startswith(".env."):
        for lineno, line_text in enumerate(text.splitlines(), start=1):
            stripped = line_text.strip()
            if not stripped or stripped.startswith("#") or "=" not in stripped:
                continue
            key, val = stripped.split("=", 1)
            key = key.strip()
            val = val.strip().strip('"').strip("'")
            if not val:
                continue
            if ENV_CONN_KEY_RE.search(key) or looks_like_connection_string(val):
                hits.append(ConnectionStringHit(rel, lineno, "Env-Datei", key))
        return hits

    return hits


# --- Token-Stream Analysis (SQL, Smells, Branches, Tests) -------------------------


def _skip_balanced(tokens: list[Token], idx: int, open_ch: str, close_ch: str) -> int:
    """Given tokens[idx] == open_ch, return index right after matching close_ch."""
    depth = 0
    n = len(tokens)
    while idx < n:
        t = tokens[idx].text
        if t == open_ch:
            depth += 1
        elif t == close_ch:
            depth -= 1
            if depth == 0:
                return idx + 1
        idx += 1
    return n


def _is_ternary_question(tokens: list[Token], q_idx: int) -> bool:
    """Distinguish ternary `?` from nullable type annotation `T?`."""
    n = len(tokens)
    if q_idx + 1 >= n:
        return False
    nxt = tokens[q_idx + 1]
    if nxt.text in (",", ")", "]", ">", ";", "=", "{", "}"):
        return False
    if nxt.kind in ("IDENT", "VERBATIM_IDENT") and q_idx + 2 < n:
        after_nxt = tokens[q_idx + 2].text
        if after_nxt in (",", ")", "]", "=", ";", "{", "=>"):
            return False

    depth = 0
    for j in range(q_idx + 1, min(n, q_idx + 120)):
        t = tokens[j].text
        if t in ("(", "[", "{"):
            depth += 1
        elif t in (")", "]", "}"):
            if depth == 0:
                return False
            depth -= 1
        elif depth == 0:
            if t == ":":
                return True
            if t in (";", ",", "=", "=>"):
                return False
    return False


def analyze_tokens(
    tokens: list[Token],
    rel: str,
    *,
    lang: str,
    project_test_fws: list[str],
    sql_hits: list[SqlHit],
    conn_hits: list[ConnectionStringHit],
    smells: dict[str, list[SmellHit]],
) -> tuple[int, dict[str, int]]:
    """Analyze a single file's token stream. Returns (branch_count, framework -> test_method_count)."""
    n = len(tokens)
    branches = 0
    test_counts: dict[str, int] = defaultdict(int)

    # 1. SQL & connection-string literals (grouping `+` concatenation chains and `+=` updates)
    sql_var_index: dict[str, int] = {}
    i = 0
    while i < n:
        tok = tokens[i]
        # Track `sqlVar += ...` appending dynamic pieces to a known SQL variable
        if (
            tok.kind == "IDENT"
            and tok.text in sql_var_index
            and i + 1 < n
            and tokens[i + 1].text == "+="
        ):
            hit = sql_hits[sql_var_index[tok.text]]
            j = i + 2
            rhs_has_interp = False
            rhs_has_concat = False
            while j < n and tokens[j].text != ";":
                if tokens[j].kind == "STRING":
                    rhs_has_interp = rhs_has_interp or tokens[j].has_interpolation_hole
                elif tokens[j].kind in ("IDENT", "VERBATIM_IDENT"):
                    rhs_has_concat = True
                j += 1
            if rhs_has_concat or rhs_has_interp:
                flags_set: list[str] = []
                if "+" in hit.composition or rhs_has_concat:
                    flags_set.append("+")
                if '$""' in hit.composition or rhs_has_interp:
                    flags_set.append('$""')
                if "string.Format" in hit.composition:
                    flags_set.append("string.Format")
                hit.composition = f"Gefahr ({', '.join(flags_set)})"
                hit.is_dangerous = True
            i = j + 1
            continue

        if tok.kind == "STRING":
            chain_line = tok.line
            assigned_var: str | None = None
            if i >= 2 and tokens[i - 1].text == "=" and tokens[i - 2].kind == "IDENT":
                assigned_var = tokens[i - 2].text
            parts = [tok.text]
            has_interp = tok.has_interpolation_hole
            has_concat = False
            has_format = False

            # Check string.Format("SELECT ... {0}", ...)
            if i >= 2 and tokens[i - 1].text == "(" and tokens[i - 2].text == "Format" and re.search(r"\{\d+\}", tok.text):
                has_format = True

            # Check preceding `+` with non-literal operand (e.g. prefix + " WHERE ...")
            if i >= 2 and tokens[i - 1].text == "+" and tokens[i - 2].kind != "STRING":
                has_concat = True

            # Consume forward `+` chain
            j = i + 1
            while j < n and tokens[j].text == "+":
                j += 1
                if j >= n:
                    break
                if tokens[j].kind == "STRING":
                    parts.append(tokens[j].text)
                    has_interp = has_interp or tokens[j].has_interpolation_hole
                    j += 1
                else:
                    has_concat = True
                    parts.append(" {expr} ")
                    # Advance past non-literal operand until next `+` or delimiter at depth 0
                    depth = 0
                    while j < n:
                        t_text = tokens[j].text
                        if t_text in ("(", "[", "{"):
                            depth += 1
                        elif t_text in (")", "]", "}"):
                            if depth == 0:
                                break
                            depth -= 1
                        elif depth == 0 and t_text in ("+", ";", ",", "=>"):
                            break
                        j += 1

            combined = "".join(parts)
            if looks_like_connection_string(combined):
                conn_hits.append(ConnectionStringHit(rel, chain_line, "Code-Literal"))
            else:
                sql_res = classify_sql_text(combined)
                if sql_res is not None:
                    sql_kind, tables = sql_res
                    flags: list[str] = []
                    if has_concat:
                        flags.append("+")
                    if has_interp:
                        flags.append('$""')
                    if has_format:
                        flags.append("string.Format")
                    if flags:
                        comp = f"Gefahr ({', '.join(flags)})"
                        dangerous = True
                    else:
                        comp = "statisch"
                        dangerous = False
                    sql_hits.append(SqlHit(rel, chain_line, sql_kind, tables, comp, dangerous))
                    if assigned_var:
                        sql_var_index[assigned_var] = len(sql_hits) - 1

            i = j
            continue
        i += 1

    # Analyze code inside interpolated string `{...}` holes recursively
    for tok in tokens:
        if tok.inner_tokens:
            inner_b, inner_t = analyze_tokens(
                list(tok.inner_tokens),
                rel,
                lang=lang,
                project_test_fws=project_test_fws,
                sql_hits=sql_hits,
                conn_hits=conn_hits,
                smells=smells,
            )
            branches += inner_b
            for fw, cnt in inner_t.items():
                test_counts[fw] += cnt

    # 2. Branch counting, code smells, and test attribute counting
    if lang == "kt":
        for idx, tok in enumerate(tokens):
            if tok.kind == "IDENT" and tok.text in KT_BRANCH_KEYWORDS:
                branches += 1
            elif tok.kind == "OP" and tok.text in KT_BRANCH_OPS:
                branches += 1
            elif tok.text == "@" and idx + 1 < n and tokens[idx + 1].kind == "IDENT":
                ann = tokens[idx + 1].text
                if ann in ("Test", "ParameterizedTest", "RepeatedTest"):
                    fw = project_test_fws[0] if project_test_fws else "JUnit/Kotlin"
                    test_counts[fw] += 1
        return branches, dict(test_counts)

    # C# token pass
    in_header_stmt = False  # inside `using ...;` or `namespace ...;`
    idx = 0
    while idx < n:
        tok = tokens[idx]

        # Track using / namespace directives so `using Foo.Result;` never triggers `.Result`
        if tok.kind == "IDENT" and tok.text in ("using", "namespace"):
            if idx + 1 < n and tokens[idx + 1].text != "(" and tokens[idx + 1].text != "var":
                in_header_stmt = True
        elif in_header_stmt and tok.text in (";", "{"):
            in_header_stmt = False

        # Branch count
        if tok.kind == "IDENT" and tok.text in CS_BRANCH_KEYWORDS:
            branches += 1
        elif tok.kind == "OP" and tok.text in CS_BRANCH_OPS:
            branches += 1
        elif tok.kind == "PUNCT" and tok.text == "?" and _is_ternary_question(tokens, idx):
            branches += 1

        # async void
        if tok.kind == "IDENT" and tok.text == "async":
            j = idx + 1
            while j < n and tokens[j].kind == "IDENT" and tokens[j].text in CS_MODIFIERS:
                j += 1
            if j < n and tokens[j].kind == "IDENT" and tokens[j].text == "void":
                method_name = tokens[j + 1].text if j + 1 < n and tokens[j + 1].kind == "IDENT" else ""
                smells["async_void"].append(SmellHit(rel, tok.line, "async void", method_name))

        # Empty catch block (comments were already stripped by lexer)
        if tok.kind == "IDENT" and tok.text == "catch":
            j = idx + 1
            if j < n and tokens[j].text == "(":
                j = _skip_balanced(tokens, j, "(", ")")
            if j < n and tokens[j].kind == "IDENT" and tokens[j].text == "when":
                j += 1
                if j < n and tokens[j].text == "(":
                    j = _skip_balanced(tokens, j, "(", ")")
            if j < n and tokens[j].text == "{":
                k = j + 1
                while k < n and tokens[k].text == ";":
                    k += 1
                if k < n and tokens[k].text == "}":
                    smells["empty_catch"].append(SmellHit(rel, tok.line, "leerer catch"))

        # DateTime.Now
        if (
            tok.kind == "IDENT"
            and tok.text == "DateTime"
            and idx + 2 < n
            and tokens[idx + 1].text == "."
            and tokens[idx + 2].kind == "IDENT"
            and tokens[idx + 2].text == "Now"
        ):
            prev_is_other_type = (
                idx >= 2
                and tokens[idx - 1].text == "."
                and not (tokens[idx - 2].kind == "IDENT" and tokens[idx - 2].text == "System")
            )
            if not prev_is_other_type:
                smells["datetime_now"].append(SmellHit(rel, tok.line, "DateTime.Now"))

        # Thread.Sleep(...)
        if (
            tok.kind == "IDENT"
            and tok.text == "Thread"
            and idx + 3 < n
            and tokens[idx + 1].text == "."
            and tokens[idx + 2].kind == "IDENT"
            and tokens[idx + 2].text == "Sleep"
            and tokens[idx + 3].text == "("
        ):
            smells["thread_sleep"].append(SmellHit(rel, tok.line, "Thread.Sleep"))

        # .Result / .Wait()
        if not in_header_stmt and tok.text == "." and idx + 1 < n and tokens[idx + 1].kind == "IDENT":
            member = tokens[idx + 1].text
            if member == "Result":
                nxt_text = tokens[idx + 2].text if idx + 2 < n else ""
                if nxt_text not in ("(", "<"):
                    smells["blocking_task"].append(SmellHit(rel, tokens[idx + 1].line, ".Result/.Wait()", ".Result"))
            elif member == "Wait" and idx + 2 < n and tokens[idx + 2].text == "(":
                smells["blocking_task"].append(SmellHit(rel, tokens[idx + 1].line, ".Result/.Wait()", ".Wait()"))

        # Test attributes: group consecutive [...] blocks attached to one member
        if tok.text == "[":
            prev_text = tokens[idx - 1].text if idx > 0 else ""
            # Only start an attribute group at a declaration boundary (start of file, after ; { } ] ) or modifier)
            if idx == 0 or prev_text in ("{", "}", ";"):
                group_attrs: set[str] = set()
                is_assembly_attr = False
                g = idx
                while g < n and tokens[g].text == "[":
                    end_g = _skip_balanced(tokens, g, "[", "]")
                    inner = tokens[g + 1 : end_g - 1]
                    if len(inner) >= 2 and inner[0].text in ("assembly", "module") and inner[1].text == ":":
                        is_assembly_attr = True
                    else:
                        # Extract top-level attribute names (comma-separated, outside parens)
                        p_depth = 0
                        cur_name_parts: list[str] = []
                        for t_in in inner:
                            if t_in.text == "(":
                                p_depth += 1
                            elif t_in.text == ")":
                                p_depth = max(0, p_depth - 1)
                            elif p_depth == 0:
                                if t_in.text == ",":
                                    if cur_name_parts:
                                        group_attrs.add(cur_name_parts[-1].removesuffix("Attribute"))
                                        cur_name_parts = []
                                elif t_in.kind == "IDENT":
                                    cur_name_parts.append(t_in.text)
                        if cur_name_parts:
                            group_attrs.add(cur_name_parts[-1].removesuffix("Attribute"))
                    g = end_g

                if not is_assembly_attr and group_attrs:
                    if "TestMethod" in group_attrs or "DataTestMethod" in group_attrs:
                        test_counts["MSTest"] += 1
                    elif "Fact" in group_attrs:
                        test_counts["xUnit"] += 1
                    elif "Theory" in group_attrs:
                        fw = "NUnit" if ("NUnit" in project_test_fws and "xUnit" not in project_test_fws) else "xUnit"
                        test_counts[fw] += 1
                    elif "Test" in group_attrs:
                        fw = "TUnit" if ("TUnit" in project_test_fws and "NUnit" not in project_test_fws) else "NUnit"
                        test_counts[fw] += 1
                    elif "TestCase" in group_attrs or "TestCaseSource" in group_attrs:
                        test_counts["NUnit"] += 1

        idx += 1

    return branches, dict(test_counts)


# --- Orchestration ----------------------------------------------------------------


def _owner_project_for_file(file_path: Path, project_dirs: list[tuple[Path, ProjectInfo]]) -> ProjectInfo | None:
    """Return the deepest owning project directory for file_path, or None."""
    for pdir, proj in project_dirs:
        try:
            file_path.relative_to(pdir)
            return proj
        except ValueError:
            continue
    return None


def _is_paid_package_covered(
    pkg_name: str,
    vendor: str,
    sources: list[NugetSource],
    mappings: dict[str, list[str]],
) -> bool:
    """Return True if an active reachable non-nuget.org source in nuget.config likely serves this paid package."""
    pkg_low = pkg_name.lower()
    active_private = [s for s in sources if not s.is_nuget_org and (not s.is_local or s.local_exists)]
    if not active_private:
        return False

    # If packageSourceMapping exists, require a matching private source pattern
    if mappings:
        for src in active_private:
            patterns = mappings.get(src.key.lower(), [])
            if any(fnmatch.fnmatch(pkg_low, pat) for pat in patterns):
                return True
        return False

    # Otherwise: covered if any private source matches this vendor OR is a generic private feed (no other vendor)
    for src in active_private:
        if src.vendor_match == vendor:
            return True
        if src.vendor_match is None:
            return True
    return False


def scan_inventory(root: Path, target_display: str | None = None) -> InventoryReport:
    root_abs = root.resolve()
    display = target_display if target_display is not None else root.as_posix()
    all_files = walk_repo_files(root_abs)

    # Index Directory.Build.props and Directory.Packages.props
    build_props_by_dir: dict[Path, tuple[ET.Element, Path]] = {}
    pkg_props_by_dir: dict[Path, tuple[ET.Element, Path]] = {}
    csproj_paths: list[Path] = []
    gradle_paths: list[Path] = []

    for f in all_files:
        low = f.name.lower()
        if low == "directory.build.props":
            txt = read_text_auto(f)
            elem = _parse_xml_text(txt) if txt else None
            if elem is not None:
                build_props_by_dir[f.parent] = (elem, f)
        elif low == "directory.packages.props":
            txt = read_text_auto(f)
            elem = _parse_xml_text(txt) if txt else None
            if elem is not None:
                pkg_props_by_dir[f.parent] = (elem, f)
        elif f.suffix.lower() == ".csproj":
            csproj_paths.append(f)
        elif low in ("build.gradle", "build.gradle.kts"):
            gradle_paths.append(f)

    # Map project directories (deepest first) so files belong to their nearest enclosing project
    candidate_dirs = sorted(
        {p.parent for p in csproj_paths} | {p.parent for p in gradle_paths},
        key=lambda d: len(d.parts),
        reverse=True,
    )
    files_by_proj_dir: dict[Path, list[Path]] = defaultdict(list)
    for f in all_files:
        for pdir in candidate_dirs:
            try:
                f.relative_to(pdir)
                files_by_proj_dir[pdir].append(f)
                break
            except ValueError:
                continue

    # Parse projects
    projects: list[ProjectInfo] = []
    for p in sorted(csproj_paths, key=lambda x: rel_posix(x, root_abs).lower()):
        projects.append(
            _parse_csproj(p, root_abs, build_props_by_dir, pkg_props_by_dir, files_by_proj_dir[p.parent])
        )

    gradle_dir_lookup: dict[str, Path] = {}
    for g in gradle_paths:
        rel_dir = rel_posix(g.parent, root_abs).lower()
        gradle_dir_lookup[rel_dir] = g
        gradle_dir_lookup[g.parent.name.lower()] = g
    for g in sorted(gradle_paths, key=lambda x: rel_posix(x, root_abs).lower()):
        proj = _parse_gradle_kotlin_project(g, root_abs, files_by_proj_dir[g.parent], gradle_dir_lookup)
        if proj is not None:
            projects.append(proj)

    projects.sort(key=lambda p: p.path.lower())

    # Project graph & cycles
    known_proj_paths = {p.path for p in projects}
    edges: dict[str, list[str]] = {
        p.path: [r for r in p.project_references if r in known_proj_paths] for p in projects
    }
    cycles = find_cycles(edges)

    # Packages, version conflicts, DLLs, paid vendors
    all_packages: list[PackageUsage] = []
    all_dlls: list[DllReference] = []
    missing_proj_refs: list[MissingProjectRef] = []
    for p in projects:
        all_packages.extend(p.packages)
        all_dlls.extend(p.dll_references)
        missing_proj_refs.extend(p.missing_project_references)

    pkg_versions_map: dict[str, dict[str, list[str]]] = defaultdict(lambda: defaultdict(list))
    canonical_pkg_name: dict[str, str] = {}
    for pkg in all_packages:
        low = pkg.name.lower()
        canonical_pkg_name.setdefault(low, pkg.name)
        if pkg.version != "(unbekannt)" and pkg.project not in pkg_versions_map[low][pkg.version]:
            pkg_versions_map[low][pkg.version].append(pkg.project)

    version_conflicts: dict[str, dict[str, list[str]]] = {}
    for low, ver_map in sorted(pkg_versions_map.items()):
        if len(ver_map) > 1:
            version_conflicts[canonical_pkg_name[low]] = {v: sorted(ps) for v, ps in sorted(ver_map.items())}

    missing_dlls = [d for d in all_dlls if not d.exists]
    paid_packages = [p for p in all_packages if p.paid_vendor is not None]
    paid_dlls = [d for d in all_dlls if d.paid_vendor is not None]

    # NuGet config analysis
    nuget_sources, nuget_mappings = parse_nuget_configs(all_files, root_abs)
    paid_by_id: dict[str, tuple[str, str, set[str]]] = {}
    for pkg in paid_packages:
        assert pkg.paid_vendor is not None
        low = pkg.name.lower()
        if low not in paid_by_id:
            paid_by_id[low] = (pkg.name, pkg.paid_vendor, {pkg.project})
        else:
            paid_by_id[low][2].add(pkg.project)

    paid_without_source: list[tuple[str, str, list[str]]] = []
    for _, (pkg_name, vendor, projs) in sorted(paid_by_id.items()):
        if not _is_paid_package_covered(pkg_name, vendor, nuget_sources, nuget_mappings):
            paid_without_source.append((pkg_name, vendor, sorted(projs)))

    # Code, SQL, connection strings, smells, and tests
    proj_dir_index = sorted(
        [(root_abs / Path(p.path).parent, p) for p in projects],
        key=lambda item: len(item[0].parts),
        reverse=True,
    )

    sql_hits: list[SqlHit] = []
    conn_hits: list[ConnectionStringHit] = []
    smells: dict[str, list[SmellHit]] = {
        "async_void": [],
        "empty_catch": [],
        "datetime_now": [],
        "thread_sleep": [],
        "blocking_task": [],
    }
    file_metrics: list[FileMetric] = []
    test_files_by_proj: dict[str, set[str]] = defaultdict(set)
    test_count_by_proj: dict[str, int] = defaultdict(int)
    test_fws_by_proj: dict[str, set[str]] = defaultdict(set)
    scanned_code_files = 0
    skipped_generated_files = 0

    for f in all_files:
        rel = rel_posix(f, root_abs)
        suffix = f.suffix.lower()

        # Config files -> connection strings only
        if suffix in (".json", ".config") or f.name.lower() == ".env" or f.name.lower().startswith(".env."):
            conn_hits.extend(scan_config_connection_strings(f, rel))
            continue

        if suffix not in (".cs", ".razor", ".xaml", ".kt"):
            continue

        text = read_text_auto(f)
        if text is None:
            continue

        line_count = len(text.splitlines())
        owner = _owner_project_for_file(f, proj_dir_index)
        owner_key = owner.path if owner else "(ohne Projekt)"
        owner_fws = owner.test_frameworks if owner else []

        if suffix == ".xaml":
            file_metrics.append(FileMetric(rel, line_count, 0))
            scanned_code_files += 1
            continue

        if suffix == ".cs" and is_auto_generated_cs(text):
            skipped_generated_files += 1
            continue

        scanned_code_files += 1
        branches = 0
        f_test_counts: dict[str, int] = defaultdict(int)

        if suffix == ".cs":
            tokens = tokenize_csharp(text, start_line=1)
            branches, counts = analyze_tokens(
                tokens, rel, lang="cs", project_test_fws=owner_fws,
                sql_hits=sql_hits, conn_hits=conn_hits, smells=smells,
            )
            for fw, cnt in counts.items():
                f_test_counts[fw] += cnt
        elif suffix == ".razor":
            for blk_line, blk_src in extract_razor_code_blocks(text):
                tokens = tokenize_csharp(blk_src, start_line=blk_line)
                b_cnt, counts = analyze_tokens(
                    tokens, rel, lang="cs", project_test_fws=owner_fws,
                    sql_hits=sql_hits, conn_hits=conn_hits, smells=smells,
                )
                branches += b_cnt
                for fw, cnt in counts.items():
                    f_test_counts[fw] += cnt
        elif suffix == ".kt":
            tokens = tokenize_kotlin(text, start_line=1)
            branches, counts = analyze_tokens(
                tokens, rel, lang="kt", project_test_fws=owner_fws,
                sql_hits=sql_hits, conn_hits=conn_hits, smells=smells,
            )
            for fw, cnt in counts.items():
                f_test_counts[fw] += cnt

        file_metrics.append(FileMetric(rel, line_count, branches))

        if f_test_counts:
            test_files_by_proj[owner_key].add(rel)
            for fw, cnt in f_test_counts.items():
                test_count_by_proj[owner_key] += cnt
                test_fws_by_proj[owner_key].add(fw)

    # Assemble test project summaries
    test_proj_keys = sorted(
        {p.path for p in projects if p.kind == "Test"} | set(test_count_by_proj.keys())
    )
    proj_by_path = {p.path: p for p in projects}
    test_summaries: list[TestProjectSummary] = []
    for key in test_proj_keys:
        fws = set(test_fws_by_proj.get(key, set()))
        if key in proj_by_path:
            fws.update(proj_by_path[key].test_frameworks)
        concrete_fws = {fw for fw in fws if fw not in TEST_PLUMBING_MARKERS}
        if concrete_fws:
            fws = concrete_fws
        test_summaries.append(
            TestProjectSummary(
                project=key,
                frameworks=sorted(fws) or ["unbekannt"],
                test_files=len(test_files_by_proj.get(key, set())),
                test_count=test_count_by_proj.get(key, 0),
            )
        )

    largest_files = sorted(file_metrics, key=lambda m: (-m.lines, m.file))[:10]
    most_branching = [m for m in sorted(file_metrics, key=lambda m: (-m.branches, -m.lines, m.file)) if m.branches > 0][:10]

    return InventoryReport(
        target_display=display,
        support_source=SUPPORT_SOURCE,
        support_date=SUPPORT_DATE,
        projects=projects,
        cycles=cycles,
        packages=all_packages,
        version_conflicts=version_conflicts,
        dll_references=all_dlls,
        missing_dlls=missing_dlls,
        paid_packages=paid_packages,
        paid_dlls=paid_dlls,
        nuget_sources=nuget_sources,
        missing_project_refs=missing_proj_refs,
        paid_without_nuget_source=paid_without_source,
        sql_hits=sql_hits,
        connection_strings=conn_hits,
        largest_files=largest_files,
        most_branching_files=most_branching,
        smells=smells,
        test_projects=test_summaries,
        total_tests=sum(t.test_count for t in test_summaries),
        scanned_code_files=scanned_code_files,
        skipped_generated_files=skipped_generated_files,
    )


# --- Renderers (Markdown & JSON) --------------------------------------------------


def render_markdown(report: InventoryReport) -> str:
    lines: list[str] = [
        f"# 00 — Technisches Ist-Inventar (`{report.target_display}`)",
        "",
        "Rein lesender Befund ohne Build, ohne Restore und ohne Netzwerkzugriff.",
        f"Support-Ende laut `{report.support_source}` (gelesen am {report.support_date}).",
        "",
        f"- **Projekte:** {len(report.projects)} · **Geprüfte Code-Dateien:** {report.scanned_code_files}"
        + (f" ({report.skipped_generated_files} auto-generierte übersprungen)" if report.skipped_generated_files else "")
        + f" · **Tests:** {report.total_tests}",
        "",
    ]

    # 1. Projekte
    lines.extend(["## 1. Projekte", ""])
    if not report.projects:
        lines.append("Keine Projektdateien (`.csproj`, `build.gradle`, `build.gradle.kts`) gefunden.")
    else:
        lines.extend([
            "| Projekt | Art | Zielframework | Ende des Supports | Verweise |",
            "| --- | --- | --- | --- | --- |",
        ])
        for p in report.projects:
            tfms = ", ".join(p.target_frameworks) if p.target_frameworks else "(unbekannt)"
            sup = "; ".join(p.support_notes) if p.support_notes else "unbekannt"
            refs = ", ".join(f"`{r}`" for r in p.project_references) if p.project_references else "—"
            lines.append(f"| `{p.path}` | {p.kind} | `{tfms}` | {sup} | {refs} |")

    lines.append("")
    if report.cycles:
        lines.append("### Verweis-Kreise")
        lines.append("")
        for cyc in report.cycles:
            lines.append("- " + " -> ".join(f"`{n}`" for n in cyc))
    else:
        lines.append("Verweis-Kreise: keine gefunden.")
    lines.append("")

    # 2. Pakete und DLL-Verweise
    lines.extend(["## 2. Pakete und DLL-Verweise", ""])
    if report.packages:
        lines.extend([
            "| Paket | Version | Projekt | Herkunft | Bezahlt |",
            "| --- | --- | --- | --- | --- |",
        ])
        for pkg in sorted(report.packages, key=lambda x: (x.name.lower(), x.project.lower(), x.version)):
            paid = pkg.paid_vendor or "—"
            lines.append(f"| `{pkg.name}` | `{pkg.version}` | `{pkg.project}` | {pkg.source} | {paid} |")
    else:
        lines.append("Keine Paketverweise gefunden.")
    lines.append("")

    lines.extend(["### Verschiedene Versionen desselben Pakets", ""])
    if report.version_conflicts:
        for pkg_name, ver_map in report.version_conflicts.items():
            detail = "; ".join(f"`{ver}` ({', '.join(f'`{p}`' for p in projs)})" for ver, projs in ver_map.items())
            lines.append(f"- `{pkg_name}`: {detail}")
    else:
        lines.append("Keine Versionskonflikte gefunden.")
    lines.append("")

    lines.extend(["### DLL-Verweise mit HintPath", ""])
    if report.dll_references:
        lines.extend([
            "| DLL | Projekt | HintPath | Status | Bezahlt |",
            "| --- | --- | --- | --- | --- |",
        ])
        for d in report.dll_references:
            status = "vorhanden" if d.exists else "**fehlt**"
            paid = d.paid_vendor or "—"
            lines.append(f"| `{d.name}` | `{d.project}` | `{d.hint_path}` | {status} | {paid} |")
    else:
        lines.append("Keine DLL-Verweise mit `HintPath` gefunden.")
    lines.append("")

    lines.extend(["### Pakete & DLLs mit bezahlter Lizenz", ""])
    if report.paid_packages or report.paid_dlls:
        for pkg in sorted(report.paid_packages, key=lambda x: (x.paid_vendor or "", x.name.lower(), x.project.lower())):
            lines.append(f"- **{pkg.paid_vendor}**: `{pkg.name}` `{pkg.version}` in `{pkg.project}` ({pkg.source})")
        for d in report.paid_dlls:
            state = "vorhanden" if d.exists else "fehlt"
            lines.append(f"- **{d.paid_vendor}** (DLL): `{d.name}` in `{d.project}` (`{d.hint_path}`, {state})")
    else:
        lines.append("Keine bekannten kommerziellen Pakete oder DLLs gefunden.")
    lines.append("")

    # 3. Warum es vermutlich nicht kompiliert (geordnet)
    lines.extend([
        "## 3. Warum es vermutlich nicht kompiliert",
        "",
        "Statische Einschätzung ohne Build — jeder Punkt ist ein **vermutlicher** Blocker in Prioritätsreihenfolge:",
        "",
    ])
    blocker_num = 0
    if report.missing_dlls:
        blocker_num += 1
        lines.append(f"{blocker_num}. **Vermutlich fehlende DLLs ({len(report.missing_dlls)}):**")
        for d in report.missing_dlls:
            lines.append(f"   - `{d.project}` -> `{d.name}` (`{d.hint_path}` fehlt)")
    if report.missing_project_refs:
        blocker_num += 1
        lines.append(f"{blocker_num}. **Vermutlich fehlende Projekte ({len(report.missing_project_refs)}):**")
        for m in report.missing_project_refs:
            lines.append(f"   - `{m.project}` -> `{m.include}` (erwartet unter `{m.expected_rel_path}`)")
    if report.paid_without_nuget_source:
        blocker_num += 1
        if report.nuget_sources:
            src_summary = ", ".join(
                f"`{s.key}` (`{s.display_location}`" + (", Ordner fehlt" if s.is_local and not s.local_exists else "") + ")"
                for s in report.nuget_sources
            )
            note = f"Gefundene Quellen in `nuget.config`: {src_summary}."
        else:
            note = "Keine `nuget.config` im Bestand gefunden."
        lines.append(f"{blocker_num}. **Vermutlich fehlende Paketquelle für bezahlte Pakete ({len(report.paid_without_nuget_source)}):** {note}")
        for pkg_name, vendor, projs in report.paid_without_nuget_source:
            plist = ", ".join(f"`{p}`" for p in projs)
            lines.append(f"   - `{pkg_name}` ({vendor}) in {plist}")
    if report.cycles:
        blocker_num += 1
        lines.append(f"{blocker_num}. **Vermutlich zirkuläre Projektverweise ({len(report.cycles)}):**")
        for cyc in report.cycles:
            lines.append("   - " + " -> ".join(f"`{n}`" for n in cyc))
    if blocker_num == 0:
        lines.append("Keine offensichtlichen statischen Compile-Blocker gefunden (vermutlich baubar, sofern SDK und Netz passen).")
    lines.append("")

    # 4. SQL im Code & Verbindungszeichenfolgen
    lines.extend(["## 4. SQL im Code und Verbindungszeichenfolgen", ""])
    if report.sql_hits:
        lines.extend([
            "| Fundstelle | Art | Tabellen | Zusammensetzung |",
            "| --- | --- | --- | --- |",
        ])
        for hit in report.sql_hits:
            tbls = ", ".join(f"`{t}`" for t in hit.tables) if hit.tables else "(unbekannt)"
            comp = f"**{hit.composition}**" if hit.is_dangerous else hit.composition
            lines.append(f"| `{hit.file}:{hit.line}` | {hit.kind} | {tbls} | {comp} |")
    else:
        lines.append("Kein SQL im Code gefunden.")
    lines.append("")

    lines.extend(["### Verbindungszeichenfolgen (nur Ort, kein Inhalt)", ""])
    if report.connection_strings:
        lines.extend([
            "| Ort | Quelle | Schlüssel |",
            "| --- | --- | --- |",
        ])
        for cs in report.connection_strings:
            key = f"`{cs.key_name}`" if cs.key_name else "—"
            lines.append(f"| `{cs.file}:{cs.line}` | {cs.source} | {key} |")
    else:
        lines.append("Keine Verbindungszeichenfolgen gefunden.")
    lines.append("")

    # 5. Code-Kennzahlen und Risiken
    lines.extend(["## 5. Größte Dateien, Verzweigungen und Risiken", ""])
    lines.extend(["### Größte Dateien", ""])
    if report.largest_files:
        lines.extend(["| Datei | Zeilen | Verzweigungen |", "| --- | ---: | ---: |"])
        for fm in report.largest_files:
            lines.append(f"| `{fm.file}` | {fm.lines} | {fm.branches} |")
    else:
        lines.append("Keine Code-Dateien gefunden.")
    lines.append("")

    lines.extend(["### Dateien mit den meisten Verzweigungen", ""])
    if report.most_branching_files:
        lines.extend(["| Datei | Verzweigungen | Zeilen |", "| --- | ---: | ---: |"])
        for fm in report.most_branching_files:
            lines.append(f"| `{fm.file}` | {fm.branches} | {fm.lines} |")
    else:
        lines.append("Keine Verzweigungen gefunden.")
    lines.append("")

    smell_labels = (
        ("async_void", "`async void`"),
        ("empty_catch", "Leere `catch`-Blöcke"),
        ("datetime_now", "`DateTime.Now`"),
        ("thread_sleep", "`Thread.Sleep`"),
        ("blocking_task", "`.Result` / `.Wait()`"),
    )
    lines.extend(["### Auffällige Muster", ""])
    for key, label in smell_labels:
        hits = report.smells.get(key, [])
        lines.append(f"- **{label}** ({len(hits)}):")
        if not hits:
            lines.append("  - keine")
        else:
            shown = hits[:30]
            for h in shown:
                suffix = f" ({h.detail})" if h.detail else ""
                lines.append(f"  - `{h.file}:{h.line}`{suffix}")
            if len(hits) > len(shown):
                lines.append(f"  - … und {len(hits) - len(shown)} weitere")
    lines.append("")

    # 6. Tests
    lines.extend(["## 6. Tests", ""])
    if report.test_projects:
        lines.extend([
            "| Projekt | Framework | Test-Dateien | Tests |",
            "| --- | --- | ---: | ---: |",
        ])
        for tp in report.test_projects:
            fws = ", ".join(tp.frameworks)
            lines.append(f"| `{tp.project}` | {fws} | {tp.test_files} | {tp.test_count} |")
        lines.append("")
        lines.append(f"Gesamt: **{report.total_tests}** Tests in **{len(report.test_projects)}** Test-Projekten/Bereichen.")
    else:
        lines.append("Keine Tests gefunden (0 Tests).")
    lines.append("")

    return "\n".join(lines)


def render_json(report: InventoryReport) -> str:
    payload = asdict(report)
    payload["paid_without_nuget_source"] = [
        {"package": pkg, "vendor": vendor, "projects": projs}
        for pkg, vendor, projs in report.paid_without_nuget_source
    ]
    return json.dumps(payload, indent=2, ensure_ascii=False) + "\n"


# --- CLI --------------------------------------------------------------------------


def _path_is_inside(candidate: Path, parent: Path) -> bool:
    try:
        candidate.resolve().relative_to(parent.resolve())
        return True
    except ValueError:
        return False


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Rein lesendes technisches Inventar eines alten .NET-/C#-/Kotlin-Bestands."
    )
    parser.add_argument("folder", type=Path, help="Zu prüfender Ordner (wird niemals verändert).")
    parser.add_argument("--out", type=Path, default=None, help="Ausgabedatei (darf nicht im geprüften Ordner liegen).")
    parser.add_argument("--json", action="store_true", help="Maschinenlesbares JSON statt Markdown ausgeben.")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    target: Path = args.folder

    if not _is_dir(target):
        print(f"inventar.py: Ordner nicht gefunden: {target}", file=sys.stderr)
        return 2

    if args.out is not None and _path_is_inside(args.out, target):
        print(
            "inventar.py: --out darf nicht innerhalb des zu prüfenden Ordners liegen (strict read-only).",
            file=sys.stderr,
        )
        return 2

    display = target.as_posix() if not target.is_absolute() else target.name
    report = scan_inventory(target, target_display=display)
    output = render_json(report) if args.json else render_markdown(report)

    if args.out is not None:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with open(_fs_path(args.out), "w", encoding="utf-8", newline="\n") as handle:
            handle.write(output)
    else:
        if hasattr(sys.stdout, "reconfigure"):
            sys.stdout.reconfigure(encoding="utf-8")
        sys.stdout.write(output)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
