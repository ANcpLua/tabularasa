"""Compare two HTTP APIs (old vs. new) with GET-only requests and noisy-field exclusions."""
from __future__ import annotations

from dataclasses import dataclass
import json
from pathlib import Path
from typing import Any, Mapping, Sequence
import urllib.error
import urllib.request

if __package__:
    from .server import build_opener
else:
    from server import build_opener

_MISSING = object()


@dataclass(frozen=True)
class GetRequest:
    """One read-only GET request path (with optional query string and headers)."""

    path: str
    headers: tuple[tuple[str, str], ...] = ()

    def __post_init__(self) -> None:
        if not self.path.startswith("/"):
            raise ValueError(f"Anfragepfad muss mit '/' beginnen: {self.path!r}")
        if "\r" in self.path or "\n" in self.path:
            raise ValueError(f"Anfragepfad enthält Zeilenumbruch: {self.path!r}")


@dataclass(frozen=True)
class DiffRow:
    """Single difference between old and new API for one request."""

    path: str
    field: str
    old: str
    new: str


def load_requests(source: Path | str) -> list[GetRequest]:
    """Load GET-only requests from a line-based text file or a JSON file.

    Refuses any HTTP method other than GET before any network call can happen.
    """
    file_path = Path(source)
    raw = file_path.read_text(encoding="utf-8")
    stripped = raw.lstrip()
    if file_path.suffix.lower() == ".json" or stripped.startswith("["):
        return _load_json_requests(raw)
    return _load_text_requests(raw)


def _load_text_requests(raw: str) -> list[GetRequest]:
    requests: list[GetRequest] = []
    for line_no, line in enumerate(raw.splitlines(), start=1):
        entry = line.strip()
        if not entry or entry.startswith("#"):
            continue
        parts = entry.split(None, 1)
        if len(parts) == 2 and not parts[0].startswith("/"):
            method, path = parts[0].upper(), parts[1].strip()
            if method != "GET":
                raise ValueError(f"Zeile {line_no}: Nur GET-Anfragen sind erlaubt, erhalten: {method}")
        else:
            path = entry
        requests.append(GetRequest(path=path))
    if not requests:
        raise ValueError("Die Anfrageliste enthält keine GET-Anfragen.")
    return requests


def _load_json_requests(raw: str) -> list[GetRequest]:
    data = json.loads(raw)
    if not isinstance(data, list) or not data:
        raise ValueError("JSON-Anfrageliste muss ein nicht-leeres Array sein.")
    requests: list[GetRequest] = []
    for index, item in enumerate(data):
        if isinstance(item, str):
            requests.append(GetRequest(path=item.strip()))
            continue
        if not isinstance(item, dict):
            raise ValueError(f"Eintrag #{index}: erwartet String oder Objekt.")
        method = str(item.get("method", "GET")).upper()
        if method != "GET":
            raise ValueError(f"Eintrag #{index}: Nur GET-Anfragen sind erlaubt, erhalten: {method}")
        path = item.get("path")
        if not isinstance(path, str):
            raise ValueError(f"Eintrag #{index}: Feld 'path' fehlt oder ist kein String.")
        raw_headers = item.get("headers", {})
        if not isinstance(raw_headers, dict):
            raise ValueError(f"Eintrag #{index}: Feld 'headers' muss ein Objekt sein.")
        headers = tuple((str(k), str(v)) for k, v in raw_headers.items())
        requests.append(GetRequest(path=path.strip(), headers=headers))
    return requests


def _parse_ignore_rules(ignore: Sequence[str]) -> tuple[frozenset[str], tuple[tuple[str, ...], ...]]:
    simple_names: set[str] = set()
    path_rules: list[tuple[str, ...]] = []
    for rule in ignore:
        cleaned = rule.strip()
        if not cleaned:
            continue
        if cleaned.startswith("$."):
            cleaned = cleaned[2:]
        if "." not in cleaned and "[]" not in cleaned:
            simple_names.add(cleaned)
            continue
        tokens: list[str] = []
        for part in cleaned.split("."):
            if part.endswith("[]"):
                if part[:-2]:
                    tokens.append(part[:-2])
                tokens.append("[]")
            elif part:
                tokens.append(part)
        if tokens:
            path_rules.append(tuple(tokens))
    return frozenset(simple_names), tuple(path_rules)


def strip_ignored(value: Any, ignore: Sequence[str]) -> Any:
    """Return a copy of a JSON value with noisy fields removed."""
    simple_names, path_rules = _parse_ignore_rules(ignore)
    if not simple_names and not path_rules:
        return value

    def matches_path(trail: tuple[str, ...]) -> bool:
        for rule in path_rules:
            if len(rule) != len(trail):
                continue
            if all(r == t or (r == "[]" and t == "[]") for r, t in zip(rule, trail)):
                return True
        return False

    def walk(node: Any, trail: tuple[str, ...]) -> Any:
        if isinstance(node, dict):
            out: dict[str, Any] = {}
            for key, child in node.items():
                child_trail = (*trail, key)
                if key in simple_names or matches_path(child_trail):
                    continue
                out[key] = walk(child, child_trail)
            return out
        if isinstance(node, list):
            return [walk(elem, (*trail, "[]")) for elem in node]
        return node

    return walk(value, ())


