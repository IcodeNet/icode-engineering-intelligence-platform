"""Structure tests for the published artefact schemas under schemas/.

The schemas are checked against real writer output by the .NET tests (`ArtefactSchemaTests`); versions and `$id` values are checked by
check-doc-facts.py. These tests keep the files themselves well formed: every property is documented, every local reference resolves,
every required property is declared, and the top level stays open for later minor versions.
"""

import importlib.util
import json
import re
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
SCHEMAS = sorted((REPO / "schemas").glob("*.schema.json"))
SPEC = importlib.util.spec_from_file_location("check_doc_facts", REPO / ".github" / "scripts" / "check-doc-facts.py")
facts = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(facts)
SUPPORTED = {"$schema", "$id", "$defs", "$ref", "$comment", "title", "description", "type", "properties", "required", "items",
             "additionalProperties", "const", "pattern", "format"}
# Schemas that no .NET contract test reads, validated only with a full JSON Schema validator, may also use these keywords.
PYTHON_ONLY = {"controls-record.schema.json": {"allOf", "if", "then", "minItems", "maxItems", "uniqueItems"}, "repo-health-week.schema.json": {"minimum"}}


def walk(schema, path):
    """Yield (path, node) for every schema object, following properties, items, additionalProperties and $defs."""
    yield path, schema
    for name, sub in schema.get("properties", {}).items():
        yield from walk(sub, f"{path}.properties.{name}")
    for name, sub in schema.get("$defs", {}).items():
        yield from walk(sub, f"{path}.$defs.{name}")
    if isinstance(schema.get("items"), dict):
        yield from walk(schema["items"], f"{path}.items")
    if isinstance(schema.get("additionalProperties"), dict):
        yield from walk(schema["additionalProperties"], f"{path}.additionalProperties")


class ArtefactSchemaStructureTests(unittest.TestCase):
    def test_the_ten_schemas_are_published(self):
        self.assertEqual([p.name for p in SCHEMAS], ["baseline-decisions.schema.json", "baseline.schema.json", "controls-record.schema.json", "dashboard-record.schema.json", "findings.schema.json", "fix-proposals.schema.json", "fix-summary.schema.json", "repo-health-week.schema.json", "routing.schema.json", "run-summary.schema.json"])

    def test_the_decisions_schema_is_strict_for_an_entry(self):
        data = json.loads((REPO / "schemas" / "baseline-decisions.schema.json").read_text(encoding="utf-8"))
        entry = data["$defs"]["decision"]
        self.assertIs(entry["additionalProperties"], False, "a misspelt property makes the file invalid")
        self.assertEqual(entry["required"], ["fingerprint", "decision", "decidedBy", "sourceHeadSha"])
        self.assertIn("expires", entry["properties"])

    def test_each_schema_is_well_formed(self):
        for path in SCHEMAS:
            with self.subTest(schema=path.name):
                data = json.loads(path.read_text(encoding="utf-8"))
                self.assertEqual(data["$schema"], "https://json-schema.org/draft/2020-12/schema")
                self.assertEqual(data["$id"], facts.SCHEMA_ID_BASE + f"schemas/{path.name}")
                self.assertRegex(data["x-eip-schemaVersion"], r"^\d+\.\d+$")
                self.assertTrue(data["title"].startswith("EIP "))
                self.assertIn("minor version adds optional properties", data["description"])
                self.assertIs(data["additionalProperties"], True, "the top level stays open for later minor versions")
                version_property = next(k for k in data["properties"] if k.lower() == "schemaversion")
                self.assertIn(version_property, data["required"])

    def test_every_property_is_documented_and_every_keyword_is_supported(self):
        for path in SCHEMAS:
            data = json.loads(path.read_text(encoding="utf-8"))
            for where, node in walk(data, "$"):
                with self.subTest(schema=path.name, at=where):
                    allowed = SUPPORTED | PYTHON_ONLY.get(path.name, set())
                    unknown = [k for k in node if k not in allowed and not k.startswith("x-")]
                    if "$ref" in node:
                        unknown += [k for k in node if k not in ("$ref", "description", "title", "$comment")]
                    self.assertEqual(unknown, [], "the .NET contract tests read only the keywords in SUPPORTED")
                    for name, sub in node.get("properties", {}).items():
                        self.assertTrue(sub.get("description"), f"{where}.properties.{name} has no description")

    def test_references_resolve_and_required_names_are_declared(self):
        for path in SCHEMAS:
            data = json.loads(path.read_text(encoding="utf-8"))
            for where, node in walk(data, "$"):
                with self.subTest(schema=path.name, at=where):
                    if "$ref" in node:
                        match = re.fullmatch(r"#/\$defs/(\w+)", node["$ref"])
                        self.assertIsNotNone(match, node["$ref"])
                        self.assertIn(match.group(1), data.get("$defs", {}))
                    for name in node.get("required", []):
                        self.assertIn(name, node.get("properties", {}), f"required {name} is not declared")

    def test_every_definition_is_used(self):
        for path in SCHEMAS:
            data = json.loads(path.read_text(encoding="utf-8"))
            text = path.read_text(encoding="utf-8")
            for name in data.get("$defs", {}):
                with self.subTest(schema=path.name, definition=name):
                    self.assertIn(f'"#/$defs/{name}"', text)


if __name__ == "__main__":
    unittest.main()
