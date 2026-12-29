"""Black-box HTTP tests for /api/work-items with OpenAPI schema validation on every response.

Works both via `python -m tools.blackbox` (reuses TABULARASA_API_URL) and directly via
`python -m unittest discover -s tools/blackbox` (starts its own isolated API on a free port).
"""
from __future__ import annotations

import os
from pathlib import Path
import unittest
from urllib.parse import urlencode
import uuid

if __package__:
    from .schema import OpenApiValidator
    from .server import ApiClient, ApiServer, HttpResponse, find_repo_root
else:
    from schema import OpenApiValidator
    from server import ApiClient, ApiServer, HttpResponse, find_repo_root


class WorkItemsBlackboxTests(unittest.TestCase):
    base_url: str
    validator: OpenApiValidator
    client: ApiClient
    _owned_server: ApiServer | None = None

    @classmethod
    def setUpClass(cls) -> None:
        repo_root = find_repo_root()
        openapi_path = Path(
            os.environ.get("TABULARASA_OPENAPI_PATH") or (repo_root / "openapi" / "tabularasa.json")
        )
        cls.validator = OpenApiValidator.from_file(openapi_path)

        env_url = os.environ.get("TABULARASA_API_URL", "").strip()
        expect_empty = os.environ.get("TABULARASA_EMPTY_DB") == "1"
        if env_url:
            cls.base_url = env_url.rstrip("/")
        else:
            server = ApiServer()
            cls.base_url = server.start()
            cls._owned_server = server
            cls.addClassCleanup(server.stop)
            expect_empty = True

        cls.client = ApiClient(cls.base_url, validator=cls.validator)
        if expect_empty:
            initial = cls.client.get("/api/work-items")
            if initial.status != 200 or not initial.validation or not initial.validation.ok:
                raise AssertionError(f"Initiales GET /api/work-items fehlgeschlagen: {initial.status}")
            if initial.json()["totalCount"] != 0:
                raise AssertionError(
                    f"Erwartete leere SQLite-Datenbank (totalCount=0), erhalten: {initial.json()['totalCount']}"
                )

    @classmethod
    def tearDownClass(cls) -> None:
        if os.environ.get("TABULARASA_SHOW_NOTES") == "1" and cls.client.notes:
            print("\nSchema-Hinweise (unbekannte Felder / Content-Type):")
            for line in dict.fromkeys(cls.client.notes):
                print(f"  - {line}")

    def _assert_contract(self, resp: HttpResponse, expected_status: int) -> None:
        self.assertEqual(
            resp.status,
            expected_status,
            f"{resp.method} {resp.path} lieferte Status {resp.status} statt {expected_status}: {resp.text()}",
        )
        self.assertIsNotNone(resp.validation, "OpenAPI-Prüfung wurde nicht ausgeführt.")
        assert resp.validation is not None
        self.assertTrue(
            resp.validation.ok,
            f"OpenAPI-Prüfung fehlgeschlagen für {resp.method} {resp.path} ({resp.status}):\n"
            f"{resp.validation.summary()}\nBody: {resp.text()}",
        )

    def _create_item(self, code: str, title: str) -> dict[str, object]:
        resp = self.client.post("/api/work-items", {"code": code, "title": title})
        self._assert_contract(resp, 201)
        item = resp.json()
        item_id = item["id"]
        self.addCleanup(self._delete_if_present, item_id)
        return item

    def _delete_if_present(self, item_id: str) -> None:
        resp = self.client.delete(f"/api/work-items/{item_id}", validate=False)
        if resp.status not in (204, 404):
            self.fail(f"Cleanup DELETE /api/work-items/{item_id} lieferte unerwarteten Status {resp.status}")

    def _unique_tag(self, prefix: str) -> str:
        return f"{prefix}-{uuid.uuid4().hex[:8]}"

    def test_lifecycle_create_read_move_delete(self) -> None:
        """Catches broken CRUD flow, missing trim, wrong HTTP status, or illegal Done->Open transition."""
        health = self.client.get("/health", validate=False)
        self.assertEqual(health.status, 200)
        self.assertEqual(health.text().strip(), "Healthy")

        tag = self._unique_tag("LC")
        created_resp = self.client.post("/api/work-items", {"code": f" {tag} ", "title": " Erfassen "})
        self._assert_contract(created_resp, 201)
        created = created_resp.json()
        item_id = created["id"]
        self.addCleanup(self._delete_if_present, item_id)

        self.assertEqual(created["code"], tag)
        self.assertEqual(created["title"], "Erfassen")
        self.assertEqual(created["status"], "Open")
        self.assertEqual(created["version"], 1)
        self.assertIn(item_id, created_resp.headers.get("location", ""))

        loaded_resp = self.client.get(f"/api/work-items/{item_id}")
        self._assert_contract(loaded_resp, 200)
        self.assertEqual(loaded_resp.json(), created)

        in_progress_resp = self.client.put(
            f"/api/work-items/{item_id}/status",
            {"status": "InProgress", "expectedVersion": 1},
        )
        self._assert_contract(in_progress_resp, 200)
        self.assertEqual(in_progress_resp.json()["status"], "InProgress")
        self.assertEqual(in_progress_resp.json()["version"], 2)

        done_resp = self.client.put(
            f"/api/work-items/{item_id}/status",
            {"status": "Done", "expectedVersion": 2},
        )
        self._assert_contract(done_resp, 200)
        self.assertEqual(done_resp.json()["status"], "Done")
        self.assertEqual(done_resp.json()["version"], 3)

        reopen_resp = self.client.put(
            f"/api/work-items/{item_id}/status",
            {"status": "Open", "expectedVersion": 3},
        )
        self._assert_contract(reopen_resp, 409)
        self.assertEqual(reopen_resp.json().get("code"), "work_item.status_not_allowed")

        search_resp = self.client.get(f"/api/work-items?{urlencode({'status': 'Done', 'text': tag})}")
        self._assert_contract(search_resp, 200)
        page = search_resp.json()
        self.assertEqual(page["totalCount"], 1)
        self.assertEqual([item["id"] for item in page["items"]], [item_id])

        delete_resp = self.client.delete(f"/api/work-items/{item_id}")
        self._assert_contract(delete_resp, 204)

        after_delete = self.client.get(f"/api/work-items/{item_id}")
        self._assert_contract(after_delete, 404)
        self.assertEqual(after_delete.json().get("code"), "work_item.not_found")

    def test_invalid_inputs_return_validation_or_conflict(self) -> None:
        """Catches missing field validation (blank, too long, bad JSON), duplicate code acceptance, or wrong 400/409."""
        blank_resp = self.client.post("/api/work-items", {"code": "   ", "title": ""})
        self._assert_contract(blank_resp, 400)
        blank_errors = blank_resp.json()["errors"]
        self.assertIn("Code", blank_errors)
        self.assertIn("Title", blank_errors)

        too_long_resp = self.client.post("/api/work-items", {"code": "C" * 33, "title": "T" * 201})
        self._assert_contract(too_long_resp, 400)
        long_errors = too_long_resp.json()["errors"]
        self.assertIn("Code", long_errors)
        self.assertIn("Title", long_errors)

        bad_json_resp = self.client.post(
            "/api/work-items",
            raw_body=b"{ungueltiges json",
            headers={"Content-Type": "application/json"},
        )
        self._assert_contract(bad_json_resp, 400)

        tag = self._unique_tag("DUP")
        self._create_item(tag, "Erster Eintrag")
        dup_resp = self.client.post("/api/work-items", {"code": tag, "title": "Zweiter Eintrag"})
        self._assert_contract(dup_resp, 409)
        self.assertEqual(dup_resp.json().get("code"), "work_item.code_taken")

        # GET /api/work-items?status=... returns 400 ValidationProblemDetails (400 is not yet declared on GET in OpenAPI).
        bad_query = self.client.get("/api/work-items?status=KeinStatus", validate=False)
        self.assertEqual(bad_query.status, 400)
        check = self.validator.validate_component("ValidationProblemDetails", bad_query.json())
        self.assertTrue(check.ok, check.summary())

    def test_concurrent_status_change_rejects_stale_version(self) -> None:
        """Catches lost updates when two clients load the same version and both try to update it."""
        item = self._create_item(self._unique_tag("CONC"), "Gemeinsame Aufgabe")
        item_id = item["id"]

        person_a = self.client.get(f"/api/work-items/{item_id}")
        person_b = self.client.get(f"/api/work-items/{item_id}")
        self._assert_contract(person_a, 200)
        self._assert_contract(person_b, 200)
        stale_version = person_b.json()["version"]
        self.assertEqual(stale_version, 1)

        a_update = self.client.put(
            f"/api/work-items/{item_id}/status",
            {"status": "InProgress", "expectedVersion": person_a.json()["version"]},
        )
        self._assert_contract(a_update, 200)
        self.assertEqual(a_update.json()["version"], 2)

        b_stale = self.client.put(
            f"/api/work-items/{item_id}/status",
            {"status": "Done", "expectedVersion": stale_version},
        )
        self._assert_contract(b_stale, 409)
        self.assertEqual(b_stale.json().get("code"), "work_item.changed_meanwhile")

        current = self.client.get(f"/api/work-items/{item_id}")
        self._assert_contract(current, 200)
        self.assertEqual(current.json()["status"], "InProgress")
        self.assertEqual(current.json()["version"], 2)

        b_retry = self.client.put(
            f"/api/work-items/{item_id}/status",
            {"status": "Done", "expectedVersion": current.json()["version"]},
        )
        self._assert_contract(b_retry, 200)
        self.assertEqual(b_retry.json()["status"], "Done")
        self.assertEqual(b_retry.json()["version"], 3)

    def test_search_treats_percent_and_underscore_literally(self) -> None:
        """Catches unescaped SQL LIKE wildcards (% and _) returning false matches in text search."""
        tag = self._unique_tag("LIKE")
        pct_item = self._create_item(f"{tag}-1", f"{tag} 100% fertig")
        und_item = self._create_item(f"{tag}-2", f"{tag} teil_eins")
        self._create_item(f"{tag}-3", f"{tag} 1000 fertig")
        self._create_item(f"{tag}-4", f"{tag} teilXeins")

        pct_resp = self.client.get(f"/api/work-items?{urlencode({'text': f'{tag} 100%'})}")
        self._assert_contract(pct_resp, 200)
        pct_page = pct_resp.json()
        self.assertEqual(pct_page["totalCount"], 1)
        self.assertEqual([item["id"] for item in pct_page["items"]], [pct_item["id"]])

        und_resp = self.client.get(f"/api/work-items?{urlencode({'text': f'{tag} teil_eins'})}")
        self._assert_contract(und_resp, 200)
        und_page = und_resp.json()
        self.assertEqual(und_page["totalCount"], 1)
        self.assertEqual([item["id"] for item in und_page["items"]], [und_item["id"]])

    def test_pagination_returns_consistent_pages_and_clamps_bounds(self) -> None:
        """Catches off-by-one OFFSET/LIMIT paging, wrong totalCount, or missing page/pageSize lower-bound clamping."""
        tag = self._unique_tag("PAGE")
        created_codes = [f"{tag}-{index}" for index in range(1, 6)]
        for code in created_codes:
            self._create_item(code, f"Eintrag {code}")

        page1 = self.client.get(f"/api/work-items?{urlencode({'text': tag, 'page': 1, 'pageSize': 2})}")
        page2 = self.client.get(f"/api/work-items?{urlencode({'text': tag, 'page': 2, 'pageSize': 2})}")
        page3 = self.client.get(f"/api/work-items?{urlencode({'text': tag, 'page': 3, 'pageSize': 2})}")
        page4 = self.client.get(f"/api/work-items?{urlencode({'text': tag, 'page': 4, 'pageSize': 2})}")
        for resp in (page1, page2, page3, page4):
            self._assert_contract(resp, 200)

        self.assertEqual(page1.json()["totalCount"], 5)
        self.assertEqual([i["code"] for i in page1.json()["items"]], created_codes[0:2])
        self.assertEqual([i["code"] for i in page2.json()["items"]], created_codes[2:4])
        self.assertEqual([i["code"] for i in page3.json()["items"]], created_codes[4:5])
        self.assertEqual(page4.json()["items"], [])

        clamped = self.client.get(f"/api/work-items?{urlencode({'text': tag, 'page': 0, 'pageSize': 0})}")
        self._assert_contract(clamped, 200)
        clamped_body = clamped.json()
        self.assertEqual((clamped_body["page"], clamped_body["pageSize"], clamped_body["totalCount"]), (1, 1, 5))
        self.assertEqual(len(clamped_body["items"]), 1)

    def test_unknown_paths_and_ids_return_not_found_problem(self) -> None:
        """Catches 500/HTML responses on missing IDs or unknown URLs instead of 404 ProblemDetails."""
        missing_id = "00000000-0000-0000-0000-000000000099"

        get_missing = self.client.get(f"/api/work-items/{missing_id}")
        self._assert_contract(get_missing, 404)
        self.assertEqual(get_missing.json().get("code"), "work_item.not_found")

        put_missing = self.client.put(
            f"/api/work-items/{missing_id}/status",
            {"status": "Done", "expectedVersion": 1},
        )
        self._assert_contract(put_missing, 404)
        self.assertEqual(put_missing.json().get("code"), "work_item.not_found")

        del_missing = self.client.delete(f"/api/work-items/{missing_id}")
        self._assert_contract(del_missing, 404)
        self.assertEqual(del_missing.json().get("code"), "work_item.not_found")

        bad_guid = self.client.get("/api/work-items/keine-gueltige-uuid")
        self._assert_contract(bad_guid, 404)

        unknown_route = self.client.get("/api/gibt-es-nicht", validate=False)
        self.assertEqual(unknown_route.status, 404)
        self.assertIn("problem+json", (unknown_route.content_type or "").lower())
        problem_check = self.validator.validate_component("ProblemDetails", unknown_route.json())
        self.assertTrue(problem_check.ok, problem_check.summary())


if __name__ == "__main__":
    unittest.main()
