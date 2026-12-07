# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import tempfile
import unittest
from pathlib import Path

import openapi_snapshot as snapshot


class OpenApiSnapshotTests(unittest.TestCase):
    def test_an_operation_is_undeclared_only_when_its_success_response_is_an_untyped_ok(self):
        typed = {"200": {"description": "OK", "content": {"application/json": {"schema": {}}}}}
        cases = {
            ("get", "/typed"): typed,
            ("delete", "/no-content"): {"204": {"description": "No Content"}},
            ("post", "/accepted"): {"202": {"description": "Accepted"}, "400": {"description": "Bad"}},
            ("get", "/untyped"): {"200": {"description": "OK"}},
            ("put", "/errors-only"): {"404": {"description": "Not Found"}},
        }
        doc = {"paths": {}}
        for (method, path), responses in cases.items():
            doc["paths"].setdefault(path, {})[method] = {"responses": responses}
        doc["paths"]["/typed"]["parameters"] = []

        self.assertEqual({"GET /untyped", "PUT /errors-only"}, snapshot.undeclared_operations(doc))

    def test_declarations_must_match_the_allowlist_exactly(self):
        doc = {"paths": {"/a": {"get": {"responses": {"200": {"description": "OK"}}}}}}
        snapshot.check_declarations(doc, {"GET /a"})
        with self.assertRaisesRegex(snapshot.SnapshotError, "Declare the success response.*\n  GET /a"):
            snapshot.check_declarations(doc, set())
        with self.assertRaisesRegex(snapshot.SnapshotError, "now declare it:\n  GET /b"):
            snapshot.check_declarations(doc, {"GET /a", "GET /b"})

    def test_allowlist_ignores_comments_and_blank_lines(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "allowlist.txt"
            path.write_text("# header\n\nGET /a\n  DELETE /b  \n")
            self.assertEqual({"GET /a", "DELETE /b"}, snapshot.read_allowlist(path))


if __name__ == "__main__":
    unittest.main()
