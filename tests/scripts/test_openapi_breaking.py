"""Tests for scripts/openapi-breaking.py, the gate that fails a pull request on a breaking change to a published contract.

The scenario tests build a throwaway git repository with a base commit and a pull request commit and run the real script against it,
the way CI does, so a removed field or a narrowed enum must exit 1 and an additive change must exit 0.
"""
import copy
import importlib.util
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts" / "openapi-breaking.py"
REAL_CONTRACTS = ROOT / "contracts" / "openapi"

spec = importlib.util.spec_from_file_location("openapi_breaking", SCRIPT)
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


def payments_contract():
    """A small contract with a request enum, a response object and a header, in the shape the services publish."""
    return {
        "openapi": "3.0.4",
        "info": {"title": "payments", "version": "1"},
        "paths": {
            "/payments": {
                "post": {
                    "operationId": "createPayment",
                    "security": [{"Bearer": []}],
                    "parameters": [
                        {"in": "header", "name": "Idempotency-Key", "required": True, "schema": {"type": "string"}},
                    ],
                    "requestBody": {
                        "required": True,
                        "content": {"application/json": {"schema": {"$ref": "#/components/schemas/PaymentRequest"}}},
                    },
                    "responses": {
                        "201": {
                            "description": "Created",
                            "headers": {"Idempotency-Replayed": {"schema": {"type": "boolean"}}},
                            "content": {"application/json": {"schema": {"$ref": "#/components/schemas/PaymentResponse"}}},
                        },
                    },
                },
            },
            "/payments/{id}": {
                "get": {
                    "operationId": "getPayment",
                    "security": [{"Bearer": []}],
                    "parameters": [{"in": "path", "name": "id", "required": True, "schema": {"type": "string", "format": "uuid"}}],
                    "responses": {
                        "200": {"description": "OK", "content": {"application/json": {"schema": {"$ref": "#/components/schemas/PaymentResponse"}}}},
                        "404": {"description": "Not Found"},
                    },
                },
            },
        },
        "components": {
            "schemas": {
                "PaymentRequest": {
                    "type": "object",
                    "required": ["amountMinor", "method"],
                    "properties": {
                        "amountMinor": {"type": "integer", "format": "int64"},
                        "method": {"type": "string", "enum": ["card", "pix", "boleto"]},
                        "note": {"type": "string", "nullable": True},
                    },
                },
                "PaymentResponse": {
                    "type": "object",
                    "required": ["id", "status", "amountMinor"],
                    "properties": {
                        "id": {"type": "string", "format": "uuid"},
                        "status": {"type": "string", "enum": ["pending", "settled"]},
                        "amountMinor": {"type": "integer", "format": "int64"},
                        "settledAt": {"type": "string", "format": "date-time"},
                    },
                },
            },
            "securitySchemes": {"Bearer": {"type": "http", "scheme": "bearer"}},
        },
    }


def findings(old, new, service="payments"):
    return [str(finding) for finding in gate.compare({service: old}, {service: new})]


