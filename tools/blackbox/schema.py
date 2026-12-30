"""Validate HTTP responses against the OpenAPI 3.1 subset emitted by ASP.NET Core 10.

Anything outside that subset is reported explicitly as "kann ich nicht prüfen" and fails
validation instead of passing silently.
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import date, datetime
import json
import math
from pathlib import Path
import re
from typing import Any
from urllib.parse import urlsplit

SUPPORTED_SCHEMA_KEYWORDS = frozenset({
    "$ref",
    "type",
    "properties",
    "required",
    "additionalProperties",
    "items",
    "enum",
    "format",
    "title",
    "description",
    "default",
})
SUPPORTED_TYPES = frozenset({"null", "boolean", "integer", "number", "string", "array", "object"})
SUPPORTED_FORMATS = frozenset({"uuid", "date-time", "date", "int32", "int64"})

_INT32_MIN = -(2**31)
_INT32_MAX = 2**31 - 1
_INT64_MIN = -(2**63)
_INT64_MAX = 2**63 - 1

_UUID_RE = re.compile(
    r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"
)
_DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
_DATETIME_RE = re.compile(
    r"^(?P<head>\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}:\d{2})(?:\.(?P<frac>\d+))?(?P<tz>[Zz]|[+-]\d{2}:\d{2})$"
)
_REF_PREFIX = "#/components/schemas/"


@dataclass(frozen=True)
class ValidationResult:
    """Outcome of validating one HTTP response or JSON value against an OpenAPI schema."""

    errors: tuple[str, ...] = ()
    unsupported: tuple[str, ...] = ()
    notes: tuple[str, ...] = ()

    @property
    def ok(self) -> bool:
        return not self.errors and not self.unsupported

    def summary(self) -> str:
        lines: list[str] = []
        lines.extend(f"FEHLER: {msg}" for msg in self.errors)
        lines.extend(f"UNPRÜFBAR: {msg}" for msg in self.unsupported)
        lines.extend(f"HINWEIS: {msg}" for msg in self.notes)
        return "\n".join(lines) if lines else "OK"


def _actual_type_name(value: Any) -> str:
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "boolean"
    if isinstance(value, int):
        return "integer"
    if isinstance(value, float):
        return "number"
    if isinstance(value, str):
        return "string"
    if isinstance(value, list):
        return "array"
    if isinstance(value, dict):
        return "object"
    return type(value).__name__


def _matches_json_type(value: Any, expected: str) -> bool:
    if expected == "null":
        return value is None
    if expected == "boolean":
        return isinstance(value, bool)
    if expected == "integer":
        return isinstance(value, int) and not isinstance(value, bool)
    if expected == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)
    if expected == "string":
        return isinstance(value, str)
    if expected == "array":
        return isinstance(value, list)
    if expected == "object":
        return isinstance(value, dict)
    return False


def _json_equal(left: Any, right: Any) -> bool:
    # Avoid Python's True == 1 and False == 0 trap when matching JSON enums.
    if isinstance(left, bool) or isinstance(right, bool):
        return type(left) is type(right) and left == right
    return left == right


def _is_valid_uuid(value: str) -> bool:
    return bool(_UUID_RE.match(value))


def _is_valid_date(value: str) -> bool:
    if not _DATE_RE.match(value):
        return False
    try:
        date.fromisoformat(value)
    except ValueError:
        return False
    return True


def _is_valid_datetime(value: str) -> bool:
    match = _DATETIME_RE.match(value)
    if not match:
        return False
    # Truncate fractional seconds to 6 digits (e.g. .NET's 7-digit ticks) so Python 3.11+ parses reliably.
    frac = match.group("frac")
    frac_part = f".{frac[:6]}" if frac else ""
    tz = match.group("tz")
    tz_part = "+00:00" if tz in ("Z", "z") else tz
    normalized = f"{match.group('head').upper()}{frac_part}{tz_part}"
    try:
        datetime.fromisoformat(normalized)
    except ValueError:
        return False
    return True


def _reject_json_constant(token: str) -> Any:
    raise ValueError(f"Ungültige JSON-Konstante: {token}")


def _parse_media_type(content_type: str | None) -> str:
    if not content_type:
        return ""
    return content_type.split(";", 1)[0].strip().lower()


def _normalize_path(url_or_path: str) -> str:
    parsed = urlsplit(url_or_path)
    path = parsed.path or "/"
    if not path.startswith("/"):
        path = "/" + path
    if len(path) > 1 and path.endswith("/"):
        path = path.rstrip("/")
    return path


def _match_template(template: str, path: str) -> int | None:
    """Return literal-segment score if path matches template, else None."""
    t_parts = template.strip("/").split("/") if template != "/" else [""]
    p_parts = path.strip("/").split("/") if path != "/" else [""]
    if len(t_parts) != len(p_parts):
        return None
    literals = 0
    for t_seg, p_seg in zip(t_parts, p_parts):
        if t_seg.startswith("{") and t_seg.endswith("}") and len(t_seg) > 2:
            if not p_seg:
                return None
        elif t_seg == p_seg:
            literals += 1
        else:
            return None
    return literals


class OpenApiValidator:
    """Validates HTTP responses against an OpenAPI 3.1 JSON document."""

    def __init__(self, spec: dict[str, Any]) -> None:
        self._version = str(spec.get("openapi", ""))
        self._paths: dict[str, Any] = spec.get("paths", {}) if isinstance(spec.get("paths"), dict) else {}
        components = spec.get("components", {})
        schemas = components.get("schemas", {}) if isinstance(components, dict) else {}
        self._schemas: dict[str, Any] = schemas if isinstance(schemas, dict) else {}

    @classmethod
    def from_file(cls, path: Path | str) -> OpenApiValidator:
        raw = Path(path).read_text(encoding="utf-8")
        spec = json.loads(raw, parse_constant=_reject_json_constant)
        if not isinstance(spec, dict):
            raise ValueError(f"OpenAPI-Dokument ist kein JSON-Objekt: {path}")
        return cls(spec)

    def check_document_supported(self) -> ValidationResult:
        """Check every component and response schema in the OpenAPI document for unsupported constructs."""
        unsupported: list[str] = []
        if not self._version.startswith("3.1."):
            unsupported.append(
                f"kann ich nicht prüfen: OpenAPI-Version '{self._version}' (erwartet 3.1.x)"
            )
            return ValidationResult(unsupported=tuple(unsupported))
        for name, schema in self._schemas.items():
            self._check_schema_supported(schema, f"#/components/schemas/{name}", unsupported, frozenset())
        for template, path_item in self._paths.items():
            if not isinstance(path_item, dict):
                continue
            for method, operation in path_item.items():
                if not isinstance(operation, dict):
                    continue
                responses = operation.get("responses")
                if not isinstance(responses, dict):
                    continue
                for status_key, resp_spec in responses.items():
                    content = resp_spec.get("content") if isinstance(resp_spec, dict) else None
                    if not isinstance(content, dict):
                        continue
                    for media_type, media_spec in content.items():
                        if isinstance(media_spec, dict) and "schema" in media_spec:
                            self._check_schema_supported(
                                media_spec["schema"],
                                f"{method.upper()} {template} {status_key} ({media_type})",
                                unsupported,
                                frozenset(),
                            )
        return ValidationResult(unsupported=tuple(dict.fromkeys(unsupported)))

    def validate_component(self, schema_name: str, value: Any) -> ValidationResult:
        """Validate a parsed JSON value directly against a named component schema."""
        if schema_name not in self._schemas:
            return ValidationResult(errors=(f"Schema '{schema_name}' existiert nicht in components.schemas.",))
        return self.validate_value({"$ref": f"{_REF_PREFIX}{schema_name}"}, value)

    def validate_value(self, schema: Any, value: Any, path: str = "$") -> ValidationResult:
        """Validate a parsed JSON value against an inline or $ref JSON schema."""
        errors: list[str] = []
        unsupported: list[str] = []
        notes: list[str] = []
        if not self._version.startswith("3.1."):
            unsupported.append(
                f"kann ich nicht prüfen: OpenAPI-Version '{self._version}' (erwartet 3.1.x)"
            )
            return ValidationResult(unsupported=tuple(unsupported))
        self._check_schema_supported(schema, path, unsupported, frozenset())
        self._validate_node(schema, value, path, errors, unsupported, notes, frozenset())
        return ValidationResult(
            errors=tuple(errors),
            unsupported=tuple(dict.fromkeys(unsupported)),
            notes=tuple(notes),
        )

    def validate_response(
        self,
        method: str,
        url_or_path: str,
        status_code: int,
        content_type: str | None,
        body: bytes,
    ) -> ValidationResult:
        """Validate an HTTP response (status, content type, and JSON body) against the OpenAPI spec."""
        if not self._version.startswith("3.1."):
            return ValidationResult(
                unsupported=(f"kann ich nicht prüfen: OpenAPI-Version '{self._version}' (erwartet 3.1.x)",)
            )

        path = _normalize_path(url_or_path)
        template, path_item = self._find_path_item(path)
        if template is None or path_item is None:
            return ValidationResult(errors=(f"Pfad '{path}' ist nicht im OpenAPI-Dokument definiert.",))
        if not isinstance(path_item, dict) or "$ref" in path_item:
            return ValidationResult(
                unsupported=(f"kann ich nicht prüfen: Pfad-Definition für '{template}' nutzt $ref oder ist ungültig.",)
            )

        operation = path_item.get(method.lower())
        if not isinstance(operation, dict):
            return ValidationResult(
                errors=(f"Methode {method.upper()} für '{template}' ist nicht im OpenAPI-Dokument definiert.",)
            )

        responses = operation.get("responses")
        if not isinstance(responses, dict):
            return ValidationResult(
                unsupported=(f"kann ich nicht prüfen: keine 'responses' für {method.upper()} {template}.",)
            )

        status_key = str(status_code)
        if status_key not in responses:
            allowed = ", ".join(sorted(responses.keys()))
            return ValidationResult(
                errors=(
                    f"Status {status_code} ist für {method.upper()} {template} nicht im OpenAPI-Dokument "
                    f"(definiert: {allowed}).",
                )
            )

        response_spec = responses[status_key]
        if not isinstance(response_spec, dict) or "$ref" in response_spec:
            return ValidationResult(
                unsupported=(f"kann ich nicht prüfen: Antwortdefinition {status_key} nutzt $ref.",)
            )

        if status_code == 204:
            if body.strip():
                return ValidationResult(errors=(f"Status 204 erwartet leeren Body, erhalten: {len(body)} Bytes.",))
            return ValidationResult()

        content = response_spec.get("content")
        if not isinstance(content, dict) or not content:
            if body.strip():
                return ValidationResult(
                    unsupported=(f"kann ich nicht prüfen: kein 'content' für {method.upper()} {template} {status_key}.",)
                )
            return ValidationResult()

        media_type = _parse_media_type(content_type)
        content_lower = {k.lower(): v for k, v in content.items()}
        if media_type not in content_lower:
            expected = ", ".join(sorted(content.keys()))
            return ValidationResult(
                errors=(
                    f"Content-Type '{media_type or '(leer)'}' für {method.upper()} {template} {status_key} "
                    f"nicht in OpenAPI (erwartet: {expected}).",
                )
            )

        notes: list[str] = []
        media_spec = content_lower[media_type]
        schema = media_spec.get("schema") if isinstance(media_spec, dict) else None

        # ASP.NET Core [Produces("application/json")] emits an empty application/json entry next to
        # application/problem+json on error responses and sends application/json at runtime.
        if schema is None and media_type == "application/json":
            problem_spec = content_lower.get("application/problem+json")
            if isinstance(problem_spec, dict) and "schema" in problem_spec:
                schema = problem_spec["schema"]
                notes.append(
                    f"Content-Type '{media_type}' hat im OpenAPI-Dokument ein leeres Schema; "
                    "Antwort wurde gegen 'application/problem+json' geprüft."
                )

        if schema is None:
            return ValidationResult(
                unsupported=(
                    f"kann ich nicht prüfen: kein Schema für Content-Type '{media_type}' "
                    f"bei {method.upper()} {template} {status_key}.",
                )
            )

        try:
            parsed_body = json.loads(body.decode("utf-8"), parse_constant=_reject_json_constant)
        except (UnicodeDecodeError, ValueError) as exc:
            return ValidationResult(errors=(f"Antwort ist kein gültiges JSON: {exc}",))

        result = self.validate_value(schema, parsed_body)
        return ValidationResult(
            errors=result.errors,
            unsupported=result.unsupported,
            notes=(*notes, *result.notes),
        )

    def _find_path_item(self, path: str) -> tuple[str | None, Any]:
        if path in self._paths:
            return path, self._paths[path]
        best_template: str | None = None
        best_score = -1
        for template in self._paths:
            score = _match_template(template, path)
            if score is not None and score > best_score:
                best_score = score
                best_template = template
        if best_template is None:
            return None, None
        return best_template, self._paths[best_template]

    def _resolve_ref(self, ref: Any, path: str, unsupported: list[str]) -> tuple[str | None, Any]:
        if not isinstance(ref, str) or not ref.startswith(_REF_PREFIX):
            unsupported.append(f"kann ich nicht prüfen: nicht unterstützter $ref '{ref}' bei {path}")
            return None, None
        name = ref[len(_REF_PREFIX):].replace("~1", "/").replace("~0", "~")
        if name not in self._schemas:
            unsupported.append(f"kann ich nicht prüfen: unbekannter $ref '{ref}' bei {path}")
            return None, None
        return ref, self._schemas[name]

    def _check_schema_supported(
        self,
        schema: Any,
        path: str,
        unsupported: list[str],
        visited_refs: frozenset[str],
    ) -> None:
        if not isinstance(schema, dict):
            unsupported.append(f"kann ich nicht prüfen: Schema bei {path} ist kein Objekt ({type(schema).__name__})")
            return

        for key in schema:
            if key not in SUPPORTED_SCHEMA_KEYWORDS:
                unsupported.append(f"kann ich nicht prüfen: Schema-Schlüsselwort '{key}' bei {path}")

        if "$ref" in schema:
            ref_key, target = self._resolve_ref(schema["$ref"], path, unsupported)
            if ref_key is not None and target is not None:
                if ref_key in visited_refs:
                    unsupported.append(f"kann ich nicht prüfen: zyklischer $ref '{ref_key}' bei {path}")
                else:
                    self._check_schema_supported(target, path, unsupported, visited_refs | {ref_key})

        if "type" in schema:
            raw_type = schema["type"]
            type_list = [raw_type] if isinstance(raw_type, str) else raw_type
            if not isinstance(type_list, list) or not type_list:
                unsupported.append(f"kann ich nicht prüfen: ungültiges 'type' bei {path}")
            else:
                for t in type_list:
                    if not isinstance(t, str) or t not in SUPPORTED_TYPES:
                        unsupported.append(f"kann ich nicht prüfen: unbekannter Typ '{t}' bei {path}")

        if "format" in schema:
            fmt = schema["format"]
            if not isinstance(fmt, str) or fmt not in SUPPORTED_FORMATS:
                unsupported.append(f"kann ich nicht prüfen: unbekanntes Format '{fmt}' bei {path}")

        if "enum" in schema and not isinstance(schema["enum"], list):
            unsupported.append(f"kann ich nicht prüfen: ungültiges 'enum' bei {path}")

        if "required" in schema:
            req = schema["required"]
            if not isinstance(req, list) or not all(isinstance(name, str) for name in req):
                unsupported.append(f"kann ich nicht prüfen: ungültiges 'required' bei {path}")

        if "properties" in schema:
            props = schema["properties"]
            if not isinstance(props, dict):
                unsupported.append(f"kann ich nicht prüfen: ungültiges 'properties' bei {path}")
            else:
                for prop_name, prop_schema in props.items():
                    self._check_schema_supported(prop_schema, f"{path}.{prop_name}", unsupported, visited_refs)

        if "additionalProperties" in schema:
            addl = schema["additionalProperties"]
            if isinstance(addl, dict):
                self._check_schema_supported(addl, f"{path}.*", unsupported, visited_refs)
            elif not isinstance(addl, bool):
                unsupported.append(f"kann ich nicht prüfen: ungültiges 'additionalProperties' bei {path}")

        if "items" in schema:
            items = schema["items"]
            if isinstance(items, dict):
                self._check_schema_supported(items, f"{path}[]", unsupported, visited_refs)
            else:
                unsupported.append(f"kann ich nicht prüfen: ungültiges 'items' bei {path}")

    def _validate_node(
        self,
        schema: Any,
        value: Any,
        path: str,
        errors: list[str],
        unsupported: list[str],
        notes: list[str],
        active_refs: frozenset[str],
    ) -> None:
        if not isinstance(schema, dict):
            return

        if "$ref" in schema:
            ref_key, target = self._resolve_ref(schema["$ref"], path, unsupported)
            if ref_key is not None and target is not None and ref_key not in active_refs:
                self._validate_node(target, value, path, errors, unsupported, notes, active_refs | {ref_key})

        if "type" in schema:
            raw_type = schema["type"]
            allowed = [raw_type] if isinstance(raw_type, str) else raw_type
            if isinstance(allowed, list) and all(isinstance(t, str) and t in SUPPORTED_TYPES for t in allowed):
                if not any(_matches_json_type(value, t) for t in allowed):
                    errors.append(f"{path}: falscher Typ (erwartet {allowed}, erhalten {_actual_type_name(value)})")
                    return

        if "enum" in schema and isinstance(schema["enum"], list):
            if not any(_json_equal(value, option) for option in schema["enum"]):
                errors.append(f"{path}: ungültiger Enum-Wert {value!r} (erlaubt: {schema['enum']})")

        if "format" in schema and value is not None:
            fmt = schema["format"]
            if fmt == "uuid" and isinstance(value, str) and not _is_valid_uuid(value):
                errors.append(f"{path}: ungültige UUID {value!r}")
            elif fmt == "date" and isinstance(value, str) and not _is_valid_date(value):
                errors.append(f"{path}: ungültiger date-Wert {value!r}")
            elif fmt == "date-time" and isinstance(value, str) and not _is_valid_datetime(value):
                errors.append(f"{path}: ungültiger date-time-Wert {value!r}")
            elif fmt == "int32" and isinstance(value, int) and not isinstance(value, bool):
                if not (_INT32_MIN <= value <= _INT32_MAX):
                    errors.append(f"{path}: Wert {value} liegt außerhalb von int32")
            elif fmt == "int64" and isinstance(value, int) and not isinstance(value, bool):
                if not (_INT64_MIN <= value <= _INT64_MAX):
                    errors.append(f"{path}: Wert {value} liegt außerhalb von int64")

        if isinstance(value, dict):
            for req_field in schema.get("required", ()):
                if isinstance(req_field, str) and req_field not in value:
                    errors.append(f"{path}: Pflichtfeld '{req_field}' fehlt")

            properties = schema.get("properties")
            known_props = properties if isinstance(properties, dict) else {}
            for prop_name, prop_schema in known_props.items():
                if prop_name in value:
                    self._validate_node(
                        prop_schema, value[prop_name], f"{path}.{prop_name}", errors, unsupported, notes, frozenset()
                    )

            has_addl = "additionalProperties" in schema
            addl = schema.get("additionalProperties")
            for key, item_value in value.items():
                if key in known_props:
                    continue
                if has_addl:
                    if addl is False:
                        errors.append(f"{path}.{key}: unbekanntes Feld ist nicht erlaubt")
                    elif addl is True:
                        notes.append(f"{path}.{key}: unbekanntes Feld")
                    elif isinstance(addl, dict):
                        self._validate_node(
                            addl, item_value, f"{path}.{key}", errors, unsupported, notes, frozenset()
                        )
                elif "properties" in schema:
                    notes.append(f"{path}.{key}: unbekanntes Feld (nicht im Schema)")

        if isinstance(value, list) and isinstance(schema.get("items"), dict):
            item_schema = schema["items"]
            for index, element in enumerate(value):
                self._validate_node(
                    item_schema, element, f"{path}[{index}]", errors, unsupported, notes, frozenset()
                )
