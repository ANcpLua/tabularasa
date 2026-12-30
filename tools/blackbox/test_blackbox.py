"""Offline unit and local-HTTP tests for schema.py, diff.py, and server.py cleanup."""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import unittest

if __package__:
    from . import diff, schema, server
else:
    import diff
    import schema
    import server


def _start_mock_server(routes: dict[str, tuple[int, object]]) -> tuple[ThreadingHTTPServer, str]:
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self) -> None:  # noqa: N802 (BaseHTTPRequestHandler method name)
            status, payload = routes.get(self.path, (404, {"title": "Not Found", "status": 404}))
            body = payload.encode("utf-8") if isinstance(payload, str) else json.dumps(payload).encode("utf-8")
            content_type = "text/plain" if isinstance(payload, str) else "application/json"
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, format: str, *args: object) -> None:  # noqa: A002
            return

    httpd = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=httpd.serve_forever, daemon=True)
    thread.start()
    host, port = httpd.server_address
    return httpd, f"http://{host}:{port}"


class OpenApiSchemaTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.spec_path = server.find_repo_root() / "openapi" / "tabularasa.json"
        cls.validator = schema.OpenApiValidator.from_file(cls.spec_path)

    def test_repo_openapi_document_stays_within_supported_subset(self) -> None:
        """Catches new ASP.NET Core OpenAPI schema constructs that schema.py cannot validate yet."""
        result = self.validator.check_document_supported()
        self.assertTrue(result.ok, result.summary())

    def test_valid_work_item_passes_and_unknown_field_becomes_note(self) -> None:
        """Catches false positives on valid DTOs or silent dropping of unknown-field notes."""
        valid = {
            "id": "0195c0f0-1234-7abc-8def-1234567890ab",
            "code": "US-1",
            "title": "Test",
            "status": "Open",
            "createdUtc": "2026-12-30T08:15:30.1234567+00:00",
            "version": 1,
        }
        ok = self.validator.validate_response(
            "GET",
            "/api/work-items/0195c0f0-1234-7abc-8def-1234567890ab",
            200,
            "application/json; charset=utf-8",
            json.dumps(valid).encode("utf-8"),
        )
        self.assertTrue(ok.ok, ok.summary())
        self.assertEqual(ok.notes, ())

        with_extra = {**valid, "extraInfo": "neu"}
        noted = self.validator.validate_response(
            "GET",
            "/api/work-items/0195c0f0-1234-7abc-8def-1234567890ab",
            200,
            "application/json",
            json.dumps(with_extra).encode("utf-8"),
        )
        self.assertTrue(noted.ok, noted.summary())
        self.assertTrue(any("extraInfo" in n for n in noted.notes), noted.notes)

    def test_renamed_field_and_wrong_status_fail(self) -> None:
        """Catches a renamed JSON field (missing required property) and an undeclared HTTP status code."""
        renamed = {
            "id": "0195c0f0-1234-7abc-8def-1234567890ab",
            "code": "US-1",
            "name": "Umbenannt statt title",
            "status": "Open",
            "createdUtc": "2026-12-30T08:15:30Z",
            "version": 1,
        }
        res_field = self.validator.validate_response(
            "POST", "/api/work-items", 201, "application/json", json.dumps(renamed).encode("utf-8")
        )
        self.assertFalse(res_field.ok)
        self.assertTrue(any("title" in e for e in res_field.errors), res_field.errors)
        self.assertTrue(any("name" in n for n in res_field.notes), res_field.notes)

        res_status = self.validator.validate_response(
            "POST", "/api/work-items", 200, "application/json", json.dumps(renamed).encode("utf-8")
        )
        self.assertFalse(res_status.ok)
        self.assertTrue(any("Status 200" in e for e in res_status.errors), res_status.errors)

    def test_wrong_types_enum_uuid_datetime_and_int32_fail(self) -> None:
        """Catches bool-as-int, int32 overflow, invalid enum, non-canonical UUID, and bad RFC 3339 date-time."""
        broken = {
            "id": "0195c0f012347abc8def1234567890ab",  # missing hyphens
            "code": 123,
            "title": "Test",
            "status": "Archived",
            "createdUtc": "2026-02-30T10:00:00Z",  # impossible calendar date
            "version": True,  # bool must not pass as integer
        }
        res = self.validator.validate_component("WorkItemDto", broken)
        self.assertFalse(res.ok)
        joined = "\n".join(res.errors)
        self.assertIn("UUID", joined)
        self.assertIn("$.code", joined)
        self.assertIn("Enum", joined)
        self.assertIn("date-time", joined)
        self.assertIn("$.version", joined)

        overflow = {
            "id": "0195c0f0-1234-7abc-8def-1234567890ab",
            "code": "US-1",
            "title": "Test",
            "status": "Open",
            "createdUtc": "2026-12-30T10:00:00",  # missing timezone
            "version": 2**31,  # exceeds int32
        }
        res2 = self.validator.validate_component("WorkItemDto", overflow)
        self.assertFalse(res2.ok)
        joined2 = "\n".join(res2.errors)
        self.assertIn("date-time", joined2)
        self.assertIn("int32", joined2)

    def test_date_format_rejects_calendar_invalid_and_non_rfc3339_dates(self) -> None:
        """Catches impossible calendar dates like Feb 31 or Apr 31 slipping past regex-only date validation."""
        date_schema = {"type": "string", "format": "date"}
        for valid_date in ("2026-12-30", "2024-02-29", "2000-02-29"):
            with self.subTest(valid=valid_date):
                res = self.validator.validate_value(date_schema, valid_date)
                self.assertTrue(res.ok, res.summary())

        for invalid_date in ("2026-02-31", "2026-04-31", "2026-02-29", "2026-06-31", "20260101", "2026-W01-1"):
            with self.subTest(invalid=invalid_date):
                res = self.validator.validate_value(date_schema, invalid_date)
                self.assertFalse(res.ok, f"Invalid date {invalid_date!r} must be rejected")
                self.assertTrue(any("date" in e for e in res.errors), res.errors)

    def test_unsupported_schema_features_report_cannot_check_and_never_pass_silently(self) -> None:
        """Catches silent waving-through of unsupported JSON Schema keywords, formats, $refs, or OpenAPI 3.0."""
        cases = [
            ("oneOf", {"oneOf": [{"type": "string"}, {"type": "integer"}]}, "abc"),
            ("pattern", {"type": "string", "pattern": "^[A-Z]+$"}, "abc"),
            ("nullable", {"type": "string", "nullable": True}, "abc"),
            ("format-email", {"type": "string", "format": "email"}, "a@example.invalid"),
            ("external-ref", {"$ref": "other.json#/Foo"}, {}),
            (
                "nested-in-empty-array",
                {"type": "array", "items": {"type": "string", "minLength": 3}},
                [],
            ),
        ]
        for label, bad_schema, value in cases:
            with self.subTest(case=label):
                res = self.validator.validate_value(bad_schema, value)
                self.assertFalse(res.ok, f"Schema '{label}' darf nicht still durchgewinkt werden.")
                self.assertTrue(
                    any("kann ich nicht prüfen" in msg for msg in res.unsupported),
                    res.summary(),
                )

        old_openapi = schema.OpenApiValidator({"openapi": "3.0.3", "paths": {}, "components": {"schemas": {}}})
        res_v30 = old_openapi.check_document_supported()
        self.assertFalse(res_v30.ok)
        self.assertTrue(any("kann ich nicht prüfen" in msg for msg in res_v30.unsupported))

        empty_schema_spec = schema.OpenApiValidator({
            "openapi": "3.1.1",
            "paths": {
                "/api/raw": {
                    "get": {
                        "responses": {
                            "200": {"content": {"application/json": {}}},
                        }
                    }
                }
            },
            "components": {"schemas": {}},
        })
        res_empty = empty_schema_spec.validate_response("GET", "/api/raw", 200, "application/json", b'{"a":1}')
        self.assertFalse(res_empty.ok)
        self.assertTrue(any("kann ich nicht prüfen" in msg for msg in res_empty.unsupported))