class RulesTests(unittest.TestCase):
    """Each rule on its own, against the small contract."""

    def setUp(self):
        self.old = payments_contract()
        self.new = copy.deepcopy(self.old)
        self.schemas = self.new["components"]["schemas"]

    def assertBreaks(self, fragment):
        result = findings(self.old, self.new)
        self.assertTrue(any(fragment in line for line in result), f"expected a finding with {fragment!r}, got {result}")

    def assertClean(self):
        self.assertEqual([], findings(self.old, self.new))

    def test_an_identical_contract_has_no_finding(self):
        self.assertClean()

    def test_a_removed_response_field_breaks(self):
        del self.schemas["PaymentResponse"]["properties"]["settledAt"]
        self.assertBreaks("POST /payments response 201 application/json.settledAt: field removed")
        self.assertBreaks("GET /payments/{id} response 200 application/json.settledAt: field removed")

    def test_a_removed_request_field_breaks(self):
        del self.schemas["PaymentRequest"]["properties"]["note"]
        self.assertBreaks("request body application/json.note: field removed")

    def test_a_narrowed_request_enum_breaks(self):
        self.schemas["PaymentRequest"]["properties"]["method"]["enum"] = ["card", "pix"]
        self.assertBreaks('method: enum no longer accepts "boleto"')

    def test_an_enum_added_to_a_free_request_field_breaks(self):
        self.schemas["PaymentRequest"]["properties"]["note"]["enum"] = ["a"]
        self.assertBreaks("note: now restricted to the enum")

    def test_a_widened_request_enum_passes(self):
        self.schemas["PaymentRequest"]["properties"]["method"]["enum"].append("wire")
        self.assertClean()

    def test_a_widened_response_enum_breaks(self):
        self.schemas["PaymentResponse"]["properties"]["status"]["enum"].append("refunded")
        self.assertBreaks('status: enum may now return "refunded"')

    def test_a_narrowed_response_enum_passes(self):
        self.schemas["PaymentResponse"]["properties"]["status"]["enum"] = ["settled"]
        self.assertClean()

    def test_an_added_optional_request_field_and_response_field_pass(self):
        self.schemas["PaymentRequest"]["properties"]["reference"] = {"type": "string", "nullable": True}
        self.schemas["PaymentResponse"]["properties"]["receiptCode"] = {"type": "string"}
        self.schemas["PaymentResponse"]["required"].append("receiptCode")
        self.assertClean()

    def test_an_added_required_request_field_breaks(self):
        self.schemas["PaymentRequest"]["properties"]["reference"] = {"type": "string"}
        self.schemas["PaymentRequest"]["required"].append("reference")
        self.assertBreaks("reference: new required field")

    def test_an_optional_request_field_that_becomes_required_breaks(self):
        self.schemas["PaymentRequest"]["required"].append("note")
        self.assertBreaks("note: field became required")

    def test_a_response_field_that_stops_being_required_breaks(self):
        self.schemas["PaymentResponse"]["required"].remove("status")
        self.assertBreaks("status: field is no longer always returned")

    def test_a_response_field_that_may_become_null_breaks(self):
        self.schemas["PaymentResponse"]["properties"]["amountMinor"]["nullable"] = True
        self.assertBreaks("amountMinor: may now be null")

    def test_a_request_field_that_stops_accepting_null_breaks(self):
        del self.schemas["PaymentRequest"]["properties"]["note"]["nullable"]
        self.assertBreaks("note: no longer accepts null")

    def test_a_changed_type_breaks(self):
        self.schemas["PaymentResponse"]["properties"]["amountMinor"] = {"type": "string"}
        self.assertBreaks("amountMinor: type changed from integer to string")

    def test_a_changed_format_breaks(self):
        self.schemas["PaymentResponse"]["properties"]["settledAt"]["format"] = "date"
        self.assertBreaks("settledAt: format changed from date-time to date")

    def test_a_tighter_request_limit_breaks_and_a_looser_one_passes(self):
        self.schemas["PaymentRequest"]["properties"]["note"]["maxLength"] = 140
        self.assertBreaks("note: maxLength tightened from None to 140")
        self.old = copy.deepcopy(self.new)
        self.schemas["PaymentRequest"]["properties"]["note"]["maxLength"] = 280
        self.assertClean()

    def test_a_removed_operation_breaks_and_says_whether_it_was_deprecated(self):
        del self.new["paths"]["/payments/{id}"]
        self.assertBreaks("GET /payments/{id}: operation removed (it was never marked deprecated)")
        self.old["paths"]["/payments/{id}"]["get"]["deprecated"] = True
        self.assertBreaks("GET /payments/{id}: operation removed (it was deprecated first)")

    def test_a_renamed_path_parameter_is_the_same_operation(self):
        item = self.new["paths"].pop("/payments/{id}")
        item["get"]["parameters"][0]["name"] = "paymentId"
        self.new["paths"]["/payments/{paymentId}"] = item
        self.assertClean()

    def test_a_renamed_operation_id_breaks(self):
        self.new["paths"]["/payments"]["post"]["operationId"] = "pay"
        self.assertBreaks("operationId changed from createPayment to pay")

    def test_a_new_required_parameter_breaks_and_an_optional_one_passes(self):
        parameters = self.new["paths"]["/payments/{id}"]["get"]["parameters"]
        parameters.append({"in": "query", "name": "expand", "schema": {"type": "string"}})
        self.assertClean()
        parameters.append({"in": "header", "name": "X-Tenant", "required": True, "schema": {"type": "string"}})
        self.assertBreaks("header parameter X-Tenant: new required parameter")

    def test_a_removed_success_status_breaks_and_a_removed_error_status_passes(self):
        del self.new["paths"]["/payments/{id}"]["get"]["responses"]["404"]
        self.assertClean()
        del self.new["paths"]["/payments/{id}"]["get"]["responses"]["200"]
        self.assertBreaks("response 200: success response removed")

    def test_a_removed_response_header_breaks(self):
        del self.new["paths"]["/payments"]["post"]["responses"]["201"]["headers"]["Idempotency-Replayed"]
        self.assertBreaks("header Idempotency-Replayed: response header removed")

    def test_a_new_authentication_requirement_breaks(self):
        self.old["paths"]["/payments/{id}"]["get"].pop("security")
        self.assertBreaks("GET /payments/{id}: now requires authentication")

    def test_a_removed_contract_breaks_and_a_new_one_passes(self):
        result = [str(finding) for finding in gate.compare({"payments": self.old}, {"orders": self.old})]
        self.assertEqual(["payments document: contract removed"], result)

    def test_a_recursive_schema_terminates(self):
        for doc in (self.old, self.new):
            doc["components"]["schemas"]["PaymentResponse"]["properties"]["parent"] = {"$ref": "#/components/schemas/PaymentResponse"}
        self.assertClean()

    def test_a_removed_response_items_schema_breaks(self):
        for doc in (self.old, self.new):
            doc["components"]["schemas"]["PaymentResponse"]["properties"]["tags"] = {"type": "array", "items": {"type": "string"}}
        del self.schemas["PaymentResponse"]["properties"]["tags"]["items"]
        self.assertBreaks("tags: array items schema removed")

    def test_a_request_items_schema_added_to_a_free_array_breaks(self):
        for doc in (self.old, self.new):
            doc["components"]["schemas"]["PaymentRequest"]["properties"]["tags"] = {"type": "array"}
        self.schemas["PaymentRequest"]["properties"]["tags"]["items"] = {"type": "string"}
        self.assertBreaks("tags: array items now restricted to a schema")

    def test_a_removed_response_additional_properties_schema_breaks(self):
        for doc in (self.old, self.new):
            doc["components"]["schemas"]["PaymentResponse"]["properties"]["labels"] = {
                "type": "object", "additionalProperties": {"type": "string"}}
        self.schemas["PaymentResponse"]["properties"]["labels"]["additionalProperties"] = True
        self.assertBreaks("labels: additionalProperties schema removed")
        del self.schemas["PaymentResponse"]["properties"]["labels"]["additionalProperties"]
        self.assertBreaks("labels: additionalProperties schema removed")

    def test_a_request_additional_properties_schema_added_to_a_free_object_breaks(self):
        for doc in (self.old, self.new):
            doc["components"]["schemas"]["PaymentRequest"]["properties"]["labels"] = {"type": "object"}
        self.schemas["PaymentRequest"]["properties"]["labels"]["additionalProperties"] = {"type": "string"}
        self.assertBreaks("labels: extra fields now restricted to a schema")

    def test_a_type_added_to_a_free_request_field_breaks(self):
        for doc in (self.old, self.new):
            doc["components"]["schemas"]["PaymentRequest"]["properties"]["metadata"] = {}
        self.schemas["PaymentRequest"]["properties"]["metadata"]["type"] = "integer"
        self.assertBreaks("metadata: now restricted to type integer")

    def test_a_type_added_to_a_free_response_field_passes(self):
        for doc in (self.old, self.new):
            doc["components"]["schemas"]["PaymentResponse"]["properties"]["metadata"] = {}
        self.schemas["PaymentResponse"]["properties"]["metadata"]["type"] = "integer"
        self.assertClean()


