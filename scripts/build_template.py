#!/usr/bin/env python3
"""Generate and verify the `dotnet new bereich` template from the living WorkItem slice.

The WorkItem files under `src/`, `tests/`, and `sql/migrations/` are the single source of truth.
Running this script regenerates `templates/bereich/`. Running with `--check` exits 1 if the
generated template differs from what is currently on disk, or if the living exemplar contains
WorkItem-coupled code this generator cannot safely transform.

Python 3.11+, standard library only.
"""
from __future__ import annotations

import argparse
import difflib
import hashlib
import json
import os
import pathlib
import re
import sys

TEMPLATE_SHORT_NAME = "bereich"
MIGRATION_STAMP_TOKEN = "MIGRATION_STAMP"
SKIP_DIR_NAMES = frozenset({"bin", "obj", ".git", "TestResults"})
SKIP_RELATIVE_PREFIXES = (
    pathlib.PurePosixPath("src/Tabularasa.Client/Generated"),
)
SHARED_HOST_FILES = frozenset({
    pathlib.PurePosixPath("src/Tabularasa.Api/Program.cs"),
    pathlib.PurePosixPath("src/Tabularasa.Api/ApiRoutes.cs"),
})

WORK_ITEM_MENTION_RE = re.compile(r"work[_ -]?item", re.IGNORECASE)
API_ROUTE_WORK_ITEMS_RE = re.compile(
    r'public\s+const\s+string\s+WorkItems\s*=\s*"([^"]+)"\s*;'
)
SERVICE_REG_LINE_RE = re.compile(
    r"^(\s*)builder\.Services\.(Add(?:Singleton|Scoped|Transient)<[^;]+>\([^;]*\);)\s*$"
)
CREATE_TABLE_WORK_ITEMS_RE = re.compile(
    r"(CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:\"?work_items\"?)\s*\()(?P<body>.*?)(\)\s*;)",
    re.IGNORECASE | re.DOTALL,
)
ALTER_ADD_COL_RE = re.compile(
    r"^ALTER\s+TABLE\s+\"?work_items\"?\s+ADD\s+(?:COLUMN\s+)?(?P<col>.+?)\s*$",
    re.IGNORECASE | re.DOTALL,
)
CREATE_INDEX_WORK_ITEMS_RE = re.compile(
    r"^CREATE\s+(?:UNIQUE\s+)?INDEX\s+",
    re.IGNORECASE,
)
BARE_WORK_ITEMS_SQL_RE = re.compile(r'(?<![A-Za-z0-9_"])work_items(?![A-Za-z0-9_"])')
RAW_STRING_OPEN_RE = re.compile(r'(\$*)("{3,})')

EXPECTED_KIOTA_API_TEST_HASHES: dict[str, str] = {
    "AWorkItem_IsCreatedReadMovedAndDeleted": "4acfde69d4aef372",
    "WrongInput_ComesBackWithTheFieldThatIsWrong": "4c9ad157ababa100",
}

TRANSLATED_API_TEST_METHODS: dict[str, str] = {
    "AWorkItem_IsCreatedReadMovedAndDeleted": """\
    [TestMethod]
    public async Task AWorkItem_IsCreatedReadMovedAndDeleted()
    {
        using var http = _api.CreateClient();

        using var createResponse = await http.PostAsJsonAsync(
            "/api/work-items", new CreateWorkItemRequest("US-1", "Erfassen"), s_json, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<WorkItemDto>(s_json, TestContext.CancellationToken);
        Assert.AreEqual(("US-1", WorkItemStatusDto.Open, 1), (created!.Code, created.Status, created.Version));

        using var moveResponse = await http.PutAsJsonAsync(
            $"/api/work-items/{created.Id}/status",
            new ChangeWorkItemStatusRequest(WorkItemStatusDto.Done, 1),
            s_json,
            TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, moveResponse.StatusCode);
        var moved = await moveResponse.Content.ReadFromJsonAsync<WorkItemDto>(s_json, TestContext.CancellationToken);
        Assert.AreEqual((WorkItemStatusDto.Done, 2), (moved!.Status, moved.Version));

        var page = await http.GetFromJsonAsync<WorkItemPageDto>(
            "/api/work-items?text=erfass", s_json, TestContext.CancellationToken);
        Assert.AreEqual(1L, page!.TotalCount);
        Assert.AreEqual(created.Id, Assert.ContainsSingle(page.Items).Id);

        using var deleteResponse = await http.DeleteAsync(
            $"/api/work-items/{created.Id}", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        using var getResponse = await http.GetAsync(
            $"/api/work-items/{created.Id}", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, getResponse.StatusCode);
    }""",
    "WrongInput_ComesBackWithTheFieldThatIsWrong": """\
    [TestMethod]
    public async Task WrongInput_ComesBackWithTheFieldThatIsWrong()
    {
        using var http = _api.CreateClient();

        using var response = await http.PostAsJsonAsync(
            "/api/work-items", new CreateWorkItemRequest(" ", "x"), s_json, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(s_json, TestContext.CancellationToken);
        Assert.Contains("Code", error!.Errors.Keys);
    }""",
}