class DiffToolTests(unittest.TestCase):
    def test_load_requests_enforces_get_only_in_text_and_json(self) -> None:
        """Catches any non-GET HTTP verb slipping through and risking a write against a legacy API."""
        with tempfile.TemporaryDirectory(prefix="bb-diff-") as tmp:
            root = Path(tmp)
            ok_txt = root / "ok.txt"
            ok_txt.write_text("# Kommentar\n\n/api/work-items\nGET /api/work-items?page=1\n", encoding="utf-8")
            loaded = diff.load_requests(ok_txt)
            self.assertEqual([r.path for r in loaded], ["/api/work-items", "/api/work-items?page=1"])

            for verb in ("POST", "PUT", "PATCH", "DELETE"):
                with self.subTest(kind="text", verb=verb):
                    bad_txt = root / f"bad-{verb}.txt"
                    bad_txt.write_text(f"{verb} /api/work-items\n", encoding="utf-8")
                    with self.assertRaisesRegex(ValueError, "Nur GET"):
                        diff.load_requests(bad_txt)

                with self.subTest(kind="json", verb=verb):
                    bad_json = root / f"bad-{verb}.json"
                    bad_json.write_text(json.dumps([{"method": verb, "path": "/api/work-items"}]), encoding="utf-8")
                    with self.assertRaisesRegex(ValueError, "Nur GET"):
                        diff.load_requests(bad_json)

    def test_compare_endpoints_ignores_noisy_fields_and_formats_diff_table(self) -> None:
        """Catches broken volatile-field filtering, missed real diffs, or unreadable table output."""
        old_server, old_url = _start_mock_server({
            "/api/work-items": (
                200,
                {
                    "items": [{"id": "111", "code": "US-1", "status": "Open", "createdUtc": "2026-01-01T00:00:00Z"}],
                    "totalCount": 1,
                },
            ),
            "/api/status": (200, {"state": "old", "traceId": "aaa"}),
        })
        new_server, new_url = _start_mock_server({
            "/api/work-items": (
                200,
                {
                    "items": [{"id": "999", "code": "US-1", "status": "Open", "createdUtc": "2026-12-30T10:00:00Z"}],
                    "totalCount": 1,
                },
            ),
            "/api/status": (200, {"state": "new", "traceId": "bbb"}),
        })
        self.addCleanup(old_server.server_close)
        self.addCleanup(old_server.shutdown)
        self.addCleanup(new_server.server_close)
        self.addCleanup(new_server.shutdown)

        reqs = [diff.GetRequest("/api/work-items"), diff.GetRequest("/api/status")]
        rows = diff.compare_endpoints(old_url, new_url, reqs, ignore=["createdUtc", "traceId", "items[].id"])

        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0].path, "/api/status")
        self.assertEqual(rows[0].field, "$.state")
        self.assertEqual(rows[0].old, '"old"')
        self.assertEqual(rows[0].new, '"new"')

        table = diff.format_table(rows, total_requests=len(reqs), ignored=["createdUtc", "traceId", "items[].id"])
        self.assertIn("Pfad", table)
        self.assertIn("/api/status", table)
        self.assertIn("1/2 GET-Anfragen gleich", table)


class ServerCleanupTests(unittest.TestCase):
    def test_terminate_process_tree_and_remove_temp_dir_on_error(self) -> None:
        """Catches leaked child processes or leftover temp directories when a run aborts with an error."""
        tmp = Path(tempfile.mkdtemp(prefix="bb-proc-"))
        marker = tmp / "file.sqlite"
        marker.write_bytes(b"test")

        popen_kwargs: dict[str, object] = {"stdout": subprocess.DEVNULL, "stderr": subprocess.DEVNULL}
        if os.name == "nt":
            popen_kwargs["creationflags"] = subprocess.CREATE_NEW_PROCESS_GROUP
        else:
            popen_kwargs["start_new_session"] = True

        proc = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)"], **popen_kwargs)
        try:
            self.assertIsNone(proc.poll())
            server.terminate_process_tree(proc)
            self.assertIsNotNone(proc.poll())
        finally:
            server.terminate_process_tree(proc)
            server.remove_tree_with_retry(tmp)

        self.assertFalse(tmp.exists())


if __name__ == "__main__":
    unittest.main()