class RealContractTests(unittest.TestCase):
    """The rules on the contracts the services actually publish, so the generated shapes raise no false break."""

    def setUp(self):
        self.contracts = {path.stem: json.loads(path.read_text(encoding="utf-8")) for path in sorted(REAL_CONTRACTS.glob("*.json"))}

    def test_every_published_contract_compared_with_itself_has_no_finding(self):
        self.assertGreaterEqual(len(self.contracts), 11)
        self.assertEqual([], gate.compare(self.contracts, copy.deepcopy(self.contracts)))

    def test_a_field_removed_from_a_real_response_breaks(self):
        new = copy.deepcopy(self.contracts)
        del new["transfers"]["components"]["schemas"]["FxQuoteResponse"]["properties"]["rateMicros"]
        result = [str(finding) for finding in gate.compare(self.contracts, new)]
        self.assertIn("transfers GET /fx/quotes response 200 application/json.rateMicros: field removed", result)

    def test_items_removed_from_a_real_response_array_breaks(self):
        new = copy.deepcopy(self.contracts)
        del new["transfers"]["components"]["schemas"]["FxQuoteResponse"]["properties"]["providers"]["items"]
        result = [str(finding) for finding in gate.compare(self.contracts, new)]
        self.assertIn("transfers GET /fx/quotes response 200 application/json.providers: "
                      "array items schema removed, so an item of any shape may now come back", result)

    def test_an_optional_field_added_to_every_real_schema_passes(self):
        new = copy.deepcopy(self.contracts)
        for doc in new.values():
            for schema in doc.get("components", {}).get("schemas", {}).values():
                schema.setdefault("properties", {})["addedLater"] = {"type": "string", "nullable": True}
        self.assertEqual([], gate.compare(self.contracts, new))