class TemplateBuildError(RuntimeError):
    """Raised when the living WorkItem slice cannot be converted cleanly without guessing."""


def normalize_newlines(text: str) -> str:
    return text.replace("\r\n", "\n").replace("\r", "\n")


def read_text_lf(path: pathlib.Path) -> str:
    return normalize_newlines(path.read_text(encoding="utf-8"))


def to_posix(rel: pathlib.Path) -> pathlib.PurePosixPath:
    return pathlib.PurePosixPath(rel.as_posix())


def iter_cs_files(repo: pathlib.Path, top_dir: str) -> list[tuple[pathlib.PurePosixPath, pathlib.Path]]:
    base = repo / top_dir
    if not base.is_dir():
        return []
    found: list[tuple[pathlib.PurePosixPath, pathlib.Path]] = []
    for root_str, dirnames, filenames in os.walk(base):
        dirnames[:] = sorted(d for d in dirnames if d not in SKIP_DIR_NAMES)
        root_path = pathlib.Path(root_str)
        for filename in sorted(filenames):
            if not filename.endswith(".cs"):
                continue
            full = root_path / filename
            rel = to_posix(full.relative_to(repo))
            if any(rel.is_relative_to(prefix) for prefix in SKIP_RELATIVE_PREFIXES):
                continue
            found.append((rel, full))
    return found


def normalize_work_item_prose(text: str) -> str:
    text = re.sub(r"\b[Ww]ork items\b", "WorkItems", text)
    text = re.sub(r"\b[Ww]ork item\b", "WorkItem", text)
    return text


def quote_work_items_in_csharp_strings(source: str) -> str:
    """ANSI-quote bare `work_items` inside C# string literals so SQL keywords like `order` work."""
    out: list[str] = []
    i = 0
    n = len(source)
    while i < n:
        # Line comment
        if source.startswith("//", i):
            end = source.find("\n", i)
            if end == -1:
                out.append(source[i:])
                break
            out.append(source[i : end + 1])
            i = end + 1
            continue

        # Block comment
        if source.startswith("/*", i):
            end = source.find("*/", i + 2)
            if end == -1:
                raise TemplateBuildError("Unterminated block comment while quoting SQL strings.")
            out.append(source[i : end + 2])
            i = end + 2
            continue

        # Char literal: '...'
        if source[i] == "'":
            j = i + 1
            while j < n:
                if source[j] == "\\" and j + 1 < n:
                    j += 2
                    continue
                if source[j] == "'":
                    j += 1
                    break
                j += 1
            out.append(source[i:j])
            i = j
            continue

        # Raw string literal: $*"""..."""
        raw_match = RAW_STRING_OPEN_RE.match(source, i)
        if raw_match:
            prefix = raw_match.group(1)
            quotes = raw_match.group(2)
            start_body = raw_match.end()
            close_pos = source.find(quotes, start_body)
            if close_pos == -1:
                raise TemplateBuildError("Unterminated raw string literal while quoting SQL strings.")
            body = source[start_body:close_pos]
            body = BARE_WORK_ITEMS_SQL_RE.sub('"work_items"', body)
            out.append(prefix + quotes + body + quotes)
            i = close_pos + len(quotes)
            continue

        # Verbatim string literal: @"...", $@"...", @$"..."
        verbatim_prefix = None
        for cand in ('$@"', '@$"', '@"'):
            if source.startswith(cand, i):
                verbatim_prefix = cand
                break
        if verbatim_prefix is not None:
            j = i + len(verbatim_prefix)
            chars: list[str] = []
            while j < n:
                if source[j] == '"':
                    if j + 1 < n and source[j + 1] == '"':
                        chars.append('""')
                        j += 2
                        continue
                    break
                chars.append(source[j])
                j += 1
            if j >= n:
                raise TemplateBuildError("Unterminated verbatim string literal while quoting SQL strings.")
            body = "".join(chars)
            body = re.sub(
                r'(?<![A-Za-z0-9_"])work_items(?![A-Za-z0-9_"])',
                '""work_items""',
                body,
            )
            out.append(verbatim_prefix + body + '"')
            i = j + 1
            continue

        # Regular or interpolated string literal: "..." or $"..."
        if source[i] == '"' or source.startswith('$"', i):
            prefix = '$"' if source.startswith('$"', i) else '"'
            j = i + len(prefix)
            chars = []
            while j < n:
                ch = source[j]
                if ch == "\\" and j + 1 < n:
                    chars.append(source[j : j + 2])
                    j += 2
                    continue
                if ch == '"':
                    break
                chars.append(ch)
                j += 1
            if j >= n:
                raise TemplateBuildError("Unterminated string literal while quoting SQL strings.")
            body = "".join(chars)
            body = re.sub(
                r'(?<![A-Za-z0-9_"\\])work_items(?![A-Za-z0-9_"\\])',
                r'\\"work_items\\"',
                body,
            )
            out.append(prefix + body + '"')
            i = j + 1
            continue

        out.append(source[i])
        i += 1

    return "".join(out)


