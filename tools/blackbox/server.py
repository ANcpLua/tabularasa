"""Start/stop Tabularasa.Api on a free loopback port and talk to it over HTTP (stdlib only)."""
from __future__ import annotations

import atexit
from dataclasses import dataclass
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import subprocess
import tempfile
import time
from typing import Any, IO, Mapping
import urllib.error
import urllib.request
from urllib.parse import urlsplit

if __package__:
    from .schema import OpenApiValidator, ValidationResult
else:
    from schema import OpenApiValidator, ValidationResult

_LOOPBACK_HOSTS = frozenset({"127.0.0.1", "localhost", "::1"})


def find_repo_root(start: Path | None = None) -> Path:
    """Locate the repository root containing tabularasa.slnx."""
    current = (start or Path(__file__)).resolve()
    if current.is_file():
        current = current.parent
    for candidate in (current, *current.parents):
        if (candidate / "tabularasa.slnx").is_file():
            return candidate
    raise FileNotFoundError("tabularasa.slnx wurde oberhalb von tools/blackbox nicht gefunden.")


def find_free_port() -> int:
    """Reserve a currently unused TCP port on loopback 127.0.0.1."""
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def build_opener(url: str) -> urllib.request.OpenerDirector:
    """Bypass corporate system proxies for loopback URLs."""
    host = (urlsplit(url).hostname or "").lower()
    if host in _LOOPBACK_HOSTS:
        return urllib.request.build_opener(urllib.request.ProxyHandler({}))
    return urllib.request.build_opener()


def terminate_process_tree(proc: subprocess.Popen[bytes], timeout: float = 5.0) -> None:
    """Stop a process and all its children reliably on both Windows and POSIX."""
    if proc.poll() is not None:
        return

    if os.name == "nt":
        try:
            proc.send_signal(signal.CTRL_BREAK_EVENT)
            proc.wait(timeout=min(2.0, timeout))
        except (OSError, ValueError, subprocess.TimeoutExpired):
            pass
        # Always clean up any child process (e.g. Tabularasa.Api.exe spawned by dotnet run).
        subprocess.run(
            ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            check=False,
        )
        try:
            proc.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=timeout)
        return

    try:
        os.killpg(proc.pid, signal.SIGTERM)
    except ProcessLookupError:
        return
    try:
        proc.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError:
            return
        proc.wait(timeout=timeout)


def remove_tree_with_retry(path: Path, attempts: int = 10, delay: float = 0.1) -> None:
    """Remove a temp directory, retrying briefly on Windows file-handle release lag."""
    if not path.exists():
        return
    for attempt in range(attempts):
        try:
            shutil.rmtree(path)
            return
        except OSError:
            if attempt == attempts - 1:
                raise
            time.sleep(delay)


@dataclass(frozen=True)
class HttpResponse:
    """Captured HTTP response plus optional OpenAPI validation outcome."""

    method: str
    path: str
    status: int
    content_type: str | None
    headers: dict[str, str]
    body: bytes
    validation: ValidationResult | None = None

    def json(self) -> Any:
        return json.loads(self.body.decode("utf-8"))

    def text(self) -> str:
        return self.body.decode("utf-8", errors="replace")