class OverrideTests(unittest.TestCase):
    def setUp(self):
        self.breaks = [gate.Finding("payments", "GET /payments/{id}", "operation removed")]

    def test_the_label_and_an_entry_naming_the_contract_pass(self):
        self.assertEqual([], gate.override_problems(self.breaks, {gate.OVERRIDE_LABEL}, "### payments: GET /payments/{id} removed"))

    def test_the_label_alone_is_not_enough(self):
        problems = gate.override_problems(self.breaks, {gate.OVERRIDE_LABEL}, "")
        self.assertEqual([f"{gate.CHANGELOG} has no entry added by this pull request"], problems)

    def test_an_entry_alone_is_not_enough(self):
        problems = gate.override_problems(self.breaks, {"documentation"}, "### payments: removed")
        self.assertEqual([f"the pull request does not carry the label {gate.OVERRIDE_LABEL}"], problems)

    def test_an_entry_for_another_contract_is_not_enough(self):
        problems = gate.override_problems(self.breaks, {gate.OVERRIDE_LABEL}, "### payments-v2 and orders: removed")
        self.assertEqual([f"the entry added to {gate.CHANGELOG} does not name the payments contract"], problems)

    def test_labels_come_comma_separated_from_the_workflow(self):
        self.assertEqual({"bug", gate.OVERRIDE_LABEL}, gate.parse_labels(f"bug, {gate.OVERRIDE_LABEL}"))
        self.assertEqual(set(), gate.parse_labels(""))