def split_sql_statements(sql: str) -> list[str]:
    """Split SQL text into semicolon-delimited statements while ignoring comments and strings."""
    statements: list[str] = []
    buf: list[str] = []
    i = 0
    n = len(sql)
    in_single = False
    while i < n:
        ch = sql[i]
        if in_single:
            buf.append(ch)
            if ch == "'":
                if i + 1 < n and sql[i + 1] == "'":
                    buf.append("'")
                    i += 2
                    continue
                in_single = False
            i += 1
            continue

        if sql.startswith("--", i):
            end = sql.find("\n", i)
            if end == -1:
                break
            i = end + 1
            continue

        if ch == "'":
            in_single = True
            buf.append(ch)
            i += 1
            continue

        if ch == ";":
            stmt = "".join(buf).strip()
            if stmt:
                statements.append(stmt)
            buf = []
            i += 1
            continue

        buf.append(ch)
        i += 1

    tail = "".join(buf).strip()
    if tail:
        statements.append(tail)
    return statements


def build_migration_sql(repo: pathlib.Path) -> str:
    migrations_dir = repo / "sql" / "migrations"
    if not migrations_dir.is_dir():
        raise TemplateBuildError(f"Migrations directory not found: {migrations_dir}")

    sql_files = sorted(migrations_dir.glob("*.sql"), key=lambda p: p.name.casefold())
    work_item_files = [p for p in sql_files if WORK_ITEM_MENTION_RE.search(read_text_lf(p))]
    if not work_item_files:
        raise TemplateBuildError("No SQL migration referencing work_items found under sql/migrations/.")

    create_stmt: str | None = None
    added_columns: list[str] = []
    extra_statements: list[str] = []

    for sql_file in work_item_files:
        content = read_text_lf(sql_file)
        for stmt in split_sql_statements(content):
            if not WORK_ITEM_MENTION_RE.search(stmt):
                continue

            if CREATE_TABLE_WORK_ITEMS_RE.match(stmt + ";"):
                if create_stmt is not None:
                    raise TemplateBuildError(
                        f"Multiple CREATE TABLE work_items statements found (second in {sql_file.name})."
                    )
                create_stmt = stmt + ";"
                continue

            alter_match = ALTER_ADD_COL_RE.match(stmt)
            if alter_match:
                added_columns.append(alter_match.group("col").strip())
                continue

            if CREATE_INDEX_WORK_ITEMS_RE.match(stmt):
                extra_statements.append(stmt + ";")
                continue

            raise TemplateBuildError(
                f"Unsupported work_items migration statement in {sql_file.name}: {stmt!r}"
            )

    if create_stmt is None:
        raise TemplateBuildError("No CREATE TABLE work_items statement found in sql/migrations/.")

    create_match = CREATE_TABLE_WORK_ITEMS_RE.match(create_stmt)
    assert create_match is not None
    head, body, tail = create_match.group(1), create_match.group("body"), create_match.group(3)

    if added_columns:
        lines = [line.rstrip() for line in body.strip("\n").splitlines() if line.strip()]
        if not lines:
            raise TemplateBuildError("CREATE TABLE work_items body is empty.")
        indent_match = re.match(r"^(\s*)", lines[0])
        indent = indent_match.group(1) if indent_match else "    "
        if not lines[-1].rstrip().endswith(","):
            lines[-1] = lines[-1].rstrip() + ","
        for idx, col_def in enumerate(added_columns):
            suffix = "," if idx < len(added_columns) - 1 else ""
            lines.append(f"{indent}{col_def}{suffix}")
        body = "\n" + "\n".join(lines) + "\n"

    combined = [head + body + tail, *extra_statements]
    quoted = [BARE_WORK_ITEMS_SQL_RE.sub('"work_items"', stmt) for stmt in combined]
    return "\n\n".join(quoted) + "\n"


