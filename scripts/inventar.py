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
from collections import defaultdict, deque
from dataclasses import asdict, dataclass, field
import fnmatch
import ipaddress
import json
import os
from pathlib import Path
import posixpath
import re
import sys
import urllib.parse
import xml.etree.ElementTree as ET

SUPPORT_SOURCE = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json"
SUPPORT_DATE = "2026-12-30"
MAX_FILE_BYTES = 32 * 1024 * 1024

DOTNET_SUPPORT_END: dict[str, tuple[str, str]] = {
    "net8.0": ("2026-11-10", "beendet (LTS)"),
    "net9.0": ("2026-11-10", "beendet (STS)"),
    "net10.0": ("2028-11-14", "aktiv (LTS)"),
    "net11.0": ("2028-11-14", "aktiv (STS)"),
}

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
    ".git", ".hg", ".svn", ".vs", ".idea", "bin", "obj", "node_modules",
    ".gradle", "packages", "TestResults", ".nuget", "__pycache__",
    ".venv", ".mypy_cache", ".pytest_cache",
})

TEST_PACKAGE_MARKERS: dict[str, str] = {
    "mstest": "MSTest", "mstest.sdk": "MSTest", "mstest.testframework": "MSTest", "mstest.testadapter": "MSTest",
    "xunit": "xUnit", "xunit.v3": "xUnit", "xunit.core": "xUnit", "xunit.extensibility.core": "xUnit",
    "nunit": "NUnit", "tunit": "TUnit", "tunit.core": "TUnit", "tunit.engine": "TUnit",
    "microsoft.net.test.sdk": "Test-SDK", "microsoft.testing.platform": "MTP",
}
TEST_PACKAGE_PREFIXES: tuple[tuple[str, str], ...] = (
    ("xunit.v3.", "xUnit"), ("mstest.", "MSTest"), ("tunit.", "TUnit"), ("nunit.", "NUnit"),
)
TEST_PLUMBING_MARKERS: frozenset[str] = frozenset({"Test-SDK", "MTP"})

BLAZOR_PACKAGE_PREFIXES: tuple[str, ...] = (
    "microsoft.aspnetcore.components.webassembly", "microsoft.aspnetcore.components.web",
    "mudblazor", "radzen.blazor", "devexpress.blazor", "telerik.ui.for.blazor",
    "syncfusion.blazor", "blazorise", "blazored.",
)

CS_MODIFIERS = frozenset({"public", "private", "protected", "internal", "static", "unsafe", "extern", "partial", "virtual", "override", "new", "sealed", "abstract"})
CS_BRANCH_KEYWORDS = frozenset({"if", "for", "foreach", "while", "case", "catch", "when"})
CS_BRANCH_OPS = frozenset({"&&", "||", "??", "??="})
KT_BRANCH_KEYWORDS = frozenset({"if", "for", "while", "when", "catch"})
KT_BRANCH_OPS = frozenset({"&&", "||", "?:"})
_NON_NULLABLE_EXPR_KW = frozenset({"new", "default", "typeof", "nameof", "sizeof", "stackalloc", "await", "throw", "switch"})

MSBUILD_PROP_RE = re.compile(r"\$\(([A-Za-z_][A-Za-z0-9_]*)\)")
HOST_RE = re.compile(r"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*\.?$")
SCHEME_RE = re.compile(r"^[A-Za-z][A-Za-z0-9+.-]+:")
WIN_DRIVE_RE = re.compile(r"^[A-Za-z]:[\\/]")

CONN_KV_RE = re.compile(
    r"(?i)(?:^|[;\s])("
    r"server|data\s+source|initial\s+catalog|database|user\s+id|uid|password|pwd|"
    r"integrated\s+security|trusted_connection|host|port|username|"
    r"trustservercertificate|multipleactiveresultsets|persist\s+security\s+info|"
    r"attachdbfilename|pooling|provider|"
    r"defaultendpointsprotocol|accountname|accountkey|endpoint|sharedaccesskeyname|"
    r"sharedaccesskey|sharedaccesssignature|blobendpoint|queueendpoint|tableendpoint|endpointsuffix"
    r")\s*="
)
CONN_URI_RE = re.compile(r"(?i)\b(?:jdbc:[a-z0-9]+:|postgresql://|postgres://|mssql://|sqlserver://|mongodb(?:\+srv)?://|amqps?://|rediss?://)")
ENV_CONN_KEY_RE = re.compile(r"(?i)(?:connection_?string|database_?url|db_?conn|sql_?conn)")
JSON_CONFIG_NAME_MARKERS: tuple[str, ...] = ("appsettings", "launchsettings", "settings", "config", "secrets")

SQL_KEYWORDS_NOT_TABLES = frozenset({
    "select", "from", "where", "join", "inner", "left", "right", "full", "outer", "cross", "on", "and", "or",
    "not", "in", "is", "null", "as", "set", "values", "into", "order", "group", "by", "having", "limit", "offset",
    "fetch", "top", "distinct", "all", "union", "except", "intersect", "case", "when", "then", "else", "end",
    "exists", "if", "begin", "commit", "rollback", "declare", "return", "returning", "output", "using", "option",
    "with", "nolock", "the", "a", "an", "this", "that", "your", "our", "my", "any", "each", "some",
})
SQL_AFTER_TABLE_OK = frozenset({
    "where", "inner", "left", "right", "full", "outer", "cross", "join", "order", "group", "having", "limit",
    "offset", "fetch", "union", "except", "intersect", "set", "values", "output", "returning", "using", "option",
    "on", "with", "as", "for", "go", "and", "or",
})
ENGLISH_REJECT_SELECT_RE = re.compile(r"(?i)^select\s+(?:a|an|the|this|that|your|our|my|one|any|some|multiple|new)\s+[a-z]+\s+from\b")

_WS_RE = re.compile(r"[ \t\f\v]+")
_IDENT_RE = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
_NUM_RE = re.compile(r"[0-9][A-Za-z0-9_.]*")
_REG_STR_RE = re.compile(r'[^"\\\n]+')
_REG_ISTR_RE = re.compile(r'[^"\\{}\n]+')
_VERB_STR_RE = re.compile(r'[^"]+')
_VERB_ISTR_RE = re.compile(r'[^"{}]+')
_RAW_ISTR_RE = re.compile(r'[^"{]+')
_FMT_CHUNK_RE = re.compile(r'[^}"\n]+')
_KT_STR_RE = re.compile(r'[^"\\$\n]+')
_KT_RAW_RE = re.compile(r'[^"$]+')
_JSON_STR_CHUNK_RE = re.compile(r'[^"\\\n]+')


# --- Data models ------------------------------------------------------------------


@dataclass(frozen=True, slots=True)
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
    source: str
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
    composition: str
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
class FileIssue:
    file: str
    reason: str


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
    paid_without_nuget_source: list[tuple[str, str, list[str]]]
    sql_hits: list[SqlHit]
    connection_strings: list[ConnectionStringHit]
    largest_files: list[FileMetric]
    most_branching_files: list[FileMetric]
    smells: dict[str, list[SmellHit]]
    test_projects: list[TestProjectSummary]
    total_tests: int
    scanned_code_files: int
    skipped_generated_files: int
    file_issues: list[FileIssue] = field(default_factory=list)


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
    return to_windows_long_path(resolved) if os.name == "nt" else resolved


def _is_file(path: Path) -> bool:
    try:
        return os.path.isfile(_fs_path(path))
    except (OSError, ValueError):
        return False


def _is_dir(path: Path) -> bool:
    try:
        return os.path.isdir(_fs_path(path))
    except (OSError, ValueError):
        return False


def decode_bytes_auto(raw: bytes) -> str | None:
    """Decode UTF-8 (with/without BOM), UTF-16 LE/BE, UTF-32, or cp1252. Returns None for binary."""
    if raw.startswith((b"\xff\xfe\x00\x00", b"\x00\x00\xfe\xff")):
        text = raw.decode("utf-32", errors="replace")
    elif raw.startswith((b"\xff\xfe", b"\xfe\xff")):
        text = raw.decode("utf-16", errors="replace")
    elif raw.startswith(b"\xef\xbb\xbf"):
        text = raw.decode("utf-8-sig", errors="replace")
    elif b"\x00" in raw:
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
    return None if "\x00" in text else text.lstrip("\ufeff").replace("\r\n", "\n").replace("\r", "\n")


def _read_text_with_reason(path: Path) -> tuple[str | None, str | None]:
    """Read file strictly read-only, returning (text, None) or (None, reason)."""
    try:
        fs = _fs_path(path)
        if os.path.getsize(fs) > MAX_FILE_BYTES:
            return None, f"Datei zu groß (> {MAX_FILE_BYTES // (1024 * 1024)} MB)"
        with open(fs, "rb") as handle:
            raw = handle.read()
    except (OSError, ValueError):
        return None, "Datei nicht lesbar"
    text = decode_bytes_auto(raw)
    return (text, None) if text is not None else (None, "Binärdatei oder Null-Bytes")


def read_text_auto(path: Path) -> str | None:
    """Strictly read-only file read supporting BOM, UTF-16, cp1252, CRLF, and Windows long paths."""
    return _read_text_with_reason(path)[0]