class ApiClient:
    """Thin stdlib HTTP client that optionally checks every response against OpenAPI."""

    def __init__(
        self,
        base_url: str,
        *,
        validator: OpenApiValidator | None = None,
        timeout: float = 10.0,
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.validator = validator
        self.timeout = timeout
        self.notes: list[str] = []
        self._opener = build_opener(self.base_url)

    def request(
        self,
        method: str,
        path: str,
        *,
        json_body: Any = None,
        raw_body: bytes | None = None,
        headers: Mapping[str, str] | None = None,
        validate: bool = True,
    ) -> HttpResponse:
        if json_body is not None and raw_body is not None:
            raise ValueError("json_body und raw_body schließen sich aus.")

        req_headers = dict(headers or {})
        data = raw_body
        if json_body is not None:
            data = json.dumps(json_body).encode("utf-8")
            req_headers.setdefault("Content-Type", "application/json")

        url = f"{self.base_url}{path}"
        req = urllib.request.Request(url, data=data, headers=req_headers, method=method.upper())

        try:
            with self._opener.open(req, timeout=self.timeout) as resp:
                status = resp.status
                resp_headers = {k.lower(): v for k, v in resp.headers.items()}
                body = resp.read()
        except urllib.error.HTTPError as err:
            status = err.code
            resp_headers = {k.lower(): v for k, v in err.headers.items()}
            body = err.read()

        content_type = resp_headers.get("content-type")
        validation: ValidationResult | None = None
        if validate and self.validator is not None:
            validation = self.validator.validate_response(method, path, status, content_type, body)
            for note in validation.notes:
                self.notes.append(f"{method.upper()} {path} ({status}): {note}")

        return HttpResponse(
            method=method.upper(),
            path=path,
            status=status,
            content_type=content_type,
            headers=resp_headers,
            body=body,
            validation=validation,
        )

    def get(self, path: str, *, validate: bool = True, headers: Mapping[str, str] | None = None) -> HttpResponse:
        return self.request("GET", path, headers=headers, validate=validate)

    def post(
        self,
        path: str,
        json_body: Any = None,
        *,
        raw_body: bytes | None = None,
        validate: bool = True,
        headers: Mapping[str, str] | None = None,
    ) -> HttpResponse:
        return self.request("POST", path, json_body=json_body, raw_body=raw_body, headers=headers, validate=validate)

    def put(
        self,
        path: str,
        json_body: Any = None,
        *,
        validate: bool = True,
        headers: Mapping[str, str] | None = None,
    ) -> HttpResponse:
        return self.request("PUT", path, json_body=json_body, headers=headers, validate=validate)

    def delete(self, path: str, *, validate: bool = True, headers: Mapping[str, str] | None = None) -> HttpResponse:
        return self.request("DELETE", path, headers=headers, validate=validate)


class ApiServer:
    """Starts Tabularasa.Api on a free port with an empty SQLite file and always cleans up."""

    def __init__(
        self,
        *,
        project_path: Path | None = None,
        build: bool = True,
        startup_timeout: float = 30.0,
    ) -> None:
        self._repo_root = find_repo_root()
        self._project = (project_path or (self._repo_root / "src" / "Tabularasa.Api" / "Tabularasa.Api.csproj")).resolve()
        self._build = build
        self._startup_timeout = startup_timeout
        self._proc: subprocess.Popen[bytes] | None = None
        self._temp_dir: Path | None = None
        self._log_file: IO[bytes] | None = None
        self.base_url: str = ""

    def __enter__(self) -> ApiServer:
        self.start()
        return self

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.stop()

    def start(self) -> str:
        if self._proc is not None:
            return self.base_url

        if not self._project.is_file():
            raise FileNotFoundError(f"API-Projekt nicht gefunden: {self._project}")

        if self._build:
            build_result = subprocess.run(
                ["dotnet", "build", str(self._project), "--nologo", "-v", "quiet"],
                cwd=str(self._repo_root),
                capture_output=True,
                text=True,
                check=False,
            )
            if build_result.returncode != 0:
                detail = (build_result.stdout + "\n" + build_result.stderr).strip()
                raise RuntimeError(f"'dotnet build' fehlgeschlagen (Exit {build_result.returncode}):\n{detail}")

        port = find_free_port()
        self.base_url = f"http://127.0.0.1:{port}"
        self._temp_dir = Path(tempfile.mkdtemp(prefix="tabularasa-blackbox-"))
        db_path = self._temp_dir / "blackbox.sqlite"
        log_path = self._temp_dir / "api.log"

        env = os.environ.copy()
        env.update({
            "ASPNETCORE_ENVIRONMENT": "Development",
            "ASPNETCORE_URLS": self.base_url,
            "Database__Dialect": "Sqlite",
            "Database__ConnectionString": f"Data Source={db_path};Pooling=False",
            "Database__MigrateAtStart": "true",
            "Database__SeedAtStart": "false",
        })

        cmd = [
            "dotnet",
            "run",
            "--no-build",
            "--no-launch-profile",
            "--project",
            str(self._project),
        ]

        popen_kwargs: dict[str, Any] = {
            "cwd": str(self._repo_root),
            "env": env,
            "stdin": subprocess.DEVNULL,
        }
        if os.name == "nt":
            popen_kwargs["creationflags"] = subprocess.CREATE_NEW_PROCESS_GROUP
        else:
            popen_kwargs["start_new_session"] = True

        try:
            self._log_file = log_path.open("wb")
            self._proc = subprocess.Popen(
                cmd,
                stdout=self._log_file,
                stderr=subprocess.STDOUT,
                **popen_kwargs,
            )
            atexit.register(self.stop)
            self._wait_for_health(log_path)
            return self.base_url
        except Exception:
            self.stop()
            raise

    def stop(self) -> None:
        atexit.unregister(self.stop)
        proc = self._proc
        self._proc = None
        if proc is not None:
            terminate_process_tree(proc)

        log_file = self._log_file
        self._log_file = None
        if log_file is not None:
            try:
                log_file.close()
            except OSError:
                pass

        temp_dir = self._temp_dir
        self._temp_dir = None
        if temp_dir is not None:
            remove_tree_with_retry(temp_dir)

    def _wait_for_health(self, log_path: Path) -> None:
        assert self._proc is not None
        deadline = time.monotonic() + self._startup_timeout
        opener = build_opener(self.base_url)
        health_url = f"{self.base_url}/health"

        while time.monotonic() < deadline:
            exit_code = self._proc.poll()
            if exit_code is not None:
                logs = self._read_log_tail(log_path)
                raise RuntimeError(
                    f"Tabularasa.Api hat sich vor /health beendet (Exit {exit_code}).\nLog:\n{logs}"
                )
            try:
                with opener.open(health_url, timeout=1.0) as resp:
                    if resp.status == 200:
                        return
            except (urllib.error.URLError, OSError):
                time.sleep(0.1)

        logs = self._read_log_tail(log_path)
        raise TimeoutError(
            f"Tabularasa.Api hat unter {health_url} nach {self._startup_timeout:.0f}s nicht geantwortet.\nLog:\n{logs}"
        )

    @staticmethod
    def _read_log_tail(log_path: Path, max_chars: int = 3000) -> str:
        try:
            text = log_path.read_text(encoding="utf-8", errors="replace")
            return text[-max_chars:].strip() or "(leer)"
        except OSError:
            return "(nicht lesbar)"