def resolve_work_items_route(repo: pathlib.Path) -> str:
    routes_path = repo / "src" / "Tabularasa.Api" / "ApiRoutes.cs"
    if not routes_path.is_file():
        raise TemplateBuildError(f"Expected route table at {routes_path}")
    text = read_text_lf(routes_path)
    match = API_ROUTE_WORK_ITEMS_RE.search(text)
    if not match:
        raise TemplateBuildError("Could not find `public const string WorkItems = \"...\";` in ApiRoutes.cs.")
    route = match.group(1)
    if "work-items" not in route:
        raise TemplateBuildError(
            f"ApiRoutes.WorkItems ({route!r}) does not contain 'work-items' placeholder for templating."
        )
    return route


def build_registration_file(repo: pathlib.Path) -> str:
    program_path = repo / "src" / "Tabularasa.Api" / "Program.cs"
    if not program_path.is_file():
        raise TemplateBuildError(f"Expected Program.cs at {program_path}")

    reg_calls: list[str] = []
    for lineno, line in enumerate(read_text_lf(program_path).splitlines(), start=1):
        stripped = line.strip()
        if stripped.startswith("//"):
            continue
        if not WORK_ITEM_MENTION_RE.search(line):
            continue
        match = SERVICE_REG_LINE_RE.match(line)
        if not match:
            raise TemplateBuildError(
                f"Unrecognized WorkItem line in src/Tabularasa.Api/Program.cs:{lineno}: {stripped!r}"
            )
        reg_calls.append(f"        services.{match.group(2)}")

    if not reg_calls:
        raise TemplateBuildError("No WorkItem service registrations found in src/Tabularasa.Api/Program.cs.")

    body = "\n".join(reg_calls)
    return (
        "using Tabularasa.Application;\n"
        "using Tabularasa.Data;\n"
        "using Tabularasa.Domain;\n"
        "\n"
        "namespace Tabularasa.Api;\n"
        "\n"
        "/// <summary>Registers the services of this area with dependency injection.</summary>\n"
        "internal static class WorkItemsRegistration\n"
        "{\n"
        "    public static IServiceCollection AddWorkItems(this IServiceCollection services)\n"
        "    {\n"
        f"{body}\n"
        "        return services;\n"
        "    }\n"
        "}\n"
    )


def find_matching_brace(text: str, open_index: int) -> int:
    depth = 0
    i = open_index
    n = len(text)
    while i < n:
        if text.startswith("//", i):
            nl = text.find("\n", i)
            i = n if nl == -1 else nl + 1
            continue
        if text.startswith("/*", i):
            end = text.find("*/", i + 2)
            if end == -1:
                raise TemplateBuildError("Unterminated block comment while parsing C# class.")
            i = end + 2
            continue
        raw_match = RAW_STRING_OPEN_RE.match(text, i)
        if raw_match:
            quotes = raw_match.group(2)
            end = text.find(quotes, raw_match.end())
            if end == -1:
                raise TemplateBuildError("Unterminated raw string while parsing C# class.")
            i = end + len(quotes)
            continue
        if text[i] == '"':
            i += 1
            while i < n:
                if text[i] == "\\" and i + 1 < n:
                    i += 2
                    continue
                if text[i] == '"':
                    i += 1
                    break
                i += 1
            continue
        if text[i] == "'":
            i += 1
            while i < n:
                if text[i] == "\\" and i + 1 < n:
                    i += 2
                    continue
                if text[i] == "'":
                    i += 1
                    break
                i += 1
            continue
        if text[i] == "{":
            depth += 1
        elif text[i] == "}":
            depth -= 1
            if depth == 0:
                return i
        i += 1
    raise TemplateBuildError("Unbalanced braces while parsing C# method block.")


