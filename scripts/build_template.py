#!/usr/bin/env python3
"""Copies the living area WorkItem into templates/bereich, from which `dotnet new bereich` makes a new one.

Every C# file with "WorkItem" in its name belongs to the area. `dotnet new` replaces the names, so the files are copied
as they are. The migration in the template is written by hand: an area starts with one, WorkItem has grown two.

    python scripts/build_template.py          # copy
    python scripts/build_template.py --check  # exit 1 when WorkItem and the template differ
"""
from __future__ import annotations

import pathlib
import sys

REPO = pathlib.Path(__file__).resolve().parents[1]
TEMPLATE = REPO / "templates" / "bereich"
PROJECTS = [
    "src/Tabularasa.Contracts", "src/Tabularasa.Domain", "src/Tabularasa.Application", "src/Tabularasa.Data",
    "src/Tabularasa.Api", "tests/Tabularasa.Application.Tests", "tests/Tabularasa.Data.Tests", "tests/Tabularasa.Api.Tests",
]


def area_files(root: pathlib.Path) -> dict[str, str]:
    files = (file for project in PROJECTS for file in (root / project).rglob("*WorkItem*.cs"))
    return {
        file.relative_to(root).as_posix(): file.read_text(encoding="utf-8")
        for file in files if not {"bin", "obj"} & set(file.relative_to(root).parts)
    }


def main() -> int:
    living, copied = area_files(REPO), area_files(TEMPLATE)
    different = sorted(name for name in living.keys() | copied.keys() if living.get(name) != copied.get(name))
    if "--check" in sys.argv[1:]:
        for name in different:
            print(f"differs: {name}", file=sys.stderr)
        return 1 if different else 0

    for name in different:
        target = TEMPLATE / name
        if name not in living:
            target.unlink()
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(living[name], encoding="utf-8", newline="\n")
    print(f"{len(living)} files, {len(different)} changed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