class PullRequestScenarioTests(unittest.TestCase):
    """Runs the real script in a throwaway repository, with a base commit and a pull request commit on top, the way CI runs it."""

    def setUp(self):
        self.repo = pathlib.Path(tempfile.mkdtemp(prefix="openapi-gate-"))
        self.addCleanup(shutil.rmtree, self.repo, True)
        self.git("init", "-q", "-b", "main")
        (self.repo / "contracts" / "openapi").mkdir(parents=True)
        (self.repo / "docs" / "en").mkdir(parents=True)
        self.write_contract("payments", payments_contract())
        shutil.copy(REAL_CONTRACTS / "transfers.json", self.repo / "contracts" / "openapi" / "transfers.json")
        (self.repo / "docs" / "en" / "API-CHANGELOG.md").write_text("# API changelog\n", encoding="utf-8")
        self.commit("base")
        self.base = self.git("rev-parse", "HEAD").strip()

    def git(self, *args):
        env = dict(os.environ, GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_SYSTEM=os.devnull)
        command = ["git", "-c", "user.name=gate-test", "-c", "user.email=gate-test@example.invalid", "-c", "commit.gpgsign=false", *args]
        return subprocess.run(command, cwd=self.repo, env=env, check=True, capture_output=True, text=True).stdout

    def commit(self, message):
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", message)

    def contract(self, service):
        return json.loads((self.repo / "contracts" / "openapi" / f"{service}.json").read_text(encoding="utf-8"))

    def write_contract(self, service, doc):
        (self.repo / "contracts" / "openapi" / f"{service}.json").write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")

    def pull_request(self, change, labels="", changelog=None):
        doc = self.contract("payments")
        change(doc)
        self.write_contract("payments", doc)
        if changelog is not None:
            with open(self.repo / "docs" / "en" / "API-CHANGELOG.md", "a", encoding="utf-8") as handle:
                handle.write(changelog)
        self.commit("pull request")
        return subprocess.run(
            [sys.executable, str(SCRIPT), "--base", self.base, "--labels", labels],
            cwd=self.repo, capture_output=True, text=True, env=dict(os.environ, PR_LABELS=""),
        )

    def test_a_pull_request_that_removes_a_response_field_is_red(self):
        result = self.pull_request(lambda doc: doc["components"]["schemas"]["PaymentResponse"]["properties"].pop("settledAt"))
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("settledAt: field removed", result.stdout)
        self.assertIn("Blocked", result.stdout)

    def test_a_pull_request_that_narrows_a_request_enum_is_red(self):
        def narrow(doc):
            doc["components"]["schemas"]["PaymentRequest"]["properties"]["method"]["enum"] = ["card", "pix"]

        result = self.pull_request(narrow)
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("enum no longer accepts", result.stdout)

    def test_a_pull_request_that_adds_an_optional_field_is_green(self):
        def add(doc):
            doc["components"]["schemas"]["PaymentRequest"]["properties"]["reference"] = {"type": "string", "nullable": True}
            doc["components"]["schemas"]["PaymentResponse"]["properties"]["reference"] = {"type": "string", "nullable": True}

        result = self.pull_request(add)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("No breaking change.", result.stdout)

    def test_a_break_with_the_label_but_no_changelog_entry_is_red(self):
        result = self.pull_request(lambda doc: doc["paths"].pop("/payments/{id}"), labels=gate.OVERRIDE_LABEL)
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("has no entry added by this pull request", result.stdout)

    def test_a_break_with_a_changelog_entry_but_no_label_is_red(self):
        result = self.pull_request(lambda doc: doc["paths"].pop("/payments/{id}"), changelog="\n## payments\nGET /payments/{id} removed.\n")
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn(f"does not carry the label {gate.OVERRIDE_LABEL}", result.stdout)

    def test_a_break_with_the_label_and_a_changelog_entry_is_green(self):
        result = self.pull_request(
            lambda doc: doc["paths"].pop("/payments/{id}"),
            labels=f"documentation,{gate.OVERRIDE_LABEL}",
            changelog="\n## payments\nGET /payments/{id} removed after its sunset.\n",
        )
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("Accepted", result.stdout)

    def test_a_deleted_real_contract_is_red(self):
        (self.repo / "contracts" / "openapi" / "transfers.json").unlink()
        result = self.pull_request(lambda doc: None)
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("transfers document: contract removed", result.stdout)


if __name__ == "__main__":
    unittest.main()