def extract_test_methods(source: str) -> list[tuple[int, int, str, str]]:
    """Return `(start, end, method_name, block_text)` for each `[TestMethod]` method."""
    results: list[tuple[int, int, str, str]] = []
    attr_re = re.compile(r"^[ \t]*\[TestMethod(?:\([^\]]*\))?\][ \t]*$", re.MULTILINE)
    sig_re = re.compile(r"public\s+(?:async\s+)?(?:Task(?:<[^>]+>)?|void)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(")

    for match in attr_re.finditer(source):
        start = match.start()
        # Include any stacked attributes or XML doc comments immediately above [TestMethod].
        while start > 0:
            prev_nl = source.rfind("\n", 0, start - 1)
            prev_line_start = 0 if prev_nl == -1 else prev_nl + 1
            prev_line = source[prev_line_start : start - 1].strip()
            if prev_line.startswith("[") or prev_line.startswith("///"):
                start = prev_line_start
                continue
            break

        sig_match = sig_re.search(source, match.end())
        if not sig_match:
            raise TemplateBuildError(f"Could not find method signature after [TestMethod] at offset {start}.")
        method_name = sig_match.group(1)
        brace_open = source.find("{", sig_match.end())
        if brace_open == -1:
            raise TemplateBuildError(f"Test method {method_name} has no body block.")
        brace_close = find_matching_brace(source, brace_open)
        end = brace_close + 1
        if end < len(source) and source[end] == "\n":
            end += 1
        results.append((start, end, method_name, source[start:end]))
    return results


def transform_repository_tests(source: str) -> str:
    """Drop shared SqlMigrationRunner/Seed tests so each generated slice tests its own repository."""
    methods = extract_test_methods(source)
    if not methods:
        raise TemplateBuildError("WorkItemRepositoryTests.cs contains no [TestMethod] methods.")

    out_parts: list[str] = []
    cursor = 0
    kept = 0
    for start, end, name, _ in methods:
        if name.startswith("MigrationRunner") or name.startswith("Seed"):
            out_parts.append(source[cursor:start])
            # Swallow extra blank line left behind by removed method.
            cursor = end + 1 if end < len(source) and source[end] == "\n" else end
            continue
        out_parts.append(source[cursor:end])
        cursor = end
        kept += 1

    out_parts.append(source[cursor:])
    if kept == 0:
        raise TemplateBuildError("No repository [TestMethod] methods left in WorkItemRepositoryTests.cs.")

    result = "".join(out_parts)
    result = re.sub(r"\n{3,}", "\n\n", result)
    if "001_init.sql" in result or "ApplySeedScriptsAsync" in result:
        raise TemplateBuildError(
            "WorkItemRepositoryTests.cs still references 001_init.sql or ApplySeedScriptsAsync after filtering."
        )
    return result


def short_sha256(text: str) -> str:
    return hashlib.sha256(text.strip().encode("utf-8")).hexdigest()[:16]


def transform_api_tests(source: str) -> str:
    """Replace Kiota client calls with HttpClient + Contracts so new slices compile before Kiota runs."""
    if "CreateApiClient" not in source and "Tabularasa.Client" not in source:
        return source

    methods = extract_test_methods(source)
    if not methods:
        raise TemplateBuildError("WorkItemsApiTests.cs contains no [TestMethod] methods.")

    translated_blocks: list[str] = []
    for _, _, name, block in methods:
        uses_kiota = "CreateApiClient" in block or "ProblemDetails" in block
        if not uses_kiota:
            translated_blocks.append(block.rstrip("\n"))
            continue

        expected_hash = EXPECTED_KIOTA_API_TEST_HASHES.get(name)
        if expected_hash is None:
            raise TemplateBuildError(
                f"WorkItemsApiTests.cs has an unknown Kiota test method {name!r}; "
                "update scripts/build_template.py so it is not dropped or left stale."
            )
        actual_hash = short_sha256(block)
        if actual_hash != expected_hash:
            raise TemplateBuildError(
                f"WorkItemsApiTests.cs changed Kiota test method {name!r} "
                f"(expected {expected_hash}, got {actual_hash}); "
                "update TRANSLATED_API_TEST_METHODS in scripts/build_template.py."
            )
        translated_blocks.append(TRANSLATED_API_TEST_METHODS[name])

    joined_methods = "\n\n".join(translated_blocks)
    return (
        "using System.Net;\n"
        "using System.Net.Http.Json;\n"
        "using System.Text.Json;\n"
        "using System.Text.Json.Serialization;\n"
        "using Microsoft.AspNetCore.Mvc;\n"
        "using Tabularasa.Contracts;\n"
        "\n"
        "namespace Tabularasa.Api.Tests;\n"
        "\n"
        "/// <summary>Through HTTP, controller, service and SQL, and back.</summary>\n"
        "[TestClass]\n"
        "public sealed class WorkItemsApiTests : IDisposable\n"
        "{\n"
        "    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)\n"
        "    {\n"
        "        Converters = { new JsonStringEnumConverter() },\n"
        "    };\n"
        "\n"
        "    private readonly ApiFixture _api = new();\n"
        "\n"
        "    public TestContext TestContext { get; set; } = null!;\n"
        "\n"
        "    public void Dispose() => _api.Dispose();\n"
        "\n"
        f"{joined_methods}\n"
        "}\n"
    )


