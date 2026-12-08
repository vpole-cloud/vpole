# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import unittest

import openapi_snapshot as snapshot


class OpenApiSnapshotTests(unittest.TestCase):
    def test_an_operation_is_undeclared_only_when_its_success_response_is_an_untyped_ok(self):
        typed = {"200": {"description": "OK", "content": {"application/json": {"schema": {}}}}}
        cases = {
            ("get", "/typed"): typed,
            ("delete", "/no-content"): {"204": {"description": "No Content"}},
            ("post", "/accepted"): {"202": {"description": "Accepted"}, "400": {"description": "Bad"}},
            ("get", "/redirect"): {"302": {"description": "Found"}},
            ("get", "/untyped"): {"200": {"description": "OK"}},
            ("put", "/errors-only"): {"404": {"description": "Not Found"}},
        }
        doc = {"paths": {}}
        for (method, path), responses in cases.items():
            doc["paths"].setdefault(path, {})[method] = {"responses": responses}
        doc["paths"]["/typed"]["parameters"] = []

        self.assertEqual({"GET /untyped", "PUT /errors-only"}, snapshot.undeclared_operations(doc))

    def test_every_operation_must_declare_its_success_response(self):
        declared = {"paths": {"/a": {"get": {"responses": {"204": {"description": "No Content"}}}}}}
        snapshot.check_declarations(declared)
        undeclared = {"paths": {"/a": {"get": {"responses": {"200": {"description": "OK"}}}}}}
        with self.assertRaisesRegex(snapshot.SnapshotError, "Declare the success response.*\n  GET /a"):
            snapshot.check_declarations(undeclared)


if __name__ == "__main__":
    unittest.main()