def rel_posix(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return path.as_posix()


def walk_repo_files(root: Path, issues: list[FileIssue] | None = None) -> list[Path]:
    """Deterministically collect all regular files under root without following symlinks."""
    collected: list[Path] = []
    stack: list[Path] = [root]
    while stack:
        current = stack.pop()
        try:
            with os.scandir(_fs_path(current)) as it:
                entries = list(it)
        except (OSError, ValueError):
            if issues is not None:
                issues.append(FileIssue(rel_posix(current, root), "Ordner nicht lesbar"))
            continue

        has_gradle = any(e.name.lower() in ("build.gradle", "build.gradle.kts") for e in entries)
        dirs: list[Path] = []
        files: list[Path] = []
        for entry in entries:
            try:
                if entry.is_symlink():
                    if issues is not None:
                        issues.append(FileIssue(rel_posix(current / entry.name, root), "Symbolischer Link übersprungen"))
                    continue
                if entry.is_dir(follow_symlinks=False):
                    if entry.name not in SKIP_DIRS and not (has_gradle and entry.name == "build"):
                        dirs.append(current / entry.name)
                elif entry.is_file(follow_symlinks=False):
                    files.append(current / entry.name)
            except (OSError, ValueError):
                if issues is not None:
                    issues.append(FileIssue(rel_posix(current / entry.name, root), "Datei nicht lesbar"))

        collected.extend(sorted(files, key=lambda p: (p.name.lower(), p.name)))
        stack.extend(sorted(dirs, key=lambda p: (p.name.lower(), p.name), reverse=True))
    return collected


def _nearest_in_parents(start_dir: Path, root: Path, mapping: dict[Path, object]) -> object | None:
    """Walk upward from start_dir to root, returning the first matching entry in O(depth)."""
    cur = start_dir
    while True:
        if cur in mapping:
            return mapping[cur]
        if cur == root or cur.parent == cur:
            return None
        cur = cur.parent


def _resolve_repo_path(
    base_dir_rel: str,
    raw_ref: str,
    base_dir_abs: Path,
    root_abs: Path,
    files_by_rel: dict[str, Path],
    files_by_rel_lower: dict[str, tuple[str, Path]],
) -> tuple[str, bool, Path | None]:
    """Resolve an MSBuild path case-insensitively with mixed slashes; return (real_rel, exists, path)."""
    cleaned = raw_ref.replace("\\", "/")
    if WIN_DRIVE_RE.match(cleaned) or cleaned.startswith("/"):
        target = Path(os.path.normpath(cleaned))
        exists = _is_file(target) if (os.name == "nt" or cleaned.startswith("/")) else False
        return rel_posix(target, root_abs), exists, (target if exists else None)

    joined = posixpath.normpath(posixpath.join(base_dir_rel, cleaned)) if base_dir_rel else posixpath.normpath(cleaned)
    if joined in (".", ".."):
        return joined, False, None
    if not joined.startswith("../"):
        if joined in files_by_rel:
            return joined, True, files_by_rel[joined]
        hit = files_by_rel_lower.get(joined.lower())
        return (hit[0], True, hit[1]) if hit is not None else (joined, False, None)

    target = Path(os.path.normpath(str(base_dir_abs / cleaned)))
    exists = _is_file(target)
    return rel_posix(target, root_abs), exists, (target if exists else None)


# --- Target framework support & paid vendor classification ------------------------


def normalize_tfm(raw: str) -> str:
    cleaned = raw.strip()
    return f"net{cleaned[1:].replace('.', '')}" if re.fullmatch(r"v\d+(?:\.\d+)+", cleaned, flags=re.IGNORECASE) else cleaned


def describe_tfm_support(tfm: str) -> str:
    cleaned = normalize_tfm(tfm)
    if not cleaned:
        return "unbekannt"
    if "$(" in cleaned:
        return "unbekannt (MSBuild-Variable)"
    base = cleaned.lower().split("-", 1)[0]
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
        if any(lower == p.rstrip(".") or lower.startswith(p) for p in prefixes):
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
    except (ET.ParseError, ValueError, RecursionError):
        return None


def _iter_xml(elem: ET.Element):
    """Iterative depth-first XML traversal so deeply nested XML never hits RecursionError."""
    stack = [elem]
    while stack:
        node = stack.pop()
        yield node
        children = list(node)
        if children:
            stack.extend(reversed(children))


def _expand_msbuild_props(value: str, props: dict[str, str]) -> str:
    prev = value
    for _ in range(4):
        updated = MSBUILD_PROP_RE.sub(lambda m: props.get(m.group(1), props.get(m.group(1).lower(), m.group(0))), prev)
        if updated == prev or len(updated) > 4096:
            break
        prev = updated
    return prev


def _extract_msbuild_props(
    elem: ET.Element,
    file_path: Path | None = None,
    root_abs: Path | None = None,
    files_by_rel: dict[str, Path] | None = None,
    files_by_rel_lower: dict[str, tuple[str, Path]] | None = None,
    _depth: int = 0,
) -> dict[str, str]:
    props: dict[str, str] = {}
    if file_path is not None and _depth < 3:
        base_rel = "" if root_abs is None else rel_posix(file_path.parent, root_abs)
        if base_rel == ".":
            base_rel = ""
        for node in _iter_xml(elem):
            if _local_tag(node.tag) != "Import":
                continue
            raw_proj = (node.attrib.get("Project") or "").strip()
            if not raw_proj or "getpathoffileabove" in raw_proj.lower():
                continue
            expanded = raw_proj.replace("$(MSBuildThisFileDirectory)", "").replace("\\", "/")
            if "$(" in expanded:
                continue
            imp_path: Path | None = None
            if root_abs is not None and files_by_rel is not None and files_by_rel_lower is not None:
                joined = posixpath.normpath(posixpath.join(base_rel, expanded)) if base_rel else posixpath.normpath(expanded)
                if not joined.startswith("../") and joined not in (".", ".."):
                    imp_path = files_by_rel.get(joined) or (files_by_rel_lower.get(joined.lower()) or (None, None))[1]
            else:
                cand = Path(os.path.normpath(str(file_path.parent / expanded)))
                imp_path = cand if _is_file(cand) else None
            if imp_path is not None and imp_path != file_path:
                imp_text = read_text_auto(imp_path)
                imp_elem = _parse_xml_text(imp_text) if imp_text else None
                if imp_elem is not None:
                    props.update(_extract_msbuild_props(imp_elem, imp_path, root_abs, files_by_rel, files_by_rel_lower, _depth + 1))

    for pg in _iter_xml(elem):
        if _local_tag(pg.tag) == "PropertyGroup":
            for child in pg:
                val = (child.text or "").strip()
                if val:
                    key = _local_tag(child.tag)
                    props[key] = props[key.lower()] = val
    return props


def _imports_parent_file(elem: ET.Element, filename: str) -> bool:
    needle = filename.lower()
    return any(
        _local_tag(n.tag) == "Import"
        and needle in (proj := (n.attrib.get("Project") or "").lower())
        and ("getpathoffileabove" in proj or ".." in proj)
        for n in _iter_xml(elem)
    )


def _collect_props_chain(
    start_dir: Path, root: Path, props_by_dir: dict[Path, tuple[ET.Element, Path]], filename: str
) -> list[tuple[ET.Element, Path]]:
    nearest = _nearest_in_parents(start_dir, root, props_by_dir)
    if nearest is None:
        return []
    chain: list[tuple[ET.Element, Path]] = [nearest]  # type: ignore[list-item]
    seen = {chain[0][1]}
    while _imports_parent_file(chain[-1][0], filename):
        found = _nearest_in_parents(chain[-1][1].parent.parent, root, props_by_dir)
        if found is None or found[1] in seen:  # type: ignore[index]
            break
        seen.add(found[1])  # type: ignore[index]
        chain.append(found)  # type: ignore[arg-type]
    chain.reverse()
    return chain


def _extract_cpm_versions(
    start_dir: Path,
    root: Path,
    pkg_props_by_dir: dict[Path, tuple[ET.Element, Path]],
    inherited_props: dict[str, str],
    files_by_rel: dict[str, Path],
    files_by_rel_lower: dict[str, tuple[str, Path]],
) -> tuple[dict[str, str], list[tuple[str, str]]]:
    props = dict(inherited_props)
    versions: dict[str, str] = {}
    global_refs: list[tuple[str, str]] = []
    for elem, elem_path in _collect_props_chain(start_dir, root, pkg_props_by_dir, "Directory.Packages.props"):
        props.update(_extract_msbuild_props(elem, elem_path, root, files_by_rel, files_by_rel_lower))
        for node in _iter_xml(elem):
            tag = _local_tag(node.tag)
            if tag == "PackageVersion":
                pkg_id = (node.attrib.get("Include") or node.attrib.get("Update") or "").strip()
                ver = (node.attrib.get("Version") or "").strip() or next(
                    (ch.text.strip() for ch in node if _local_tag(ch.tag) == "Version" and ch.text), ""
                )
                if pkg_id and ver:
                    versions[pkg_id.lower()] = _expand_msbuild_props(ver, props)
            elif tag == "GlobalPackageReference":
                pkg_id = (node.attrib.get("Include") or "").strip()
                if pkg_id:
                    global_refs.append((pkg_id, _expand_msbuild_props((node.attrib.get("Version") or "").strip(), props)))
    return versions, global_refs


def _extract_package_refs_from_xml(
    elem: ET.Element, props: dict[str, str], cpm_versions: dict[str, str], project_rel: str, source_label: str
) -> list[PackageUsage]:
    found: list[PackageUsage] = []
    for node in _iter_xml(elem):
        if _local_tag(node.tag) != "PackageReference":
            continue
        pkg_id = (node.attrib.get("Include") or node.attrib.get("Update") or "").strip()
        if not pkg_id:
            continue
        raw_ver = (node.attrib.get("VersionOverride") or node.attrib.get("Version") or "").strip() or next(
            (ch.text.strip() for ch in node if _local_tag(ch.tag) in ("VersionOverride", "Version") and ch.text), ""
        )
        version = _expand_msbuild_props(raw_ver, props) if raw_ver else cpm_versions.get(pkg_id.lower(), "(unbekannt)")
        found.append(PackageUsage(pkg_id, version or "(unbekannt)", project_rel, source_label, match_paid_vendor(pkg_id)))
    return found


def _parse_packages_config(path: Path, project_rel: str, root: Path, issues: list[FileIssue]) -> list[PackageUsage]:
    text, err = _read_text_with_reason(path)
    if text is None:
        issues.append(FileIssue(rel_posix(path, root), err or "Datei nicht lesbar"))
        return []
    elem = _parse_xml_text(text)
    if elem is None:
        issues.append(FileIssue(rel_posix(path, root), "Ungültiges XML"))
        return []
    return [
        PackageUsage(pkg_id, (n.attrib.get("version") or "").strip() or "(unbekannt)", project_rel, "packages.config", match_paid_vendor(pkg_id))
        for n in _iter_xml(elem)
        if _local_tag(n.tag) == "package" and (pkg_id := (n.attrib.get("id") or "").strip())
    ]


def _sanitize_nuget_source(raw_value: str, config_dir: Path, root: Path) -> tuple[str, bool, bool, bool]:
    """Return (safe_display_location, is_nuget_org, is_local, is_reachable). Never leaks secrets or raises."""
    val = raw_value.strip()
    if not val or any(ord(ch) < 32 or ch == "\x7f" for ch in val):
        return "Adresse nicht lesbar", False, False, False

    if val.lower().startswith(("http://", "https://")):
        try:
            parsed = urllib.parse.urlsplit(val)
            _ = parsed.port
        except ValueError:
            return "Adresse nicht lesbar", False, False, False
        if "\\" in parsed.netloc:
            return "Adresse nicht lesbar", False, False, False
        scheme = parsed.scheme.lower()
        host = (parsed.hostname or "").lower()
        if not host or "%" in host:
            return "Adresse nicht lesbar", False, False, False
        if ":" in host:
            try:
                ipaddress.IPv6Address(host)
            except ValueError:
                return "Adresse nicht lesbar", False, False, False
            host_display = f"[{host}]"
        elif HOST_RE.fullmatch(host):
            host_display = host
        else:
            return "Adresse nicht lesbar", False, False, False

        is_nuget_org = host == "nuget.org" or host.endswith(".nuget.org")
        is_exact_official = (
            scheme == "https"
            and parsed.netloc.lower() == "api.nuget.org"
            and parsed.path == "/v3/index.json"
            and "?" not in val
            and "#" not in val
        )
        display = "https://api.nuget.org/v3/index.json" if is_exact_official else f"{scheme}://{host_display}"
        return display, is_nuget_org, False, True

    if val.startswith(("\\\\", "//")):
        return "Netzwerkordner", False, False, True
    if SCHEME_RE.match(val) or (":" in val and not (WIN_DRIVE_RE.match(val) and ":" not in val[2:])):
        return "Adresse nicht lesbar", False, False, False

    try:
        if WIN_DRIVE_RE.match(val):
            exists = _is_dir(Path(val)) if os.name == "nt" else False
        elif val.startswith("/"):
            exists = _is_dir(Path(val))
        else:
            exists = _is_dir(config_dir / val.replace("\\", "/"))
    except (OSError, ValueError):
        exists = False
    return "lokaler Ordner", False, True, exists


def parse_nuget_configs(
    files: list[Path], root: Path, issues: list[FileIssue] | None = None
) -> tuple[list[NugetSource], dict[str, list[str]]]:
    """Parse nuget.config files safely without reading credentials or leaking URL secrets."""
    sources: list[NugetSource] = []
    mappings: dict[str, list[str]] = defaultdict(list)

    for path in files:
        if path.name.lower() != "nuget.config":
            continue
        cfg_rel = rel_posix(path, root)
        text, err = _read_text_with_reason(path)
        if text is None:
            if issues is not None:
                issues.append(FileIssue(cfg_rel, err or "Datei nicht lesbar"))
            continue
        elem = _parse_xml_text(text)
        if elem is None:
            if issues is not None:
                issues.append(FileIssue(cfg_rel, "Ungültiges XML"))
            continue

        disabled: set[str] = set()
        local_sources: dict[str, tuple[str, str]] = {}
        for node in _iter_xml(elem):
            tag = _local_tag(node.tag)
            if tag == "disabledPackageSources":
                for ch in node:
                    if _local_tag(ch.tag) == "add" and (ch.attrib.get("value") or "").strip().lower() == "true":
                        if k := (ch.attrib.get("key") or "").strip().lower():
                            disabled.add(k)
            elif tag == "packageSources":
                for ch in node:
                    ctag = _local_tag(ch.tag)
                    if ctag == "clear":
                        local_sources.clear()
                    elif ctag == "remove":
                        local_sources.pop((ch.attrib.get("key") or "").strip().lower(), None)
                    elif ctag == "add":
                        k, v = (ch.attrib.get("key") or "").strip(), (ch.attrib.get("value") or "").strip()
                        if k and v:
                            local_sources[k.lower()] = (k, v)
            elif tag == "packageSourceMapping":
                for ps in node:
                    if _local_tag(ps.tag) == "packageSource" and (ps_key := (ps.attrib.get("key") or "").strip().lower()):
                        for pkg_node in ps:
                            if _local_tag(pkg_node.tag) == "package" and (pat := (pkg_node.attrib.get("pattern") or "").strip().lower()):
                                mappings[ps_key].append(pat)

        for key_low, (key_orig, raw_val) in local_sources.items():
            if key_low not in disabled:
                display, is_org, is_local, is_reachable = _sanitize_nuget_source(raw_val, path.parent, root)
                sources.append(NugetSource(cfg_rel, key_orig, display, is_org, is_local, is_reachable, match_vendor_in_source(key_orig, display)))

    return sources, dict(mappings)


def _classify_csharp_project(
    sdks: list[str], props: dict[str, str], packages: list[PackageUsage],
    dll_names: list[str], project_files: list[Path], has_xaml_item: bool,
) -> tuple[str, list[str]]:
    sdk_low = [s.lower() for s in sdks]
    pkg_lows = {p.name.lower() for p in packages}
    dll_lows = {d.split(",", 1)[0].strip().lower() for d in dll_names}
    exts = {p.suffix.lower() for p in project_files}

    test_fws: list[str] = []
    for pkg in sorted(pkg_lows):
        fw = TEST_PACKAGE_MARKERS.get(pkg)
        if fw is None and "analyzer" not in pkg:
            fw = next((pfw for pref, pfw in TEST_PACKAGE_PREFIXES if pkg.startswith(pref)), None)
        if fw and fw not in test_fws:
            test_fws.append(fw)
    if any("mstest.sdk" in s for s in sdk_low) and "MSTest" not in test_fws:
        test_fws.append("MSTest")
    if props.get("usemicrosofttestingplatform", "").lower() == "true" and not test_fws:
        test_fws.append("MTP")
    test_fws = [fw for fw in test_fws if fw not in TEST_PLUMBING_MARKERS] or test_fws

    if props.get("istestproject", "").lower() == "true" or test_fws:
        return "Test", test_fws
    guids = props.get("projecttypeguids", "").lower()
    if props.get("usewpf", "").lower() == "true" or "{60dc8134-eba5-43b8-bcc9-bb4bc16c2548}" in guids or "presentationframework" in dll_lows or "presentationcore" in dll_lows or has_xaml_item or ".xaml" in exts:
        return "WPF", []
    if any("blazorwebassembly" in s for s in sdk_low) or ".razor" in exts or any(p.startswith(BLAZOR_PACKAGE_PREFIXES) for p in pkg_lows):
        return "Blazor", []
    if any(s == "microsoft.net.sdk.web" or s.startswith("microsoft.net.sdk.web/") for s in sdk_low) or "{349c5851-65df-11da-9384-00065b846f21}" in guids or "system.web.http" in dll_lows or "microsoft.aspnetcore.openapi" in pkg_lows or "microsoft.aspnetcore.mvc" in pkg_lows:
        return "API", []
    if props.get("usewindowsforms", "").lower() == "true" or "system.windows.forms" in dll_lows:
        return "WinForms", []
    return ("Konsole", []) if props.get("outputtype", "").lower() in ("exe", "winexe") else ("Bibliothek", [])


def _parse_csproj(
    csproj_path: Path, root: Path,
    build_props_by_dir: dict[Path, tuple[ET.Element, Path]],
    pkg_props_by_dir: dict[Path, tuple[ET.Element, Path]],
    project_files: list[Path],
    files_by_rel: dict[str, Path],
    files_by_rel_lower: dict[str, tuple[str, Path]],
    issues: list[FileIssue],
) -> ProjectInfo:
    rel = rel_posix(csproj_path, root)
    text, err = _read_text_with_reason(csproj_path)
    if text is None:
        reason = err or "Datei nicht lesbar"
        issues.append(FileIssue(rel, reason))
        return ProjectInfo(rel, csproj_path.stem, "Bibliothek", [], ["unbekannt"], parse_error=reason)

    elem = _parse_xml_text(text)
    if elem is None:
        issues.append(FileIssue(rel, "Ungültiges XML"))
        return ProjectInfo(rel, csproj_path.stem, "Bibliothek", [], ["unbekannt"], parse_error="Ungültiges XML")

    has_sdk = bool(elem.attrib.get("Sdk")) or any(_local_tag(n.tag) == "Sdk" for n in _iter_xml(elem))
    props_chain = _collect_props_chain(csproj_path.parent, root, build_props_by_dir, "Directory.Build.props") if has_sdk else []
    inherited_props: dict[str, str] = {}
    sdks: list[str] = []
    for prop_elem, prop_path in props_chain:
        inherited_props.update(_extract_msbuild_props(prop_elem, prop_path, root, files_by_rel, files_by_rel_lower))
        if prop_elem.attrib.get("Sdk"):
            sdks.append(prop_elem.attrib["Sdk"])

    local_props = _extract_msbuild_props(elem, csproj_path, root, files_by_rel, files_by_rel_lower)
    props = {**inherited_props, **local_props}
    if elem.attrib.get("Sdk"):
        sdks.append(elem.attrib["Sdk"])
    sdks.extend(n.attrib["Name"] for n in _iter_xml(elem) if _local_tag(n.tag) == "Sdk" and n.attrib.get("Name"))

    cpm_versions, global_pkg_refs = _extract_cpm_versions(csproj_path.parent, root, pkg_props_by_dir, props, files_by_rel, files_by_rel_lower)

    raw_tfms = (
        local_props.get("targetframeworks") or local_props.get("targetframework") or local_props.get("targetframeworkversion")
        or inherited_props.get("targetframeworks") or inherited_props.get("targetframework") or inherited_props.get("targetframeworkversion")
        or ""
    )
    tfms = [normalize_tfm(t) for t in _expand_msbuild_props(raw_tfms, props).split(";") if t.strip()]
    support_notes = [describe_tfm_support(t) for t in tfms] if tfms else ["unbekannt"]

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
        add_pkg(PackageUsage(pkg_id, ver or "(unbekannt)", rel, "GlobalPackageReference", match_paid_vendor(pkg_id)))

    base_dir_rel = posixpath.dirname(rel)
    pkg_cfg_rel = posixpath.join(base_dir_rel, "packages.config") if base_dir_rel else "packages.config"
    if (pkg_cfg_hit := files_by_rel_lower.get(pkg_cfg_rel.lower())) is not None:
        for p in _parse_packages_config(pkg_cfg_hit[1], rel, root, issues):
            add_pkg(p)

    proj_refs: list[str] = []
    seen_proj_refs: set[str] = set()
    missing_proj_refs: list[MissingProjectRef] = []
    dll_refs: list[DllReference] = []
    all_ref_names: list[str] = []
    has_xaml_item = False

    for node in _iter_xml(elem):
        tag = _local_tag(node.tag)
        if tag == "ProjectReference":
            inc = (node.attrib.get("Include") or "").strip()
            if not inc:
                continue
            expanded_inc = _expand_msbuild_props(inc, props).replace("\\", "/")
            if "$(" in expanded_inc:
                missing_proj_refs.append(MissingProjectRef(rel, inc, expanded_inc))
                continue
            resolved_rel, exists, _ = _resolve_repo_path(base_dir_rel, expanded_inc, csproj_path.parent, root, files_by_rel, files_by_rel_lower)
            if exists:
                if resolved_rel.lower() not in seen_proj_refs:
                    seen_proj_refs.add(resolved_rel.lower())
                    proj_refs.append(resolved_rel)
            else:
                missing_proj_refs.append(MissingProjectRef(rel, inc, resolved_rel))
        elif tag == "Reference":
            inc = (node.attrib.get("Include") or "").strip()
            if inc:
                all_ref_names.append(inc)
            hint = next((ch.text.strip() for ch in node if _local_tag(ch.tag) == "HintPath" and ch.text), "")
            if hint:
                expanded_hint = _expand_msbuild_props(hint, props).replace("\\", "/")
                if "$(" in expanded_hint:
                    resolved_rel, exists = expanded_hint, False
                else:
                    resolved_rel, exists, _ = _resolve_repo_path(base_dir_rel, expanded_hint, csproj_path.parent, root, files_by_rel, files_by_rel_lower)
                short_name = inc.split(",", 1)[0].strip() if inc else Path(expanded_hint).stem
                vendor = match_paid_vendor(short_name) or match_paid_vendor(Path(expanded_hint).stem)
                dll_refs.append(DllReference(short_name, hint, resolved_rel, exists, rel, vendor))
        elif tag in ("Page", "ApplicationDefinition") and (node.attrib.get("Include") or "").lower().endswith(".xaml"):
            has_xaml_item = True

    kind, test_fws = _classify_csharp_project(sdks, props, packages, all_ref_names, project_files, has_xaml_item)
    return ProjectInfo(rel, csproj_path.stem, kind, tfms, support_notes, proj_refs, missing_proj_refs, packages, dll_refs, test_fws)


GRADLE_DEP_RE = re.compile(r"""(?m)\b(?:implementation|api|compileOnly|runtimeOnly|testImplementation|testRuntimeOnly)\s*\(?\s*["']([^:"'\s]+:[^:"'\s]+)(?::([^"'\s]+))?["']""")
GRADLE_PROJ_REF_RE = re.compile(r"""\bproject\s*\(\s*["']:([^"']+)["']\s*\)""")
GRADLE_JVM_RE = re.compile(r"""(?:jvmToolchain\s*\(\s*(\d+)\s*\)|jvmTarget(?:\s*=\s*|\.\s*set\s*\(\s*JvmTarget\.JVM_)["']?(\d+(?:\.\d+)?)["']?)""")


def _parse_gradle_kotlin_project(
    gradle_path: Path, root: Path, project_files: list[Path], all_gradle_dirs: dict[str, Path], issues: list[FileIssue]
) -> ProjectInfo | None:
    rel = rel_posix(gradle_path, root)
    text, err = _read_text_with_reason(gradle_path)
    if text is None:
        issues.append(FileIssue(rel, err or "Datei nicht lesbar"))
        return None
    has_kt = any(p.suffix.lower() == ".kt" for p in project_files)
    if (not has_kt and not re.search(r"(?i)\bkotlin\b", text)) or (not has_kt and "apply false" in text and "dependencies" not in text):
        return None

    jvm_match = GRADLE_JVM_RE.search(text)
    tfms = [f"JVM {jvm_match.group(1) or jvm_match.group(2)} (Kotlin)"] if jvm_match else ["Kotlin/JVM"]
    packages: list[PackageUsage] = []
    test_fws: list[str] = []
    for match in GRADLE_DEP_RE.finditer(text):
        coord = match.group(1)
        packages.append(PackageUsage(coord, match.group(2) or "(BOM/unbekannt)", rel, "Gradle", match_paid_vendor(coord)))
        low = coord.lower()
        for needle, fw in (("junit", "JUnit"), ("kotlin-test", "kotlin-test"), ("kotest", "Kotest")):
            if needle in low and fw not in test_fws:
                test_fws.append(fw)

    proj_refs: list[str] = []
    missing_refs: list[MissingProjectRef] = []
    for match in GRADLE_PROJ_REF_RE.finditer(text):
        sub_key = match.group(1).replace(":", "/").strip("/")
        if (target_gradle := all_gradle_dirs.get(sub_key.lower())) is not None:
            proj_refs.append(rel_posix(target_gradle, root))
        else:
            missing_refs.append(MissingProjectRef(rel, f":{match.group(1)}", sub_key))

    return ProjectInfo(rel, gradle_path.parent.name, "Kotlin", tfms, [describe_tfm_support(t) for t in tfms], proj_refs, missing_refs, packages, [], test_fws)


def find_cycles(edges: dict[str, list[str]], limit: int = 50) -> list[list[str]]:
    """Find directed cycles via iterative Tarjan strongly connected components in O(V + E)."""
    adj = {u: sorted(set(vs)) for u, vs in edges.items()}
    index_counter = 0
    indices: dict[str, int] = {}
    lowlink: dict[str, int] = {}
    on_stack: set[str] = set()
    tarjan_stack: list[str] = []
    sccs: list[list[str]] = []

    for start in sorted(adj):
        if start in indices:
            continue
        indices[start] = lowlink[start] = index_counter
        index_counter += 1
        tarjan_stack.append(start)
        on_stack.add(start)
        call_stack: list[tuple[str, list[str], int]] = [(start, adj.get(start, []), 0)]

        while call_stack:
            v, nbrs, idx = call_stack[-1]
            if idx < len(nbrs):
                call_stack[-1] = (v, nbrs, idx + 1)
                w = nbrs[idx]
                if w not in indices:
                    indices[w] = lowlink[w] = index_counter
                    index_counter += 1
                    tarjan_stack.append(w)
                    on_stack.add(w)
                    call_stack.append((w, adj.get(w, []), 0))
                elif w in on_stack and indices[w] < lowlink[v]:
                    lowlink[v] = indices[w]
            else:
                call_stack.pop()
                if call_stack and lowlink[v] < lowlink[call_stack[-1][0]]:
                    lowlink[call_stack[-1][0]] = lowlink[v]
                if lowlink[v] == indices[v]:
                    comp: list[str] = []
                    while True:
                        member = tarjan_stack.pop()
                        on_stack.remove(member)
                        comp.append(member)
                        if member == v:
                            break
                    sccs.append(comp)

    cyclic_sccs = sorted(
        ((min(c), c) for c in sccs if len(c) > 1 or (c and c[0] in adj.get(c[0], ()))),
        key=lambda item: item[0],
    )
    cycles: list[list[str]] = []
    for start, comp in cyclic_sccs[:limit]:
        if len(comp) == 1:
            cycles.append([start, start])
            continue
        comp_set = set(comp)
        parent_map: dict[str, str] = {}
        queue: deque[str] = deque([start])
        found_end: str | None = None
        while queue and found_end is None:
            u = queue.popleft()
            for w in adj.get(u, ()):
                if w not in comp_set:
                    continue
                if w == start and u != start:
                    found_end = u
                    break
                if w != start and w not in parent_map:
                    parent_map[w] = u
                    queue.append(w)
        if found_end is not None:
            rev: list[str] = []
            cur = found_end
            while cur != start:
                rev.append(cur)
                cur = parent_map[cur]
            rev.reverse()
            cycles.append([start, *rev, start])

    cycles.sort()
    return cycles


# --- Iterative Single-Pass C# / Razor / Kotlin Lexers -----------------------------


@dataclass(slots=True)
class _CsStringFrame:
    mode: str  # "regular", "verbatim", "raw"
    dollars: int
    closing: str
    tok_line: int
    outer_tokens: list[Token]
    parts: list[str] = field(default_factory=list)
    inner_tokens: list[Token] = field(default_factory=list)
    hole_tokens: list[Token] = field(default_factory=list)
    has_hole: bool = False
    brace_depth: int = 0
    paren_depth: int = 0
    bracket_depth: int = 0
    in_format: bool = False
    depth0_ternary_q: int = 0
    tokens_since_q: int = 0


_CS_ESCAPES = {"n": "\n", "r": "\r", "t": "\t", '"': '"', "\\": "\\"}
_CS_TWO_OPS = frozenset({"&&", "||", "??", "?.", "?[", "=>", "+=", "-=", "==", "!=", "<=", ">=", "::"})


def _tokenize_csharp_core(
    source: str, start_line: int = 1, start_pos: int = 0, stop_on_unmatched_rbrace: bool = False
) -> tuple[list[Token], int, bool]:
    """Iterative single-pass O(n) C# lexer handling all string kinds and nested holes without recursion."""
    tokens: list[Token] = []
    cur_tokens: list[Token] = tokens
    string_stack: list[_CsStringFrame] = []
    active_str: _CsStringFrame | None = None
    n = len(source)
    i = start_pos
    line = start_line
    at_line_start = True
    outer_brace_depth = 0

    def emit(kind: str, text: str, tok_line: int) -> None:
        cur_tokens.append(Token(kind, text, tok_line))
        if string_stack:
            string_stack[-1].tokens_since_q += 1

    def close_active_string(frame: _CsStringFrame) -> None:
        nonlocal cur_tokens, active_str, i
        if i + 1 < n and source[i : i + 2].lower() == "u8":
            i += 2
        frame.outer_tokens.append(Token("STRING", "".join(frame.parts), frame.tok_line, frame.has_hole, tuple(frame.inner_tokens)))
        cur_tokens = frame.outer_tokens
        active_str = None

    def enter_hole(frame: _CsStringFrame) -> None:
        nonlocal cur_tokens, active_str, at_line_start
        frame.has_hole = True
        frame.parts.append("{expr}")
        frame.hole_tokens = []
        frame.brace_depth = frame.paren_depth = frame.bracket_depth = 0
        frame.in_format = False
        frame.depth0_ternary_q = frame.tokens_since_q = 0
        string_stack.append(frame)
        cur_tokens = frame.hole_tokens
        active_str = None
        at_line_start = False

    def exit_hole() -> None:
        nonlocal active_str
        frame = string_stack.pop()
        frame.inner_tokens.extend(frame.hole_tokens)
        frame.hole_tokens = []
        active_str = frame

    while i < n:
        if active_str is not None:
            frame = active_str
            ch = source[i]
            if frame.mode == "raw":
                if source.startswith(frame.closing, i):
                    i += len(frame.closing)
                    close_active_string(frame)
                    continue
                if frame.dollars > 0 and ch == "{":
                    b_end = i
                    while b_end < n and source[b_end] == "{":
                        b_end += 1
                    b_count = b_end - i
                    if b_count >= frame.dollars:
                        if b_count > frame.dollars:
                            frame.parts.append("{" * (b_count - frame.dollars))
                        i = b_end
                        enter_hole(frame)
                    else:
                        frame.parts.append("{" * b_count)
                        i = b_end
                    continue
                m = (_RAW_ISTR_RE if frame.dollars > 0 else _VERB_STR_RE).match(source, i)
                chunk = m.group(0) if m else ch
                line += chunk.count("\n")
                frame.parts.append(chunk)
                i += len(chunk)
                continue

            # Verbatim (@"...", $@"...") and regular ("...", $"...") share brace-interpolation rules.
            if frame.mode == "regular" and ch == "\\":
                if i + 1 < n:
                    nxt = source[i + 1]
                    frame.parts.append(_CS_ESCAPES.get(nxt, nxt))
                    if nxt == "\n":
                        line += 1
                    i += 2
                else:
                    i += 1
                continue
            if ch == '"':
                if frame.mode == "verbatim" and i + 1 < n and source[i + 1] == '"':
                    frame.parts.append('"')
                    i += 2
                    continue
                i += 1
                close_active_string(frame)
                continue
            if frame.mode == "regular" and ch == "\n":
                line += 1
                i += 1
                close_active_string(frame)
                at_line_start = True
                continue
            if frame.dollars > 0 and ch in "{}":
                if ch == "{":
                    if i + 1 < n and source[i + 1] == "{":
                        frame.parts.append("{")
                        i += 2
                    else:
                        i += 1
                        enter_hole(frame)
                else:
                    frame.parts.append("}")
                    i += 2 if (i + 1 < n and source[i + 1] == "}") else 1
                continue
            chunk_re = (_VERB_ISTR_RE if frame.dollars > 0 else _VERB_STR_RE) if frame.mode == "verbatim" else (_REG_ISTR_RE if frame.dollars > 0 else _REG_STR_RE)
            m = chunk_re.match(source, i)
            chunk = m.group(0) if m else ch
            if frame.mode == "verbatim":
                line += chunk.count("\n")
            frame.parts.append(chunk)
            i += len(chunk)
            continue

        # Code mode (top-level or inside an interpolation hole)
        if string_stack:
            hole = string_stack[-1]
            if hole.in_format:
                if source.startswith("}" * hole.dollars, i):
                    i += hole.dollars
                    exit_hole()
                    continue
                if (hole.mode == "regular" and source[i] == "\n") or (hole.mode == "raw" and source.startswith(hole.closing, i)):
                    exit_hole()
                    continue
                m = _FMT_CHUNK_RE.match(source, i)
                if m:
                    i = m.end()
                else:
                    if source[i] == "\n":
                        line += 1
                    i += 1
                continue
            if hole.brace_depth == 0 and hole.paren_depth == 0 and hole.bracket_depth == 0:
                if source.startswith("}" * hole.dollars, i):
                    i += hole.dollars
                    exit_hole()
                    continue
                if source[i] == ":" and source[i : i + 2] != "::":
                    if hole.depth0_ternary_q > 0 and hole.tokens_since_q > 0:
                        hole.depth0_ternary_q -= 1
                        emit("PUNCT", ":", line)
                    else:
                        hole.in_format = True
                    i += 1
                    continue

        ch = source[i]
        if ch in " \t\f\v":
            m = _WS_RE.match(source, i)
            i = m.end() if m else i + 1
            continue
        if ch == "\n":
            line += 1
            i += 1
            at_line_start = True
            continue
        if ch == "#" and at_line_start:
            end = source.find("\n", i)
            if end == -1:
                i = n
                break
            i, line, at_line_start = end + 1, line + 1, True
            continue

        at_line_start = False

        if ch == "/" and i + 1 < n and source[i + 1] in "/*":
            if source[i + 1] == "/":
                end = source.find("\n", i + 2)
                if end == -1:
                    i = n
                    break
                i, line, at_line_start = end + 1, line + 1, True
            else:
                end = source.find("*/", i + 2)
                if end == -1:
                    line += source.count("\n", i)
                    i = n
                    break
                line += source.count("\n", i, end + 2)
                i = end + 2
            continue

        if ch in ('"', "$", "@"):
            p, dollars, verbatim = i, 0, False
            if ch == "@":
                if p + 1 < n and source[p + 1] == "$":
                    verbatim, dollars, p = True, 1, p + 2
                elif p + 1 < n and source[p + 1] == '"':
                    verbatim, p = True, p + 1
            elif ch == "$":
                while p < n and source[p] == "$":
                    dollars += 1
                    p += 1
                if dollars == 1 and p < n and source[p] == "@":
                    verbatim, p = True, p + 1

            if p < n and source[p] == '"':
                if string_stack:
                    string_stack[-1].tokens_since_q += 1
                q_end = p
                while q_end < n and source[q_end] == '"':
                    q_end += 1
                q_count = q_end - p
                if not verbatim and q_count >= 3:
                    active_str, i = _CsStringFrame("raw", dollars, '"' * q_count, line, cur_tokens), q_end
                else:
                    active_str, i = _CsStringFrame("verbatim" if verbatim else "regular", dollars, '"', line, cur_tokens), p + 1
                continue

            if ch == "@" and i + 1 < n and (source[i + 1].isalpha() or source[i + 1] == "_"):
                m = _IDENT_RE.match(source, i + 1)
                end_id = m.end() if m else i + 2
                emit("VERBATIM_IDENT", source[i:end_id], line)
                i = end_id
                continue

        if ch == "'":
            tok_line, p = line, i + 1
            while p < n:
                if source[p] == "\\" and p + 1 < n:
                    if source[p + 1] == "\n":
                        line += 1
                    p += 2
                elif source[p] == "'":
                    p += 1
                    break
                elif source[p] == "\n":
                    line += 1
                    p += 1
                    break
                else:
                    p += 1
            emit("CHAR", source[i:p], tok_line)
            i = p
            continue

        if ch.isalpha() or ch == "_":
            m = _IDENT_RE.match(source, i)
            end_id = m.end() if m else i + 1
            emit("IDENT", source[i:end_id], line)
            i = end_id
            continue
        if ch.isdigit():
            m = _NUM_RE.match(source, i)
            end_num = m.end() if m else i + 1
            emit("NUMBER", source[i:end_num], line)
            i = end_num
            continue
        if source[i : i + 3] == "??=":
            emit("OP", "??=", line)
            i += 3
            continue
        if (two := source[i : i + 2]) in _CS_TWO_OPS:
            emit("OP", two, line)
            i += 2
            continue
        if ch in "+-*/%&|^!~<>=":
            emit("OP", ch, line)
            i += 1
            continue

        if string_stack:
            hole = string_stack[-1]
            if ch == "{":
                hole.brace_depth += 1
            elif ch == "}":
                hole.brace_depth = max(0, hole.brace_depth - 1)
            elif ch == "(":
                hole.paren_depth += 1
            elif ch == ")":
                hole.paren_depth = max(0, hole.paren_depth - 1)
            elif ch == "[":
                hole.bracket_depth += 1
            elif ch == "]":
                hole.bracket_depth = max(0, hole.bracket_depth - 1)
            elif ch == "?" and hole.brace_depth == 0 and hole.paren_depth == 0 and hole.bracket_depth == 0:
                hole.depth0_ternary_q += 1
                hole.tokens_since_q = -1
        elif stop_on_unmatched_rbrace:
            if ch == "{":
                outer_brace_depth += 1
            elif ch == "}":
                if outer_brace_depth == 0:
                    return tokens, i, True
                outer_brace_depth -= 1

        emit("PUNCT", ch, line)
        i += 1

    if active_str is not None:
        close_active_string(active_str)
    while string_stack:
        frame = string_stack.pop()
        frame.inner_tokens.extend(frame.hole_tokens)
        frame.outer_tokens.append(Token("STRING", "".join(frame.parts), frame.tok_line, frame.has_hole, tuple(frame.inner_tokens)))

    return tokens, i, False


def tokenize_csharp(source: str, start_line: int = 1) -> list[Token]:
    """Single-pass iterative O(n) C# lexer handling comments, raw/verbatim/interpolated strings, and preprocessor."""
    return _tokenize_csharp_core(source, start_line=start_line)[0]


def _blank_delimited_comments(text: str, open_delim: str, close_delim: str) -> str:
    """Replace delimited comments with equal newline counts in strict O(n) time (no ReDoS)."""
    if open_delim not in text:
        return text
    parts: list[str] = []
    pos = 0
    while (start := text.find(open_delim, pos)) != -1:
        parts.append(text[pos:start])
        end = text.find(close_delim, start + len(open_delim))
        if end == -1:
            parts.append(text[start:])
            return "".join(parts)
        end += len(close_delim)
        parts.append("\n" * text.count("\n", start, end))
        pos = end
    parts.append(text[pos:])
    return "".join(parts)


_RAZOR_BLOCK_RE = re.compile(r"@(?:code|functions)\s*\{")


def extract_razor_code_blocks(
    text: str, rel: str | None = None, issues: list[FileIssue] | None = None
) -> list[tuple[int, str]]:
    """Extract @code { ... } and @functions { ... } blocks using the full C# lexer for brace matching."""
    cleaned = _blank_delimited_comments(text, "@*", "*@")
    blocks: list[tuple[int, str]] = []
    pos, n = 0, len(cleaned)
    while pos < n and (match := _RAZOR_BLOCK_RE.search(cleaned, pos)) is not None:
        brace_start = match.end() - 1
        start_line = cleaned.count("\n", 0, brace_start) + 1
        _, end_pos, closed = _tokenize_csharp_core(cleaned, start_line=start_line, start_pos=brace_start + 1, stop_on_unmatched_rbrace=True)
        if not closed:
            if issues is not None and rel is not None:
                issues.append(FileIssue(rel, "Unvollständiger @code-Block"))
            break
        blocks.append((start_line, cleaned[brace_start + 1 : end_pos]))
        pos = end_pos + 1
    return blocks


_KT_TWO_OPS = frozenset({"&&", "||", "?:", "?.", "+=", "==", "!=", "<=", ">=", "->"})


def tokenize_kotlin(source: str, start_line: int = 1) -> list[Token]:
    """Single-pass iterative O(n) Kotlin lexer handling nested block comments and interpolated/raw strings."""
    tokens: list[Token] = []
    n, i, line = len(source), 0, start_line

    def skip_block_comment(pos: int) -> int:
        nonlocal line
        depth, p = 1, pos
        while p < n and depth > 0:
            two = source[p : p + 2]
            if two == "/*":
                depth, p = depth + 1, p + 2
            elif two == "*/":
                depth, p = depth - 1, p + 2
            else:
                if source[p] == "\n":
                    line += 1
                p += 1
        return p

    def skip_quoted(pos: int, quote: str) -> int:
        nonlocal line
        p = pos + 1
        while p < n:
            c = source[p]
            if c == "\\" and p + 1 < n:
                p += 2
            elif c == quote or c == "\n":
                if c == "\n":
                    line += 1
                return p + 1
            else:
                p += 1
        return p

    def skip_kt_hole(pos: int) -> int:
        nonlocal line
        depth, p = 1, pos
        while p < n and depth > 0:
            c = source[p]
            if c == "{":
                depth, p = depth + 1, p + 1
            elif c == "}":
                depth, p = depth - 1, p + 1
            elif c == "\n":
                line, p = line + 1, p + 1
            elif c == "/" and p + 1 < n and source[p + 1] == "/":
                end = source.find("\n", p + 2)
                if end == -1:
                    return n
                line, p = line + 1, end + 1
            elif c == "/" and p + 1 < n and source[p + 1] == "*":
                p = skip_block_comment(p + 2)
            elif c == '"':
                if source.startswith('"""', p):
                    end = source.find('"""', p + 3)
                    if end == -1:
                        line += source.count("\n", p)
                        return n
                    line += source.count("\n", p, end + 3)
                    p = end + 3
                else:
                    p = skip_quoted(p, '"')
            elif c == "'":
                p = skip_quoted(p, "'")
            else:
                p += 1
        return p

    while i < n:
        ch = source[i]
        if ch in " \t\f\v":
            m = _WS_RE.match(source, i)
            i = m.end() if m else i + 1
        elif ch == "\n":
            line, i = line + 1, i + 1
        elif ch == "/" and i + 1 < n and source[i + 1] == "/":
            end = source.find("\n", i + 2)
            if end == -1:
                break
            i, line = end + 1, line + 1
        elif ch == "/" and i + 1 < n and source[i + 1] == "*":
            i = skip_block_comment(i + 2)
        elif ch == '"':
            tok_line, is_raw = line, source.startswith('"""', i)
            p = i + (3 if is_raw else 1)
            parts: list[str] = []
            has_hole = False
            while p < n:
                if is_raw and source.startswith('"""', p):
                    p += 3
                    break
                c = source[p]
                if not is_raw:
                    if c == "\\" and p + 1 < n:
                        parts.append(source[p + 1])
                        p += 2
                        continue
                    if c == '"' or c == "\n":
                        if c == "\n":
                            line += 1
                        p += 1
                        break
                if c == "$" and p + 1 < n and (source[p + 1] == "{" or source[p + 1].isalpha() or source[p + 1] == "_"):
                    has_hole = True
                    parts.append("{expr}")
                    if source[p + 1] == "{":
                        p = skip_kt_hole(p + 2)
                    else:
                        m = _IDENT_RE.match(source, p + 1)
                        p = m.end() if m else p + 2
                    continue
                m = (_KT_RAW_RE if is_raw else _KT_STR_RE).match(source, p)
                chunk = m.group(0) if m else c
                if is_raw:
                    line += chunk.count("\n")
                parts.append(chunk)
                p += len(chunk)
            tokens.append(Token("STRING", "".join(parts), tok_line, has_hole))
            i = p
        elif ch == "'":
            tok_line = line
            end_c = skip_quoted(i, "'")
            tokens.append(Token("CHAR", source[i:end_c], tok_line))
            i = end_c
        elif ch.isalpha() or ch == "_":
            m = _IDENT_RE.match(source, i)
            end_id = m.end() if m else i + 1
            tokens.append(Token("IDENT", source[i:end_id], line))
            i = end_id
        elif ch.isdigit():
            m = _NUM_RE.match(source, i)
            end_num = m.end() if m else i + 1
            tokens.append(Token("NUMBER", source[i:end_num], line))
            i = end_num
        elif (two := source[i : i + 2]) in _KT_TWO_OPS:
            tokens.append(Token("OP", two, line))
            i += 2
        else:
            tokens.append(Token("OP" if ch in "+-*/%&|^!~<>=" else "PUNCT", ch, line))
            i += 1
    return tokens


def is_auto_generated_cs(text: str) -> bool:
    return any(
        (s := ln.strip().lower()).startswith(("//", "/*")) and ("<auto-generated" in s or "<autogenerated" in s)
        for ln in text.splitlines()[:10]
    )


# --- SQL & Connection String Detection --------------------------------------------


_SQL_IDENT_PAT = (
    r"(?:\{expr\}|(?:\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_#@][A-Za-z0-9_$-]*)"
    r"(?:\.(?:\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_][A-Za-z0-9_$-]*))*)"
)
_SQL_TABLE_REGEXES: dict[str, tuple[re.Pattern[str], ...]] = {
    "SELECT": (re.compile(rf"(?i)\b(?:FROM|JOIN)\s+({_SQL_IDENT_PAT})"),),
    "INSERT": (re.compile(rf"(?i)\bINTO\s+({_SQL_IDENT_PAT})"), re.compile(rf"(?i)\b(?:FROM|JOIN)\s+({_SQL_IDENT_PAT})")),
    "UPDATE": (re.compile(rf"(?i)\bUPDATE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?({_SQL_IDENT_PAT})"), re.compile(rf"(?i)\b(?:FROM|JOIN)\s+({_SQL_IDENT_PAT})")),
    "DELETE": (re.compile(rf"(?i)\b(?:FROM|JOIN)\s+({_SQL_IDENT_PAT})"),),
    "MERGE": (re.compile(rf"(?i)\bMERGE\s+(?:INTO\s+)?({_SQL_IDENT_PAT})"), re.compile(rf"(?i)\bUSING\s+({_SQL_IDENT_PAT})")),
    "DDL": (re.compile(rf"(?i)\b(?:TABLE|VIEW|INDEX|PROCEDURE|PROC|FUNCTION|TRIGGER)\s+(?:IF\s+(?:NOT\s+)?EXISTS\s+)?({_SQL_IDENT_PAT})"),),
    "EXEC": (re.compile(rf"(?i)\bEXEC(?:UTE)?\s+({_SQL_IDENT_PAT})"),),
}


def _clean_table_ident(raw: str) -> str | None:
    cleaned = raw.strip().rstrip(",;)")
    if not cleaned or cleaned.startswith("("):
        return None
    if "{expr}" in cleaned:
        return "(dynamisch)"
    cleaned = cleaned.replace("[", "").replace("]", "").replace('"', "").replace("`", "")
    if not cleaned or cleaned.lower() in SQL_KEYWORDS_NOT_TABLES:
        return None
    return cleaned if re.fullmatch(r"[A-Za-z_#@][A-Za-z0-9_.$#-]*", cleaned) else None


def _extract_tables(sql: str, kind: str) -> list[str]:
    tables: list[str] = []
    for pat in _SQL_TABLE_REGEXES.get(kind, _SQL_TABLE_REGEXES["DDL"]):
        for m in pat.finditer(sql):
            if (ident := _clean_table_ident(m.group(1))) and ident not in tables:
                tables.append(ident)
    return tables


def classify_sql_text(raw_text: str) -> tuple[str, list[str]] | None:
    """Return (SQL kind, tables) if raw_text looks like real SQL, else None."""
    normalized = " ".join(raw_text[:65536].split()).strip()
    if len(normalized) < 8:
        return None
    probe = re.sub(r"(?i)^(?:SET\s+NOCOUNT\s+(?:ON|OFF)\s*;\s*)+", "", normalized)
    if re.match(r"(?i)^WITH\s+[A-Za-z_][A-Za-z0-9_]*\s*(?:\([^)]*\)\s*)?AS\s*\(", probe):
        if m_main := re.search(r"(?i)\)\s*(SELECT|INSERT|UPDATE|DELETE|MERGE)\b", probe):
            probe = probe[m_main.start(1) :]

    if re.match(r"(?i)^SELECT\b", probe):
        if ENGLISH_REJECT_SELECT_RE.match(probe) and not re.search(r"(?i)\b(?:WHERE|JOIN|ORDER\s+BY|GROUP\s+BY|HAVING|LIMIT|OFFSET)\b|[*=@\[]", probe):
            return None
        if from_m := re.search(r"(?i)\bFROM\s+(\{expr\}|\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_#@][A-Za-z0-9_.$#-]*)(?:\s+([A-Za-z_][A-Za-z0-9_]*))?", probe):
            tbl, next_word = from_m.group(1).strip("[]\"`").lower(), (from_m.group(2) or "").lower()
            if tbl in SQL_KEYWORDS_NOT_TABLES:
                return None
            if next_word and next_word not in SQL_AFTER_TABLE_OK and not re.search(
                r"(?i)\b(?:WHERE|JOIN|ORDER\s+BY|GROUP\s+BY|HAVING|LIMIT|OFFSET|AS|DISTINCT|TOP)\b|[*=@,.(\[]|\{expr\}", probe
            ):
                return None
            return "SELECT", _extract_tables(probe, "SELECT")
        if re.match(r"(?i)^SELECT\s+(?:@@[A-Za-z_]+|SCOPE_IDENTITY\s*\(|LAST_INSERT_ROWID\s*\(|COUNT\s*\(|1\b(?:\s*;|$))", probe):
            return "SELECT", []
        return None

    if re.match(r"(?i)^INSERT\s+(?:OR\s+(?:IGNORE|REPLACE|ABORT|FAIL|ROLLBACK)\s+)?INTO\s+(?:\{expr\}|[\[\"`A-Za-z_])", probe):
        tables = _extract_tables(probe, "INSERT")
        return ("INSERT", tables) if (tables or "{expr}" in probe) else None

    if re.match(r"(?i)^UPDATE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?(?:\{expr\}|[\[\"`A-Za-z_][A-Za-z0-9_.$\[\]\"`-]*)\s+SET\b", probe):
        return "UPDATE", _extract_tables(probe, "UPDATE")

    if del_m := re.match(r"(?i)^DELETE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?FROM\s+(\{expr\}|\[[^\]]+\]|\"[^\"]+\"|`[^`]+`|[A-Za-z_#@][A-Za-z0-9_.$#-]*)(?:\s+([A-Za-z_][A-Za-z0-9_]*))?", probe):
        tbl, next_word = del_m.group(1).strip("[]\"`").lower(), (del_m.group(2) or "").lower()
        if tbl in SQL_KEYWORDS_NOT_TABLES:
            return None
        if next_word and next_word not in SQL_AFTER_TABLE_OK and not re.search(r"(?i)\b(?:WHERE|JOIN|USING|RETURNING|OUTPUT)\b|[=@\[]|\{expr\}", probe):
            return None
        return "DELETE", _extract_tables(probe, "DELETE")

    if re.match(r"(?i)^MERGE\s+(?:INTO\s+)?(?:\{expr\}|[\[\"`A-Za-z_]).*\bUSING\b", probe):
        return "MERGE", _extract_tables(probe, "MERGE")

    if ddl_m := re.match(r"(?i)^(CREATE|ALTER|DROP|TRUNCATE)\s+(?:OR\s+REPLACE\s+)?(?:TEMP(?:ORARY)?\s+)?(?:UNIQUE\s+)?(?:TABLE|VIEW|INDEX|PROCEDURE|PROC|FUNCTION|TRIGGER|SCHEMA|DATABASE)\b", probe):
        kind = ddl_m.group(1).upper()
        return kind, _extract_tables(probe, kind)

    if re.match(r"(?i)^EXEC(?:UTE)?\s+(?:dbo\.|sp_|xp_|[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*)", probe):
        return "EXEC", _extract_tables(probe, "EXEC")
    return None


def looks_like_connection_string(text: str) -> bool:
    sample = text[:65536]
    if CONN_URI_RE.search(sample):
        return True
    keys: set[str] = set()
    for m in CONN_KV_RE.finditer(sample):
        keys.add(m.group(1).lower().replace(" ", ""))
        if len(keys) >= 2:
            return True
    return "datasource" in keys and any(tok in sample.lower() for tok in (".db", ".sqlite", ":memory:"))


def _scan_json_connection_strings(text: str, rel: str, issues: list[FileIssue] | None) -> list[ConnectionStringHit]:
    """Iterative O(n) JSON/JSONC scanner reporting connection-string locations (never values) and syntax errors."""
    hits: list[ConnectionStringHit] = []
    # Container entries: [kind ("obj"|"arr"), expect_key, pending_key, in_conn_obj]
    stack: list[list[object]] = []
    comment_free: list[str] = []
    n, i, line, last_kept = len(text), 0, 1, 0
    syntax_error = False

    while i < n:
        ch = text[i]
        if ch in " \t\f\v":
            m = _WS_RE.match(text, i)
            i = m.end() if m else i + 1
        elif ch == "\n":
            line, i = line + 1, i + 1
        elif ch == "/" and i + 1 < n and text[i + 1] in "/*":
            comment_free.append(text[last_kept:i])
            if text[i + 1] == "/":
                end = text.find("\n", i + 2)
                if end == -1:
                    i = last_kept = n
                    break
                line, i, last_kept = line + 1, end + 1, end
            else:
                end = text.find("*/", i + 2)
                if end == -1:
                    syntax_error, last_kept = True, n
                    break
                line += text.count("\n", i, end + 2)
                comment_free.append(" ")
                i = last_kept = end + 2
        elif ch == "{":
            in_conn = False
            if stack and stack[-1][0] == "obj":
                pending = str(stack[-1][2] or "")
                in_conn = bool(stack[-1][3]) or pending.lower() == "connectionstrings"
                stack[-1][2], stack[-1][1] = None, False
            stack.append(["obj", True, None, in_conn])
            i += 1
        elif ch == "[":
            if stack and stack[-1][0] == "obj":
                stack[-1][2], stack[-1][1] = None, False
            stack.append(["arr", False, None, False])
            i += 1
        elif ch in "}]":
            if stack:
                stack.pop()
            else:
                syntax_error = True
            i += 1
        elif ch == ",":
            if stack and stack[-1][0] == "obj":
                stack[-1][1], stack[-1][2] = True, None
            i += 1
        elif ch == ":":
            if stack and stack[-1][0] == "obj":
                stack[-1][1] = False
            i += 1
        elif ch == '"':
            str_line, p = line, i + 1
            parts: list[str] = []
            closed = False
            while p < n:
                c = text[p]
                if c == '"':
                    p, closed = p + 1, True
                    break
                if c == "\\" and p + 1 < n:
                    nxt = text[p + 1]
                    if nxt == "\n":
                        line += 1
                    parts.append(_CS_ESCAPES.get(nxt, nxt))
                    p += 2
                    continue
                if c == "\n":
                    line, p = line + 1, p + 1
                    break
                m = _JSON_STR_CHUNK_RE.match(text, p)
                chunk = m.group(0) if m else c
                parts.append(chunk)
                p += len(chunk)
            if not closed:
                syntax_error = True
            val = "".join(parts)
            if stack and stack[-1][0] == "obj":
                frame = stack[-1]
                if frame[1]:
                    frame[2], frame[1] = val, False
                elif frame[2] is not None:
                    key = str(frame[2])
                    frame[2] = None
                    if val.strip():
                        if frame[3]:
                            hits.append(ConnectionStringHit(rel, str_line, "JSON-Konfiguration", f"ConnectionStrings:{key}"))
                        elif "connectionstring" in key.lower() or looks_like_connection_string(val):
                            hits.append(ConnectionStringHit(rel, str_line, "JSON-Konfiguration", key))
            i = p
        else:
            j = i + 1
            while j < n and text[j] not in ' \t\f\v\n{}[],:"/':
                j += 1
            if stack and stack[-1][0] == "obj" and not stack[-1][1]:
                stack[-1][2] = None
            i = j

    if stack:
        syntax_error = True
    if not syntax_error:
        comment_free.append(text[last_kept:])
        stripped_json = "".join(comment_free)
        try:
            json.loads(stripped_json)
        except (ValueError, RecursionError):
            try:
                json.loads(re.sub(r",(\s*[}\]])", r"\1", stripped_json))
            except (ValueError, RecursionError):
                syntax_error = True

    if syntax_error and issues is not None:
        issues.append(FileIssue(rel, "Ungültiges JSON"))
    return hits


_XML_ATTR_VALUE_STRIP_RE = re.compile(r'(?i)\b(?:connectionString|value)\s*=\s*"[^"]*"')


def scan_config_connection_strings(path: Path, rel: str, issues: list[FileIssue] | None = None) -> list[ConnectionStringHit]:
    """Scan JSON, XML .config, and .env files for connection string locations (never values!)."""
    name_low, suffix_low = path.name.lower(), path.suffix.lower()
    if name_low in ("packages.config", "nuget.config"):
        return []
    is_json_cfg = suffix_low == ".json" and not name_low.startswith("tsconfig") and any(m in name_low for m in JSON_CONFIG_NAME_MARKERS)
    is_xml_cfg = suffix_low == ".config"
    is_env_cfg = name_low == ".env" or name_low.startswith(".env.")
    if not (is_json_cfg or is_xml_cfg or is_env_cfg):
        return []

    text, err = _read_text_with_reason(path)
    if text is None:
        if issues is not None:
            issues.append(FileIssue(rel, err or "Datei nicht lesbar"))
        return []
    if is_json_cfg:
        return _scan_json_connection_strings(text, rel, issues)

    hits: list[ConnectionStringHit] = []
    if is_xml_cfg:
        if _parse_xml_text(text) is None and issues is not None:
            issues.append(FileIssue(rel, "Ungültiges XML"))
        cleaned = _blank_delimited_comments(text, "<!--", "-->")
        in_conn_section = False
        for lineno, line_text in enumerate(cleaned.splitlines(), start=1):
            if re.search(r"(?i)<\s*connectionStrings\b", line_text):
                in_conn_section = True
            safe_for_key = _XML_ATTR_VALUE_STRIP_RE.sub("", line_text)
            if in_conn_section and re.search(r"(?i)<\s*add\b", line_text):
                m = re.search(r'(?i)\bname\s*=\s*"([^"]+)"', safe_for_key)
                hits.append(ConnectionStringHit(rel, lineno, "XML-Konfiguration", m.group(1) if m else None))
            elif re.search(r'(?i)\bconnectionString\s*=\s*"[^"]+"', line_text):
                m = re.search(r'(?i)\b(?:name|key)\s*=\s*"([^"]+)"', safe_for_key)
                hits.append(ConnectionStringHit(rel, lineno, "XML-Konfiguration", m.group(1) if m else None))
            elif re.search(r"(?i)<\s*add\b", line_text):
                k_m = re.search(r'(?i)\bkey\s*=\s*"([^"]+)"', safe_for_key)
                v_m = re.search(r'(?i)\bvalue\s*=\s*"([^"]+)"', line_text)
                if k_m and v_m and ("connectionstring" in k_m.group(1).lower() or looks_like_connection_string(v_m.group(1))):
                    hits.append(ConnectionStringHit(rel, lineno, "XML-Konfiguration", k_m.group(1)))
            if re.search(r"(?i)</\s*connectionStrings\s*>", line_text):
                in_conn_section = False
        return hits

    for lineno, line_text in enumerate(text.splitlines(), start=1):
        stripped = line_text.strip()
        if stripped and not stripped.startswith("#") and "=" in stripped:
            key, val = stripped.split("=", 1)
            key, val = key.strip(), val.strip().strip('"').strip("'")
            if val and (ENV_CONN_KEY_RE.search(key) or looks_like_connection_string(val)):
                hits.append(ConnectionStringHit(rel, lineno, "Env-Datei", key))
    return hits


# --- Token-Stream Analysis (SQL, Smells, Branches, Tests) -------------------------


def _build_bracket_matches(tokens: list[Token]) -> dict[int, int]:
    """Precompute matching ( ) and [ ] indices in a single O(n) pass so skips are O(1)."""
    matches: dict[int, int] = {}
    parens: list[int] = []
    brackets: list[int] = []
    for idx, tok in enumerate(tokens):
        if tok.kind != "PUNCT":
            continue
        if tok.text == "(":
            parens.append(idx)
        elif tok.text == ")" and parens:
            matches[parens.pop()] = idx
        elif tok.text == "[":
            brackets.append(idx)
        elif tok.text == "]" and brackets:
            matches[brackets.pop()] = idx
    return matches


def _ternary_question_indices(tokens: list[Token]) -> set[int]:
    """Identify ternary `?` indices (excluding nullable `T?`) in a single O(n) right-to-left pass."""
    n = len(tokens)
    result: set[int] = set()
    colon_in_scope: list[bool] = [False]
    for idx in range(n - 1, -1, -1):
        tok = tokens[idx]
        if tok.kind in ("PUNCT", "OP"):
            t = tok.text
            if t in (")", "]", "}"):
                colon_in_scope.append(False)
            elif t in ("(", "[", "{"):
                if len(colon_in_scope) > 1:
                    colon_in_scope.pop()
                else:
                    colon_in_scope[0] = False
            elif t == ":":
                colon_in_scope[-1] = True
            elif t in (";", ",", "=", "=>"):
                colon_in_scope[-1] = False
            elif t == "?" and colon_in_scope[-1] and idx + 1 < n:
                nxt = tokens[idx + 1]
                if nxt.kind in ("PUNCT", "OP") and nxt.text in (",", ")", "]", ">", ";", "=", "{", "}"):
                    continue
                if nxt.kind in ("IDENT", "VERBATIM_IDENT") and nxt.text not in _NON_NULLABLE_EXPR_KW and idx + 2 < n:
                    after = tokens[idx + 2]
                    if after.kind in ("PUNCT", "OP") and after.text in (",", ")", "]", "=", ";", "{", "=>"):
                        continue
                result.add(idx)
    return result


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
    """Iteratively analyze a token stream and all nested interpolation holes. Returns (branches, test_counts)."""
    branches = 0
    test_counts: dict[str, int] = defaultdict(int)
    worklist: deque[list[Token]] = deque([tokens])

    while worklist:
        cur = worklist.popleft()
        n = len(cur)
        for tok in cur:
            if tok.inner_tokens:
                worklist.append(list(tok.inner_tokens))

        # 1. SQL & connection-string literals (+ chains and += updates)
        sql_var_index: dict[str, int] = {}
        i = 0
        while i < n:
            tok = cur[i]
            if tok.kind == "IDENT" and tok.text in sql_var_index and i + 1 < n and cur[i + 1].text == "+=":
                hit = sql_hits[sql_var_index[tok.text]]
                j = i + 2
                rhs_interp = rhs_concat = False
                while j < n and not (cur[j].kind == "PUNCT" and cur[j].text == ";"):
                    if cur[j].kind == "STRING":
                        rhs_interp = rhs_interp or cur[j].has_interpolation_hole
                    elif cur[j].kind in ("IDENT", "VERBATIM_IDENT"):
                        rhs_concat = True
                    j += 1
                if rhs_concat or rhs_interp:
                    flags = [f for f, on in (("+", "+" in hit.composition or rhs_concat), ('$""', '$""' in hit.composition or rhs_interp), ("string.Format", "string.Format" in hit.composition)) if on]
                    hit.composition, hit.is_dangerous = f"Gefahr ({', '.join(flags)})", True
                i = j + 1
                continue

            if tok.kind == "STRING":
                chain_line = tok.line
                assigned_var = cur[i - 2].text if (i >= 2 and cur[i - 1].text == "=" and cur[i - 2].kind == "IDENT") else None
                parts, has_interp = [tok.text], tok.has_interpolation_hole
                has_concat = i >= 2 and cur[i - 1].kind == "OP" and cur[i - 1].text == "+" and cur[i - 2].kind != "STRING"
                has_format = i >= 2 and cur[i - 1].text == "(" and cur[i - 2].text == "Format" and bool(re.search(r"\{\d+\}", tok.text))

                j = i + 1
                while j < n and cur[j].kind == "OP" and cur[j].text == "+":
                    j += 1
                    if j >= n:
                        break
                    if cur[j].kind == "STRING":
                        parts.append(cur[j].text)
                        has_interp = has_interp or cur[j].has_interpolation_hole
                        j += 1
                    else:
                        has_concat = True
                        parts.append(" {expr} ")
                        depth = 0
                        while j < n:
                            t = cur[j]
                            if t.kind in ("PUNCT", "OP"):
                                if t.text in ("(", "[", "{"):
                                    depth += 1
                                elif t.text in (")", "]", "}"):
                                    if depth == 0:
                                        break
                                    depth -= 1
                                elif depth == 0 and t.text in ("+", ";", ",", "=>", ":"):
                                    break
                            j += 1

                combined = "".join(parts)
                if looks_like_connection_string(combined):
                    conn_hits.append(ConnectionStringHit(rel, chain_line, "Code-Literal"))
                elif (sql_res := classify_sql_text(combined)) is not None:
                    sql_kind, tables = sql_res
                    flags = [f for f, on in (("+", has_concat), ('$""', has_interp), ("string.Format", has_format)) if on]
                    sql_hits.append(SqlHit(rel, chain_line, sql_kind, tables, f"Gefahr ({', '.join(flags)})" if flags else "statisch", bool(flags)))
                    if assigned_var:
                        sql_var_index[assigned_var] = len(sql_hits) - 1
                i = j
                continue
            i += 1

        # 2. Branches, smells, and tests
        if lang == "kt":
            for idx, tok in enumerate(cur):
                if (tok.kind == "IDENT" and tok.text in KT_BRANCH_KEYWORDS) or (tok.kind == "OP" and tok.text in KT_BRANCH_OPS):
                    branches += 1
                elif tok.kind == "PUNCT" and tok.text == "@" and idx + 1 < n and cur[idx + 1].kind == "IDENT":
                    if cur[idx + 1].text in ("Test", "ParameterizedTest", "RepeatedTest"):
                        test_counts[project_test_fws[0] if project_test_fws else "JUnit/Kotlin"] += 1
            continue

        match_close = _build_bracket_matches(cur)
        ternary_qs = _ternary_question_indices(cur)
        in_header_stmt = False
        for idx, tok in enumerate(cur):
            if tok.kind == "IDENT" and tok.text in ("using", "namespace") and idx + 1 < n and cur[idx + 1].text not in ("(", "var"):
                in_header_stmt = True
            elif in_header_stmt and tok.kind == "PUNCT" and tok.text in (";", "{"):
                in_header_stmt = False

            if (tok.kind == "IDENT" and tok.text in CS_BRANCH_KEYWORDS) or (tok.kind == "OP" and tok.text in CS_BRANCH_OPS) or idx in ternary_qs:
                branches += 1

            if tok.kind == "IDENT" and tok.text == "async":
                j = idx + 1
                while j < n and cur[j].kind == "IDENT" and cur[j].text in CS_MODIFIERS:
                    j += 1
                if j < n and cur[j].kind == "IDENT" and cur[j].text == "void":
                    smells["async_void"].append(SmellHit(rel, tok.line, "async void", cur[j + 1].text if j + 1 < n and cur[j + 1].kind == "IDENT" else ""))

            elif tok.kind == "IDENT" and tok.text == "catch":
                j = idx + 1
                if j < n and cur[j].kind == "PUNCT" and cur[j].text == "(":
                    j = match_close[j] + 1 if j in match_close else n
                if j < n and cur[j].kind == "IDENT" and cur[j].text == "when":
                    j += 1
                    if j < n and cur[j].kind == "PUNCT" and cur[j].text == "(":
                        j = match_close[j] + 1 if j in match_close else n
                if j < n and cur[j].kind == "PUNCT" and cur[j].text == "{":
                    k = j + 1
                    while k < n and cur[k].kind == "PUNCT" and cur[k].text == ";":
                        k += 1
                    if k < n and cur[k].kind == "PUNCT" and cur[k].text == "}":
                        smells["empty_catch"].append(SmellHit(rel, tok.line, "leerer catch"))

            elif tok.kind == "IDENT" and tok.text == "DateTime" and idx + 2 < n and cur[idx + 1].text == "." and cur[idx + 2].kind == "IDENT" and cur[idx + 2].text == "Now":
                if not (idx >= 2 and cur[idx - 1].text == "." and not (cur[idx - 2].kind == "IDENT" and cur[idx - 2].text == "System")):
                    smells["datetime_now"].append(SmellHit(rel, tok.line, "DateTime.Now"))

            elif tok.kind == "IDENT" and tok.text == "Thread" and idx + 3 < n and cur[idx + 1].text == "." and cur[idx + 2].kind == "IDENT" and cur[idx + 2].text == "Sleep" and cur[idx + 3].text == "(":
                smells["thread_sleep"].append(SmellHit(rel, tok.line, "Thread.Sleep"))

            elif not in_header_stmt and tok.kind == "PUNCT" and tok.text == "." and idx + 1 < n and cur[idx + 1].kind == "IDENT":
                member = cur[idx + 1].text
                if member == "Result" and (cur[idx + 2].text if idx + 2 < n else "") not in ("(", "<"):
                    smells["blocking_task"].append(SmellHit(rel, cur[idx + 1].line, ".Result/.Wait()", ".Result"))
                elif member == "Wait" and idx + 2 < n and cur[idx + 2].text == "(":
                    smells["blocking_task"].append(SmellHit(rel, cur[idx + 1].line, ".Result/.Wait()", ".Wait()"))

            elif tok.kind == "PUNCT" and tok.text == "[" and (idx == 0 or (cur[idx - 1].kind == "PUNCT" and cur[idx - 1].text in ("{", "}", ";"))):
                group_attrs: set[str] = set()
                g = idx
                while g < n and cur[g].kind == "PUNCT" and cur[g].text == "[" and g in match_close:
                    end_g = match_close[g]
                    inner = cur[g + 1 : end_g]
                    g = end_g + 1
                    if len(inner) >= 2 and inner[0].kind == "IDENT" and inner[0].text in ("assembly", "module") and inner[1].text == ":":
                        continue
                    p_depth, cur_parts = 0, []
                    for t_in in inner:
                        if t_in.kind == "PUNCT" and t_in.text == "(":
                            p_depth += 1
                        elif t_in.kind == "PUNCT" and t_in.text == ")":
                            p_depth = max(0, p_depth - 1)
                        elif p_depth == 0:
                            if t_in.kind == "PUNCT" and t_in.text == ",":
                                if cur_parts:
                                    group_attrs.add(cur_parts[-1].removesuffix("Attribute"))
                                    cur_parts = []
                            elif t_in.kind == "IDENT":
                                cur_parts.append(t_in.text)
                    if cur_parts:
                        group_attrs.add(cur_parts[-1].removesuffix("Attribute"))

                if group_attrs:
                    if "TestMethod" in group_attrs or "DataTestMethod" in group_attrs:
                        test_counts["MSTest"] += 1
                    elif "Fact" in group_attrs:
                        test_counts["xUnit"] += 1
                    elif "Theory" in group_attrs:
                        test_counts["NUnit" if ("NUnit" in project_test_fws and "xUnit" not in project_test_fws) else "xUnit"] += 1
                    elif "Test" in group_attrs:
                        test_counts["TUnit" if ("TUnit" in project_test_fws and "NUnit" not in project_test_fws) else "NUnit"] += 1
                    elif "TestCase" in group_attrs or "TestCaseSource" in group_attrs:
                        test_counts["NUnit"] += 1

    return branches, dict(test_counts)


# --- Orchestration ----------------------------------------------------------------


def _is_paid_package_covered(pkg_name: str, vendor: str, sources: list[NugetSource], mappings: dict[str, list[str]]) -> bool:
    pkg_low = pkg_name.lower()
    active_private = [
        s for s in sources
        if not s.is_nuget_org and s.display_location != "Adresse nicht lesbar" and (not s.is_local or s.local_exists)
    ]
    if not active_private:
        return False
    if mappings:
        return any(fnmatch.fnmatch(pkg_low, pat) for src in active_private for pat in mappings.get(src.key.lower(), []))
    return any(src.vendor_match in (vendor, None) for src in active_private)


def scan_inventory(root: Path, target_display: str | None = None) -> InventoryReport:
    root_abs = root.resolve()
    display = target_display if target_display is not None else root.as_posix()
    file_issues: list[FileIssue] = []
    all_files = walk_repo_files(root_abs, file_issues)

    files_by_rel: dict[str, Path] = {}
    files_by_rel_lower: dict[str, tuple[str, Path]] = {}
    build_props_by_dir: dict[Path, tuple[ET.Element, Path]] = {}
    pkg_props_by_dir: dict[Path, tuple[ET.Element, Path]] = {}
    csproj_paths: list[Path] = []
    gradle_paths: list[Path] = []

    for f in all_files:
        rel = rel_posix(f, root_abs)
        files_by_rel[rel] = f
        files_by_rel_lower.setdefault(rel.lower(), (rel, f))
        low = f.name.lower()
        if low in ("directory.build.props", "directory.packages.props"):
            txt, err = _read_text_with_reason(f)
            if txt is None:
                file_issues.append(FileIssue(rel, err or "Datei nicht lesbar"))
            elif (elem := _parse_xml_text(txt)) is None:
                file_issues.append(FileIssue(rel, "Ungültiges XML"))
            else:
                (build_props_by_dir if low == "directory.build.props" else pkg_props_by_dir)[f.parent] = (elem, f)
        elif f.suffix.lower() == ".csproj":
            csproj_paths.append(f)
        elif low in ("build.gradle", "build.gradle.kts"):
            gradle_paths.append(f)

    candidate_dir_set = {p.parent: p.parent for p in (*csproj_paths, *gradle_paths)}
    files_by_proj_dir: dict[Path, list[Path]] = defaultdict(list)
    for f in all_files:
        if (owner_dir := _nearest_in_parents(f.parent, root_abs, candidate_dir_set)) is not None:
            files_by_proj_dir[owner_dir].append(f)  # type: ignore[index]

    projects: list[ProjectInfo] = [
        _parse_csproj(p, root_abs, build_props_by_dir, pkg_props_by_dir, files_by_proj_dir[p.parent], files_by_rel, files_by_rel_lower, file_issues)
        for p in sorted(csproj_paths, key=lambda x: rel_posix(x, root_abs).lower())
    ]

    gradle_dir_lookup: dict[str, Path] = {}
    for g in gradle_paths:
        gradle_dir_lookup[rel_posix(g.parent, root_abs).lower()] = g
        gradle_dir_lookup[g.parent.name.lower()] = g
    for g in sorted(gradle_paths, key=lambda x: rel_posix(x, root_abs).lower()):
        if (proj := _parse_gradle_kotlin_project(g, root_abs, files_by_proj_dir[g.parent], gradle_dir_lookup, file_issues)) is not None:
            projects.append(proj)

    projects.sort(key=lambda p: p.path.lower())

    known_by_lower = {p.path.lower(): p.path for p in projects}
    edges = {p.path: [known_by_lower[r.lower()] for r in p.project_references if r.lower() in known_by_lower] for p in projects}
    cycles = find_cycles(edges)

    all_packages = [pkg for p in projects for pkg in p.packages]
    all_dlls = [dll for p in projects for dll in p.dll_references]
    missing_proj_refs = [m for p in projects for m in p.missing_project_references]

    pkg_versions_map: dict[str, dict[str, list[str]]] = defaultdict(lambda: defaultdict(list))
    canonical_pkg_name: dict[str, str] = {}
    for pkg in all_packages:
        low = pkg.name.lower()
        canonical_pkg_name.setdefault(low, pkg.name)
        if pkg.version != "(unbekannt)" and pkg.project not in pkg_versions_map[low][pkg.version]:
            pkg_versions_map[low][pkg.version].append(pkg.project)
    version_conflicts = {
        canonical_pkg_name[low]: {v: sorted(ps) for v, ps in sorted(ver_map.items())}
        for low, ver_map in sorted(pkg_versions_map.items())
        if len(ver_map) > 1
    }

    missing_dlls = [d for d in all_dlls if not d.exists]
    paid_packages = [p for p in all_packages if p.paid_vendor is not None]
    paid_dlls = [d for d in all_dlls if d.paid_vendor is not None]

    nuget_sources, nuget_mappings = parse_nuget_configs(all_files, root_abs, file_issues)
    paid_by_id: dict[str, tuple[str, str, set[str]]] = {}
    for pkg in paid_packages:
        assert pkg.paid_vendor is not None
        low = pkg.name.lower()
        if low not in paid_by_id:
            paid_by_id[low] = (pkg.name, pkg.paid_vendor, {pkg.project})
        else:
            paid_by_id[low][2].add(pkg.project)
    paid_without_source = [
        (pkg_name, vendor, sorted(projs))
        for _, (pkg_name, vendor, projs) in sorted(paid_by_id.items())
        if not _is_paid_package_covered(pkg_name, vendor, nuget_sources, nuget_mappings)
    ]

    proj_by_dir: dict[Path, ProjectInfo] = {root_abs / Path(p.path).parent: p for p in projects}
    sql_hits: list[SqlHit] = []
    conn_hits: list[ConnectionStringHit] = []
    smells: dict[str, list[SmellHit]] = {"async_void": [], "empty_catch": [], "datetime_now": [], "thread_sleep": [], "blocking_task": []}
    file_metrics: list[FileMetric] = []
    test_files_by_proj: dict[str, set[str]] = defaultdict(set)
    test_count_by_proj: dict[str, int] = defaultdict(int)
    test_fws_by_proj: dict[str, set[str]] = defaultdict(set)
    scanned_code_files = skipped_generated_files = 0

    for f in all_files:
        rel, suffix, name_low = rel_posix(f, root_abs), f.suffix.lower(), f.name.lower()
        try:
            if suffix in (".json", ".config") or name_low == ".env" or name_low.startswith(".env."):
                conn_hits.extend(scan_config_connection_strings(f, rel, file_issues))
                continue
            if suffix not in (".cs", ".razor", ".xaml", ".kt"):
                continue

            text, err = _read_text_with_reason(f)
            if text is None:
                file_issues.append(FileIssue(rel, err or "Datei nicht lesbar"))
                continue

            line_count = len(text.splitlines())
            owner: ProjectInfo | None = _nearest_in_parents(f.parent, root_abs, proj_by_dir)  # type: ignore[assignment]
            owner_key = owner.path if owner else "(ohne Projekt)"
            owner_fws = owner.test_frameworks if owner else []

            if suffix == ".xaml":
                if _parse_xml_text(text) is None:
                    file_issues.append(FileIssue(rel, "Ungültiges XML"))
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
                branches, counts = analyze_tokens(tokenize_csharp(text), rel, lang="cs", project_test_fws=owner_fws, sql_hits=sql_hits, conn_hits=conn_hits, smells=smells)
                for fw, cnt in counts.items():
                    f_test_counts[fw] += cnt
            elif suffix == ".razor":
                for blk_line, blk_src in extract_razor_code_blocks(text, rel, file_issues):
                    b_cnt, counts = analyze_tokens(tokenize_csharp(blk_src, start_line=blk_line), rel, lang="cs", project_test_fws=owner_fws, sql_hits=sql_hits, conn_hits=conn_hits, smells=smells)
                    branches += b_cnt
                    for fw, cnt in counts.items():
                        f_test_counts[fw] += cnt
            elif suffix == ".kt":
                branches, counts = analyze_tokens(tokenize_kotlin(text), rel, lang="kt", project_test_fws=owner_fws, sql_hits=sql_hits, conn_hits=conn_hits, smells=smells)
                for fw, cnt in counts.items():
                    f_test_counts[fw] += cnt

            file_metrics.append(FileMetric(rel, line_count, branches))
            if f_test_counts:
                test_files_by_proj[owner_key].add(rel)
                for fw, cnt in f_test_counts.items():
                    test_count_by_proj[owner_key] += cnt
                    test_fws_by_proj[owner_key].add(fw)
        except Exception as exc:  # Defensive per-file isolation so one broken file never aborts the scan.
            file_issues.append(FileIssue(rel, f"Auswertung fehlgeschlagen ({type(exc).__name__})"))

    proj_by_path = {p.path: p for p in projects}
    test_summaries: list[TestProjectSummary] = []
    for key in sorted({p.path for p in projects if p.kind == "Test"} | set(test_count_by_proj)):
        fws = set(test_fws_by_proj.get(key, set()))
        if key in proj_by_path:
            fws.update(proj_by_path[key].test_frameworks)
        fws = {fw for fw in fws if fw not in TEST_PLUMBING_MARKERS} or fws
        test_summaries.append(TestProjectSummary(key, sorted(fws) or ["unbekannt"], len(test_files_by_proj.get(key, set())), test_count_by_proj.get(key, 0)))

    seen_issues: set[tuple[str, str]] = set()
    unique_issues = [
        item for item in sorted(file_issues, key=lambda x: (x.file.lower(), x.reason))
        if (pair := (item.file, item.reason)) not in seen_issues and not seen_issues.add(pair)
    ]

    return InventoryReport(
        target_display=display, support_source=SUPPORT_SOURCE, support_date=SUPPORT_DATE,
        projects=projects, cycles=cycles, packages=all_packages, version_conflicts=version_conflicts,
        dll_references=all_dlls, missing_dlls=missing_dlls, paid_packages=paid_packages, paid_dlls=paid_dlls,
        nuget_sources=nuget_sources, missing_project_refs=missing_proj_refs, paid_without_nuget_source=paid_without_source,
        sql_hits=sql_hits, connection_strings=conn_hits,
        largest_files=sorted(file_metrics, key=lambda m: (-m.lines, m.file))[:10],
        most_branching_files=[m for m in sorted(file_metrics, key=lambda m: (-m.branches, -m.lines, m.file)) if m.branches > 0][:10],
        smells=smells, test_projects=test_summaries, total_tests=sum(t.test_count for t in test_summaries),
        scanned_code_files=scanned_code_files, skipped_generated_files=skipped_generated_files, file_issues=unique_issues,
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
        "", "## 1. Projekte", "",
    ]

    if not report.projects:
        lines.append("Keine Projektdateien (`.csproj`, `build.gradle`, `build.gradle.kts`) gefunden.")
    else:
        lines.extend(["| Projekt | Art | Zielframework | Ende des Supports | Verweise |", "| --- | --- | --- | --- | --- |"])
        for p in report.projects:
            tfms = ", ".join(p.target_frameworks) if p.target_frameworks else "(unbekannt)"
            sup = "; ".join(p.support_notes) if p.support_notes else "unbekannt"
            refs = ", ".join(f"`{r}`" for r in p.project_references) if p.project_references else "—"
            lines.append(f"| `{p.path}` | {p.kind} | `{tfms}` | {sup} | {refs} |")

    lines.append("")
    if report.cycles:
        lines.extend(["### Verweis-Kreise", "", *("- " + " -> ".join(f"`{n}`" for n in cyc) for cyc in report.cycles)])
    else:
        lines.append("Verweis-Kreise: keine gefunden.")
    lines.extend(["", "## 2. Pakete und DLL-Verweise", ""])

    if report.packages:
        lines.extend(["| Paket | Version | Projekt | Herkunft | Bezahlt |", "| --- | --- | --- | --- | --- |"])
        for pkg in sorted(report.packages, key=lambda x: (x.name.lower(), x.project.lower(), x.version)):
            lines.append(f"| `{pkg.name}` | `{pkg.version}` | `{pkg.project}` | {pkg.source} | {pkg.paid_vendor or '—'} |")
    else:
        lines.append("Keine Paketverweise gefunden.")

    lines.extend(["", "### Verschiedene Versionen desselben Pakets", ""])
    if report.version_conflicts:
        for pkg_name, ver_map in report.version_conflicts.items():
            detail = "; ".join(f"`{ver}` ({', '.join(f'`{p}`' for p in projs)})" for ver, projs in ver_map.items())
            lines.append(f"- `{pkg_name}`: {detail}")
    else:
        lines.append("Keine Versionskonflikte gefunden.")

    lines.extend(["", "### DLL-Verweise mit HintPath", ""])
    if report.dll_references:
        lines.extend(["| DLL | Projekt | HintPath | Status | Bezahlt |", "| --- | --- | --- | --- | --- |"])
        for d in report.dll_references:
            lines.append(f"| `{d.name}` | `{d.project}` | `{d.hint_path}` | {'vorhanden' if d.exists else '**fehlt**'} | {d.paid_vendor or '—'} |")
    else:
        lines.append("Keine DLL-Verweise mit `HintPath` gefunden.")

    lines.extend(["", "### Pakete & DLLs mit bezahlter Lizenz", ""])
    if report.paid_packages or report.paid_dlls:
        for pkg in sorted(report.paid_packages, key=lambda x: (x.paid_vendor or "", x.name.lower(), x.project.lower())):
            lines.append(f"- **{pkg.paid_vendor}**: `{pkg.name}` `{pkg.version}` in `{pkg.project}` ({pkg.source})")
        for d in report.paid_dlls:
            lines.append(f"- **{d.paid_vendor}** (DLL): `{d.name}` in `{d.project}` (`{d.hint_path}`, {'vorhanden' if d.exists else 'fehlt'})")
    else:
        lines.append("Keine bekannten kommerziellen Pakete oder DLLs gefunden.")

    lines.extend(["", "## 3. Warum es vermutlich nicht kompiliert", "", "Statische Einschätzung ohne Build — jeder Punkt ist ein **vermutlicher** Blocker in Prioritätsreihenfolge:", ""])
    blocker_num = 0
    if report.missing_dlls:
        blocker_num += 1
        lines.extend([f"{blocker_num}. **Vermutlich fehlende DLLs ({len(report.missing_dlls)}):**", *(f"   - `{d.project}` -> `{d.name}` (`{d.hint_path}` fehlt)" for d in report.missing_dlls)])
    if report.missing_project_refs:
        blocker_num += 1
        lines.extend([f"{blocker_num}. **Vermutlich fehlende Projekte ({len(report.missing_project_refs)}):**", *(f"   - `{m.project}` -> `{m.include}` (erwartet unter `{m.expected_rel_path}`)" for m in report.missing_project_refs)])
    if report.paid_without_nuget_source:
        blocker_num += 1
        if report.nuget_sources:
            src_summary = ", ".join(f"`{s.key}` (`{s.display_location}`{', Ordner fehlt' if s.is_local and not s.local_exists else ''})" for s in report.nuget_sources)
            note = f"Gefundene Quellen in `nuget.config`: {src_summary}."
        else:
            note = "Keine `nuget.config` im Bestand gefunden."
        lines.append(f"{blocker_num}. **Vermutlich fehlende Paketquelle für bezahlte Pakete ({len(report.paid_without_nuget_source)}):** {note}")
        lines.extend(f"   - `{pkg}` ({vendor}) in {', '.join(f'`{p}`' for p in projs)}" for pkg, vendor, projs in report.paid_without_nuget_source)
    if report.cycles:
        blocker_num += 1
        lines.extend([f"{blocker_num}. **Vermutlich zirkuläre Projektverweise ({len(report.cycles)}):**", *("   - " + " -> ".join(f"`{n}`" for n in cyc) for cyc in report.cycles)])
    if blocker_num == 0:
        lines.append("Keine offensichtlichen statischen Compile-Blocker gefunden (vermutlich baubar, sofern SDK und Netz passen).")

    lines.extend(["", "## 4. SQL im Code und Verbindungszeichenfolgen", ""])
    if report.sql_hits:
        lines.extend(["| Fundstelle | Art | Tabellen | Zusammensetzung |", "| --- | --- | --- | --- |"])
        for hit in report.sql_hits:
            tbls = ", ".join(f"`{t}`" for t in hit.tables) if hit.tables else "(unbekannt)"
            lines.append(f"| `{hit.file}:{hit.line}` | {hit.kind} | {tbls} | {f'**{hit.composition}**' if hit.is_dangerous else hit.composition} |")
    else:
        lines.append("Kein SQL im Code gefunden.")

    lines.extend(["", "### Verbindungszeichenfolgen (nur Ort, kein Inhalt)", ""])
    if report.connection_strings:
        lines.extend(["| Ort | Quelle | Schlüssel |", "| --- | --- | --- |", *(f"| `{cs.file}:{cs.line}` | {cs.source} | {f'`{cs.key_name}`' if cs.key_name else '—'} |" for cs in report.connection_strings)])
    else:
        lines.append("Keine Verbindungszeichenfolgen gefunden.")

    lines.extend(["", "## 5. Größte Dateien, Verzweigungen und Risiken", "", "### Größte Dateien", ""])
    if report.largest_files:
        lines.extend(["| Datei | Zeilen | Verzweigungen |", "| --- | ---: | ---: |", *(f"| `{fm.file}` | {fm.lines} | {fm.branches} |" for fm in report.largest_files)])
    else:
        lines.append("Keine Code-Dateien gefunden.")

    lines.extend(["", "### Dateien mit den meisten Verzweigungen", ""])
    if report.most_branching_files:
        lines.extend(["| Datei | Verzweigungen | Zeilen |", "| --- | ---: | ---: |", *(f"| `{fm.file}` | {fm.branches} | {fm.lines} |" for fm in report.most_branching_files)])
    else:
        lines.append("Keine Verzweigungen gefunden.")

    lines.extend(["", "### Auffällige Muster", ""])
    for key, label in (("async_void", "`async void`"), ("empty_catch", "Leere `catch`-Blöcke"), ("datetime_now", "`DateTime.Now`"), ("thread_sleep", "`Thread.Sleep`"), ("blocking_task", "`.Result` / `.Wait()`")):
        hits = report.smells.get(key, [])
        lines.append(f"- **{label}** ({len(hits)}):")
        if not hits:
            lines.append("  - keine")
        else:
            lines.extend(f"  - `{h.file}:{h.line}`{f' ({h.detail})' if h.detail else ''}" for h in hits[:30])
            if len(hits) > 30:
                lines.append(f"  - … und {len(hits) - 30} weitere")

    lines.extend(["", "## 6. Tests", ""])
    if report.test_projects:
        lines.extend(["| Projekt | Framework | Test-Dateien | Tests |", "| --- | --- | ---: | ---: |", *(f"| `{tp.project}` | {', '.join(tp.frameworks)} | {tp.test_files} | {tp.test_count} |" for tp in report.test_projects), "", f"Gesamt: **{report.total_tests}** Tests in **{len(report.test_projects)}** Test-Projekten/Bereichen."])
    else:
        lines.append("Keine Tests gefunden (0 Tests).")

    if report.file_issues:
        lines.extend(["", "## 7. Nicht lesbare oder fehlerhafte Dateien", "", "| Datei | Grund |", "| --- | --- |", *(f"| `{item.file}` | {item.reason} |" for item in report.file_issues)])

    lines.append("")
    return "\n".join(lines)


def render_json(report: InventoryReport) -> str:
    payload = asdict(report)
    payload["paid_without_nuget_source"] = [{"package": pkg, "vendor": vendor, "projects": projs} for pkg, vendor, projs in report.paid_without_nuget_source]
    return json.dumps(payload, indent=2, ensure_ascii=False) + "\n"


# --- CLI --------------------------------------------------------------------------


def _path_is_inside(candidate: Path, parent: Path) -> bool:
    try:
        candidate.resolve().relative_to(parent.resolve())
        return True
    except (OSError, ValueError):
        return False


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Rein lesendes technisches Inventar eines alten .NET-/C#-/Kotlin-Bestands.")
    parser.add_argument("folder", type=Path, help="Zu prüfender Ordner (wird niemals verändert).")
    parser.add_argument("--out", type=Path, default=None, help="Ausgabedatei (darf nicht im geprüften Ordner liegen).")
    parser.add_argument("--json", action="store_true", help="Maschinenlesbares JSON statt Markdown ausgeben.")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")
    args = parse_args(argv)
    target: Path = args.folder
    if not _is_dir(target):
        print(f"inventar.py: Ordner nicht gefunden: {target}", file=sys.stderr)
        return 2
    if args.out is not None and _path_is_inside(args.out, target):
        print("inventar.py: --out darf nicht innerhalb des zu prüfenden Ordners liegen (strict read-only).", file=sys.stderr)
        return 2

    display = target.as_posix() if not target.is_absolute() else target.name
    report = scan_inventory(target, target_display=display)
    output = render_json(report) if args.json else render_markdown(report)
    if args.out is not None:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with open(_fs_path(args.out), "w", encoding="utf-8", errors="replace", newline="\n") as handle:
            handle.write(output)
    else:
        sys.stdout.write(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