def build_template_json() -> str:
    config = {
        "$schema": "https://json.schemastore.org/template",
        "author": "tabularasa",
        "classifications": ["Web", "API", "Slice"],
        "identity": "Tabularasa.Bereich",
        "name": "Tabularasa Fachbereich",
        "shortName": TEMPLATE_SHORT_NAME,
        "description": (
            "Legt einen vollstaendigen Fachbereich an "
            "(Contracts, Domain, Application, Data, Migration, Api, Tests)."
        ),
        "tags": {
            "language": "C#",
            "type": "item",
        },
        "sourceName": "WorkItem",
        "preferNameDirectory": False,
        "forms": {
            "kebab": {
                "identifier": "kebabCase",
            },
            "dashToUnderscore": {
                "identifier": "replace",
                "pattern": "-",
                "replacement": "_",
            },
            "snake": {
                "identifier": "chain",
                "steps": ["kebab", "dashToUnderscore"],
            },
            "camel": {
                "identifier": "firstLowerCaseInvariant",
            },
        },
        "symbols": {
            "plural": {
                "type": "parameter",
                "datatype": "string",
                "isRequired": True,
                "description": "Plural in ASCII-PascalCase ohne Umlaute (z. B. Kunden, WartungsVertraege).",
                "replaces": "WorkItems",
                "fileRename": "WorkItems",
            },
            "pluralCamel": {
                "type": "derived",
                "valueSource": "plural",
                "valueTransform": "camel",
                "replaces": "workItems",
            },
            "singularCamel": {
                "type": "derived",
                "valueSource": "name",
                "valueTransform": "camel",
                "replaces": "workItem",
            },
            "pluralSnake": {
                "type": "derived",
                "valueSource": "plural",
                "valueTransform": "snake",
                "replaces": "work_items",
                "fileRename": "work_items",
            },
            "singularSnake": {
                "type": "derived",
                "valueSource": "name",
                "valueTransform": "snake",
                "replaces": "work_item",
            },
            "pluralKebab": {
                "type": "derived",
                "valueSource": "plural",
                "valueTransform": "kebab",
                "replaces": "work-items",
            },
            "singularKebab": {
                "type": "derived",
                "valueSource": "name",
                "valueTransform": "kebab",
                "replaces": "work-item",
            },
            "migrationStamp": {
                "type": "generated",
                "generator": "now",
                "replaces": MIGRATION_STAMP_TOKEN,
                "fileRename": MIGRATION_STAMP_TOKEN,
                "parameters": {
                    "format": "yyyyMMddHHmmss",
                    "utc": True,
                },
            },
            "singularValid": {
                "type": "generated",
                "generator": "regexMatch",
                "datatype": "bool",
                "parameters": {
                    "source": "name",
                    "pattern": "^[A-Z][A-Za-z0-9]*$",
                },
            },
            "pluralValid": {
                "type": "generated",
                "generator": "regexMatch",
                "datatype": "bool",
                "parameters": {
                    "source": "plural",
                    "pattern": "^[A-Z][A-Za-z0-9]*$",
                },
            },
            "bothValid": {
                "type": "computed",
                "value": "(singularValid && pluralValid)",
            },
        },
        "sources": [
            {
                "modifiers": [
                    {
                        "condition": "(!bothValid)",
                        "exclude": ["**/*"],
                    }
                ]
            }
        ],
        "postActions": [
            {
                "condition": "(bothValid)",
                "actionId": "AC1156F7-BB77-4DB8-B28F-24EEBCCA1E5C",
                "description": "Bereich in src/Tabularasa.Api/Program.cs registrieren",
                "applyFileRenamesToArgs": ["executable"],
                "args": {
                    "executable": "builder.Services.AddWorkItems();",
                    "args": "",
                },
                "manualInstructions": [
                    {
                        "text": (
                            "Fuege die Zeile unter 'Actual command' bei den "
                            "Service-Registrierungen in src/Tabularasa.Api/Program.cs ein."
                        )
                    }
                ],
                "continueOnError": True,
            },
            {
                "condition": "(!bothValid)",
                "actionId": "00000000-0000-0000-0000-000000000001",
                "description": "Ungueltiger Bereichsname (--name oder --plural).",
                "manualInstructions": [
                    {
                        "text": (
                            "Verwende ASCII-PascalCase ohne Umlaute oder Sonderzeichen "
                            "(ae/oe/ue/ss statt ä/ö/ü/ß, erster Buchstabe gross — "
                            "z. B. --name WartungsVertrag --plural WartungsVertraege)."
                        )
                    }
                ],
                "continueOnError": False,
            },
        ],
    }
    return json.dumps(config, indent=2, ensure_ascii=False) + "\n"


