"""CLI entry point: `python -m tools.blackbox` (run tests against C# API, or diff two URLs)."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import sys
import unittest

if __package__:
    from . import diff as diff_mod
    from .server import ApiServer, find_repo_root
else:
    import diff as diff_mod
    from server import ApiServer, find_repo_root

_BLACKBOX_DIR = Path(__file__).resolve().parent


def _parse_headers(raw_headers: list[str]) -> dict[str, str]:
    parsed: dict[str, str] = {}
    for entry in raw_headers:
        if ":" not in entry:
            raise ValueError(f"Header muss die Form 'Name: Wert' haben: {entry!r}")
        name, value = entry.split(":", 1)
        parsed[name.strip()] = value.strip()
    return parsed


def _run_suite(live_only: bool, verbosity: int) -> bool:
    loader = unittest.TestLoader()
    suite = unittest.TestSuite()
    if not live_only:
        suite.addTests(loader.discover(start_dir=str(_BLACKBOX_DIR), pattern="test_blackbox.py"))
    suite.addTests(loader.discover(start_dir=str(_BLACKBOX_DIR), pattern="test_work_items.py"))
    result = unittest.TextTestRunner(verbosity=verbosity).run(suite)
    return result.wasSuccessful()


def _cmd_run(args: argparse.Namespace) -> int:
    repo_root = find_repo_root()
    openapi_path = Path(args.openapi).resolve() if args.openapi else repo_root / "openapi" / "tabularasa.json"
    project_path = Path(args.project).resolve() if args.project else repo_root / "src" / "Tabularasa.Api" / "Tabularasa.Api.csproj"
    verbosity = 2 if args.verbose else 1

    old_env = {
        key: os.environ.get(key)
        for key in ("TABULARASA_API_URL", "TABULARASA_OPENAPI_PATH", "TABULARASA_SHOW_NOTES", "TABULARASA_EMPTY_DB")
    }
    os.environ["TABULARASA_OPENAPI_PATH"] = str(openapi_path)
    os.environ["TABULARASA_SHOW_NOTES"] = "1" if args.show_notes else "0"

    try:
        if args.url:
            os.environ["TABULARASA_API_URL"] = args.url.rstrip("/")
            os.environ["TABULARASA_EMPTY_DB"] = "0"
            print(f"Prüfe laufende API unter {args.url} gegen {openapi_path.name} ...")
            ok = _run_suite(live_only=args.live_only, verbosity=verbosity)
            return 0 if ok else 1

        print("Starte Tabularasa.Api auf freiem Port mit leerer SQLite-Datei ...")
        with ApiServer(
            project_path=project_path,
            build=not args.no_build,
            startup_timeout=args.timeout,
        ) as srv:
            os.environ["TABULARASA_API_URL"] = srv.base_url
            os.environ["TABULARASA_EMPTY_DB"] = "1"
            print(f"API bereit unter {srv.base_url} (/health OK). Starte Prüfungen ...")
            ok = _run_suite(live_only=args.live_only, verbosity=verbosity)
            return 0 if ok else 1
    except KeyboardInterrupt:
        print("\nAbgebrochen. API wurde beendet.", file=sys.stderr)
        return 130
    except Exception as exc:
        print(f"Fehler: {exc}", file=sys.stderr)
        return 1
    finally:
        for key, previous in old_env.items():
            if previous is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = previous


def _cmd_diff(args: argparse.Namespace) -> int:
    try:
        requests = diff_mod.load_requests(args.requests)
        headers = _parse_headers(args.header)
    except (OSError, ValueError) as exc:
        print(f"Ungültige Eingabe: {exc}", file=sys.stderr)
        return 2

    rows = diff_mod.compare_endpoints(
        args.old_url,
        args.new_url,
        requests,
        ignore=args.ignore,
        extra_headers=headers,
        timeout=args.timeout,
    )
    print(diff_mod.format_table(rows, total_requests=len(requests), ignored=args.ignore))
    return 0 if not rows else 1


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="python -m tools.blackbox",
        description="Prüft die C#-API von außen per HTTP gegen OpenAPI oder vergleicht zwei API-Adressen (nur GET).",
    )
    sub = parser.add_subparsers(dest="command")

    run_p = sub.add_parser("run", help="C#-API auf freiem Port starten, prüfen und wieder beenden (Standard).")
    run_p.add_argument("--url", help="Bereits laufende API prüfen, statt dotnet selbst zu starten.")
    run_p.add_argument("--no-build", action="store_true", help="Kein 'dotnet build' vor dem Start ausführen.")
    run_p.add_argument("--openapi", help="Pfad zu openapi/tabularasa.json.")
    run_p.add_argument("--project", help="Pfad zur Tabularasa.Api.csproj.")
    run_p.add_argument("--timeout", type=float, default=30.0, help="Wartezeit in Sekunden auf /health (Standard: 30).")
    run_p.add_argument("--live-only", action="store_true", help="Nur die HTTP-Tests gegen WorkItems ausführen.")
    run_p.add_argument("--show-notes", action="store_true", help="Unbekannte Schema-Felder als Hinweise ausgeben.")
    run_p.add_argument("-v", "--verbose", action="store_true", help="Ausführliche unittest-Ausgabe.")
    run_p.set_defaults(func=_cmd_run)

    diff_p = sub.add_parser("diff", help="Alte und neue API mit denselben GET-Anfragen vergleichen.")
    diff_p.add_argument("old_url", help="Basis-URL der alten API (z. B. http://127.0.0.1:5001).")
    diff_p.add_argument("new_url", help="Basis-URL der neuen API (z. B. http://127.0.0.1:5002).")
    diff_p.add_argument("requests", help="Text- oder JSON-Datei mit GET-Pfaden.")
    diff_p.add_argument(
        "--ignore",
        action="append",
        default=[],
        help="Unruhiges Feld ausnehmen (Feldname wie 'createdUtc' oder Pfad wie 'items[].id'); mehrfach möglich.",
    )
    diff_p.add_argument(
        "--header",
        action="append",
        default=[],
        help="Zusätzlicher HTTP-Header 'Name: Wert'; mehrfach möglich.",
    )
    diff_p.add_argument("--timeout", type=float, default=10.0, help="Timeout je GET-Anfrage in Sekunden.")
    diff_p.set_defaults(func=_cmd_diff)

    return parser


def main(argv: list[str] | None = None) -> int:
    raw_args = list(sys.argv[1:] if argv is None else argv)
    # Default to `run` when no subcommand is given (e.g. `python -m tools.blackbox --no-build`).
    if not raw_args or raw_args[0].startswith("-") and raw_args[0] not in ("-h", "--help"):
        raw_args = ["run", *raw_args]
    parser = _build_parser()
    args = parser.parse_args(raw_args)
    if not hasattr(args, "func"):
        parser.print_help()
        return 0
    return int(args.func(args))


if __name__ == "__main__":
    raise SystemExit(main())
