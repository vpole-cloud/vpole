#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""Keep the committed OpenAPI snapshot equal to what the server describes.

The console's UI tests validate their fake API against the snapshot, so a stale snapshot would let the
fake drift from the server. `--check` (the default) regenerates the document and fails on any
difference; `--write` updates the snapshot. Both also require every operation to declare its success
response, apart from the exact allowlist of operations that predate the rule.
"""

import argparse
import base64
import json
import os
import secrets
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SERVER = ROOT / "src/api/Pole.Server"
SNAPSHOT = ROOT / "src/api/frontend/ui-tests/openapi.json"
UNDECLARED = ROOT / "scripts/openapi_undeclared_operations.txt"
PRETTIER = ROOT / "src/api/frontend/node_modules/.bin/prettier"
METHODS = ("get", "post", "put", "patch", "delete")
NO_CONTENT = {"201", "202", "204"}


class SnapshotError(Exception):
    pass


def generation_environment(key_file):
    """Throwaway settings that only satisfy start-up validation; generation reaches no infrastructure."""
    return {
        **os.environ,
        "EnvelopeEncryption__LocalKeyFile__Keys__0__Path": str(key_file),
        "Invitations__Smtp__Host": "localhost",
        "Invitations__Smtp__From": "noreply@pole.test",
    }


def generate():
    with tempfile.TemporaryDirectory(prefix="pole-openapi-") as directory:
        directory = Path(directory)
        key_file = directory / "kek.b64"
        key_file.write_text(base64.b64encode(secrets.token_bytes(32)).decode())
        output = directory / "documents"
        # The generator target is incremental on the assembly alone; drop its record so it always runs.
        (SERVER / "obj/Pole.Server.OpenApiFiles.cache").unlink(missing_ok=True)
        result = subprocess.run(
            ["dotnet", "build", str(SERVER / "Pole.Server.csproj"), "--nologo", "-v", "q",
             "-p:OpenApiGenerateDocuments=true", f"-p:OpenApiDocumentsDirectory={output}"],
            cwd=ROOT, env=generation_environment(key_file), capture_output=True, text=True)
        documents = sorted(output.glob("*.json")) if output.exists() else []
        if result.returncode or len(documents) != 1:
            raise SnapshotError(f"OpenAPI generation failed:\n{result.stdout}\n{result.stderr}")
        return format_document(documents[0].read_text())


def format_document(text):
    result = subprocess.run([str(PRETTIER), "--stdin-filepath", "openapi.json"], input=text,
                            cwd=ROOT / "src/api/frontend", capture_output=True, text=True)
    if result.returncode:
        raise SnapshotError(f"Prettier could not format the OpenAPI document:\n{result.stderr}")
    return result.stdout


def undeclared_operations(document):
    """Operations whose only success response is the undocumented `200 OK` an untyped result produces."""
    undeclared = set()
    for path, item in document.get("paths", {}).items():
        for method, operation in item.items():
            if method not in METHODS:
                continue
            responses = operation.get("responses", {})
            success = [code for code in responses if code.startswith("2")]
            if not any(responses[code].get("content") or code in NO_CONTENT for code in success):
                undeclared.add(f"{method.upper()} {path}")
    return undeclared


def read_allowlist(path=UNDECLARED):
    lines = (line.strip() for line in path.read_text().splitlines())
    return {line for line in lines if line and not line.startswith("#")}


def check_declarations(document, allowlist):
    undeclared = undeclared_operations(document)
    new = sorted(undeclared - allowlist)
    stale = sorted(allowlist - undeclared)
    problems = []
    if new:
        problems.append("Declare the success response (Produces<T>, Produces(204) or typed results) of:\n  "
                        + "\n  ".join(new))
    if stale:
        problems.append(f"Remove from {UNDECLARED.relative_to(ROOT)} the operations that now declare it:\n  "
                        + "\n  ".join(stale))
    if problems:
        raise SnapshotError("\n".join(problems))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--write", action="store_true", help="Update the committed snapshot.")
    mode.add_argument("--check", action="store_true", help="Fail when the snapshot is stale (default).")
    args = parser.parse_args(argv)
    try:
        generated = generate()
        check_declarations(json.loads(generated), read_allowlist())
        if args.write:
            SNAPSHOT.write_text(generated)
            print(f"Updated {SNAPSHOT.relative_to(ROOT)}.")
        elif not SNAPSHOT.exists() or SNAPSHOT.read_text() != generated:
            raise SnapshotError(f"{SNAPSHOT.relative_to(ROOT)} is stale; run `python3 scripts/openapi_snapshot.py --write`.")
        else:
            print(f"{SNAPSHOT.relative_to(ROOT)} matches the server.")
    except SnapshotError as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