def generate_template_files(repo: pathlib.Path) -> dict[pathlib.PurePosixPath, str]:
    """Derive every template file from the living WorkItem slice in `repo`."""
    files: dict[pathlib.PurePosixPath, str] = {}
    slice_files: list[tuple[pathlib.PurePosixPath, pathlib.Path]] = []

    for top_dir in ("src", "tests"):
        for rel, full in iter_cs_files(repo, top_dir):
            content = read_text_lf(full)
            name_matches = "workitem" in rel.name.casefold()
            content_matches = bool(WORK_ITEM_MENTION_RE.search(content))

            if rel in SHARED_HOST_FILES:
                continue

            if name_matches:
                slice_files.append((rel, full))
            elif content_matches:
                first_hit = next(
                    (
                        (idx, line.strip())
                        for idx, line in enumerate(content.splitlines(), start=1)
                        if WORK_ITEM_MENTION_RE.search(line)
                    ),
                    (1, ""),
                )
                raise TemplateBuildError(
                    f"Unhandled WorkItem reference in non-slice file {rel}:{first_hit[0]}: {first_hit[1]!r}. "
                    "Rename the file to contain 'WorkItem' if it belongs to the slice, or teach "
                    "scripts/build_template.py how to handle it."
                )

    required_prefixes = (
        "src/Tabularasa.Contracts/",
        "src/Tabularasa.Domain/",
        "src/Tabularasa.Application/",
        "src/Tabularasa.Data/",
        "src/Tabularasa.Api/",
    )
    for prefix in required_prefixes:
        if not any(rel.as_posix().startswith(prefix) for rel, _ in slice_files):
            raise TemplateBuildError(f"Missing WorkItem slice file under {prefix}")

    work_items_route: str | None = None
    has_registration_file = False

    for rel, full in slice_files:
        content = read_text_lf(full)

        if "ApiRoutes.WorkItems" in content:
            if work_items_route is None:
                work_items_route = resolve_work_items_route(repo)
            content = content.replace("ApiRoutes.WorkItems", f'"{work_items_route}"')

        if rel.as_posix().startswith("src/Tabularasa.Data/"):
            content = quote_work_items_in_csharp_strings(content)

        if rel.as_posix().startswith("src/Tabularasa.Api/") and "AddWorkItems(" in content:
            has_registration_file = True

        if rel == pathlib.PurePosixPath("tests/Tabularasa.Data.Tests/WorkItemRepositoryTests.cs"):
            content = transform_repository_tests(content)

        if rel == pathlib.PurePosixPath("tests/Tabularasa.Api.Tests/WorkItemsApiTests.cs"):
            content = transform_api_tests(content)

        content = normalize_work_item_prose(content)
        files[rel] = content

    if has_registration_file:
        program_path = repo / "src" / "Tabularasa.Api" / "Program.cs"
        if program_path.is_file():
            for lineno, line in enumerate(read_text_lf(program_path).splitlines(), start=1):
                stripped = line.strip()
                if stripped.startswith("//") or not WORK_ITEM_MENTION_RE.search(line):
                    continue
                if stripped != "builder.Services.AddWorkItems();":
                    raise TemplateBuildError(
                        f"Loose WorkItem registration in src/Tabularasa.Api/Program.cs:{lineno}: {stripped!r}; "
                        "move it into WorkItemsRegistration.AddWorkItems()."
                    )
    else:
        reg_rel = pathlib.PurePosixPath("src/Tabularasa.Api/WorkItemsRegistration.cs")
        files[reg_rel] = build_registration_file(repo)

    migration_rel = pathlib.PurePosixPath(f"sql/migrations/{MIGRATION_STAMP_TOKEN}_work_items.sql")
    files[migration_rel] = build_migration_sql(repo)

    files[pathlib.PurePosixPath(".template.config/template.json")] = build_template_json()

    verify_generated_files(files)
    return files