def _short(value: Any, limit: int = 60) -> str:
    text = "<fehlt>" if value is _MISSING else json.dumps(value, ensure_ascii=False, sort_keys=True)
    return text if len(text) <= limit else text[: limit - 3] + "..."


def _same_scalar(left: Any, right: Any) -> bool:
    if isinstance(left, bool) or isinstance(right, bool):
        return type(left) is type(right) and left == right
    return left == right


def diff_values(old: Any, new: Any, path: str = "$") -> list[tuple[str, str, str]]:
    """Collect field-level differences as (path, old_repr, new_repr)."""
    if isinstance(old, dict) and isinstance(new, dict):
        diffs: list[tuple[str, str, str]] = []
        for key in sorted(set(old) | set(new)):
            child_path = f"{path}.{key}"
            if key not in old:
                diffs.append((child_path, _short(_MISSING), _short(new[key])))
            elif key not in new:
                diffs.append((child_path, _short(old[key]), _short(_MISSING)))
            else:
                diffs.extend(diff_values(old[key], new[key], child_path))
        return diffs

    if isinstance(old, list) and isinstance(new, list):
        diffs = []
        if len(old) != len(new):
            diffs.append((f"{path}.length", str(len(old)), str(len(new))))
        for index in range(min(len(old), len(new))):
            diffs.extend(diff_values(old[index], new[index], f"{path}[{index}]"))
        return diffs

    if not _same_scalar(old, new):
        return [(path, _short(old), _short(new))]
    return []


def _fetch_get(
    base_url: str,
    request: GetRequest,
    extra_headers: Mapping[str, str],
    timeout: float,
) -> tuple[int | None, bytes, str | None]:
    url = f"{base_url.rstrip('/')}{request.path}"
    headers = {**extra_headers, **dict(request.headers)}
    # Hard-coded GET: this tool never writes to a live or legacy system.
    http_req = urllib.request.Request(url, headers=headers, method="GET")
    opener = build_opener(url)
    try:
        with opener.open(http_req, timeout=timeout) as resp:
            return resp.status, resp.read(), None
    except urllib.error.HTTPError as err:
        return err.code, err.read(), None
    except (urllib.error.URLError, OSError) as exc:
        return None, b"", str(exc)


def _try_parse_json(raw: bytes) -> tuple[bool, Any]:
    try:
        return True, json.loads(raw.decode("utf-8"))
    except (UnicodeDecodeError, ValueError):
        return False, raw.decode("utf-8", errors="replace").strip()


def compare_endpoints(
    old_base: str,
    new_base: str,
    requests: Sequence[GetRequest],
    *,
    ignore: Sequence[str] = (),
    extra_headers: Mapping[str, str] | None = None,
    timeout: float = 10.0,
) -> list[DiffRow]:
    """Send each GET request to both base URLs and return all remaining differences."""
    headers = dict(extra_headers or {})
    rows: list[DiffRow] = []

    for req in requests:
        old_status, old_body, old_err = _fetch_get(old_base, req, headers, timeout)
        new_status, new_body, new_err = _fetch_get(new_base, req, headers, timeout)

        if old_err or new_err:
            rows.append(
                DiffRow(
                    path=req.path,
                    field="<verbindung>",
                    old=old_err or f"HTTP {old_status}",
                    new=new_err or f"HTTP {new_status}",
                )
            )
            continue

        if old_status != new_status:
            rows.append(DiffRow(path=req.path, field="status", old=str(old_status), new=str(new_status)))

        old_is_json, old_val = _try_parse_json(old_body)
        new_is_json, new_val = _try_parse_json(new_body)

        if old_is_json and new_is_json:
            cleaned_old = strip_ignored(old_val, ignore)
            cleaned_new = strip_ignored(new_val, ignore)
            for field_path, left, right in diff_values(cleaned_old, cleaned_new):
                rows.append(DiffRow(path=req.path, field=field_path, old=left, new=right))
        elif old_val != new_val:
            rows.append(DiffRow(path=req.path, field="body", old=_short(old_val), new=_short(new_val)))

    return rows


def format_table(rows: Sequence[DiffRow], total_requests: int, ignored: Sequence[str] = ()) -> str:
    """Format differences as a readable fixed-width table plus summary."""
    lines: list[str] = []
    if ignored:
        lines.append(f"Ausgenommene Felder: {', '.join(ignored)}")

    if not rows:
        lines.append(f"Alle {total_requests} GET-Anfragen liefern identische Antworten.")
        return "\n".join(lines)

    headers = ("Pfad", "Feld", "Alt", "Neu")
    grid = [headers, *((r.path, r.field, r.old, r.new) for r in rows)]
    widths = [max(len(row[col]) for row in grid) for col in range(4)]

    def fmt(row: tuple[str, str, str, str]) -> str:
        return " | ".join(cell.ljust(widths[idx]) for idx, cell in enumerate(row))

    lines.append(fmt(headers))
    lines.append("-+-".join("-" * w for w in widths))
    for row in grid[1:]:
        lines.append(fmt(row))

    affected = len({r.path for r in rows})
    diff_word = "Unterschied" if len(rows) == 1 else "Unterschiede"
    path_word = "Pfad" if affected == 1 else "Pfaden"
    lines.append(
        f"\nErgebnis: {total_requests - affected}/{total_requests} GET-Anfragen gleich, "
        f"{len(rows)} {diff_word} in {affected} {path_word}."
    )
    return "\n".join(lines)