def verify_generated_files(files: dict[pathlib.PurePosixPath, str]) -> None:
    """Fail loudly if any template file retains un-templated or broken references."""
    for rel, content in files.items():
        if rel.as_posix() == ".template.config/template.json":
            json.loads(content)
            continue

        if "ApiRoutes.WorkItems" in content:
            raise TemplateBuildError(f"Unresolved ApiRoutes.WorkItems in {rel}")
        if "CreateApiClient" in content or "Tabularasa.Client" in content:
            raise TemplateBuildError(f"Kiota client reference left in {rel}")
        if re.search(r"\b[Ww]ork items?\b", content):
            raise TemplateBuildError(f"Leftover English prose 'work item(s)' in {rel}")
        if rel.suffix == ".sql" and BARE_WORK_ITEMS_SQL_RE.search(content):
            raise TemplateBuildError(f"Unquoted SQL table 'work_items' in {rel}")


def read_existing_tree(output_dir: pathlib.Path) -> dict[pathlib.PurePosixPath, str]:
    if not output_dir.is_dir():
        return {}
    existing: dict[pathlib.PurePosixPath, str] = {}
    for root_str, dirnames, filenames in os.walk(output_dir):
        dirnames[:] = sorted(dirnames)
        root_path = pathlib.Path(root_str)
        for filename in sorted(filenames):
            full = root_path / filename
            rel = to_posix(full.relative_to(output_dir))
            existing[rel] = read_text_lf(full)
    return existing


def check_tree(output_dir: pathlib.Path, expected: dict[pathlib.PurePosixPath, str]) -> list[str]:
    existing = read_existing_tree(output_dir)
    problems: list[str] = []

    expected_keys = sorted(expected.keys())
    existing_keys = sorted(existing.keys())

    for missing in sorted(set(expected_keys) - set(existing_keys)):
        problems.append(f"MISSING: {missing}")
    for extra in sorted(set(existing_keys) - set(expected_keys)):
        problems.append(f"EXTRA: {extra}")
    for rel in sorted(set(expected_keys) & set(existing_keys)):
        if existing[rel] != expected[rel]:
            diff = "".join(
                difflib.unified_diff(
                    existing[rel].splitlines(keepends=True),
                    expected[rel].splitlines(keepends=True),
                    fromfile=f"disk/{rel}",
                    tofile=f"generated/{rel}",
                    n=2,
                )
            )
            problems.append(f"DRIFT: {rel}\n{diff.rstrip()}")
    return problems


def write_tree(output_dir: pathlib.Path, expected: dict[pathlib.PurePosixPath, str]) -> None:
    existing = read_existing_tree(output_dir)
    for stale in sorted(set(existing.keys()) - set(expected.keys())):
        stale_path = output_dir / pathlib.Path(*stale.parts)
        stale_path.unlink()
        parent = stale_path.parent
        while parent != output_dir and parent.exists() and not any(parent.iterdir()):
            parent.rmdir()
            parent = parent.parent

    for rel, content in sorted(expected.items()):
        target = output_dir / pathlib.Path(*rel.parts)
        target.parent.mkdir(parents=True, exist_ok=True)
        with target.open("w", encoding="utf-8", newline="\n") as handle:
            handle.write(content)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Generate or verify templates/bereich from the living WorkItem slice."
    )
    parser.add_argument(
        "--repo",
        type=pathlib.Path,
        default=pathlib.Path(__file__).resolve().parents[1],
        help="Path to the repository root.",
    )
    parser.add_argument(
        "--output",
        type=pathlib.Path,
        default=None,
        help="Output template directory (default: <repo>/templates/bereich).",
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Exit 1 if templates/bereich drifts from the living WorkItem slice.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    repo = args.repo.resolve()
    output_dir = args.output.resolve() if args.output is not None else (repo / "templates" / TEMPLATE_SHORT_NAME)

    try:
        expected = generate_template_files(repo)
    except TemplateBuildError as err:
        print(f"build_template.py: {err}", file=sys.stderr)
        return 1

    if args.check:
        problems = check_tree(output_dir, expected)
        if problems:
            print(
                f"build_template.py: template drift detected ({len(problems)} issue(s)). "
                "Run `python scripts/build_template.py` to regenerate.",
                file=sys.stderr,
            )
            for item in problems:
                print(item, file=sys.stderr)
            return 1
        print(f"build_template.py: OK ({len(expected)} files up to date).")
        return 0

    write_tree(output_dir, expected)
    print(f"build_template.py: wrote {len(expected)} files to {output_dir}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
