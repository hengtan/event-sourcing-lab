#!/usr/bin/env python3
"""Fails when a published contract is not enough for a generated client to call the service without hand-written glue."""
import glob
import importlib.util
import json
import os
import re
import sys

_pci_spec = importlib.util.spec_from_file_location("pci_scope", os.path.join(os.path.dirname(os.path.abspath(__file__)), "pci-scope.py"))
pci_scope = importlib.util.module_from_spec(_pci_spec)
_pci_spec.loader.exec_module(pci_scope)

problems = []
seen_ids = {}
operations = 0
WRITES = {"post", "put", "patch", "delete"}
METHODS = WRITES | {"get"}
BODYLESS_OK = {"202", "204"}


NATURALLY_IDEMPOTENT = {
    "identity": {
        "register", "login", "refreshSession", "enrollTotp", "confirmTotp", "confirmEmail", "resendConfirmation",
        "requestPasswordReset", "resetPassword",
    },
    "accounts": {"completeKycUpload"},
    "bff": {"bffLogin"},
}


def fail(service, where, message):
    problems.append(f"{service} {where}: {message}")


def refs(node):
    if isinstance(node, dict):
        if "$ref" in node:
            yield node["$ref"]
        for value in node.values():
            yield from refs(value)
    elif isinstance(node, list):
        for value in node:
            yield from refs(value)


def idempotent(op, params, schemas):
    if params.get(("header", "Idempotency-Key"), {}).get("required") is True:
        return True
    ref = op.get("requestBody", {}).get("content", {}).get("application/json", {}).get("schema", {}).get("$ref", "")
    return "reference" in schemas.get(ref.split("/")[-1], {}).get("required", [])


for path in sorted(glob.glob("contracts/openapi/*.json")):
    service = os.path.basename(path)[:-5]
    doc = json.load(open(path))
    schemas = doc.get("components", {}).get("schemas", {})

    if doc.get("servers"):
        fail(service, "document", "must not carry a servers block, the client chooses the base URL")
    for ref in set(refs(doc)):
        if ref.startswith("#/components/schemas/") and ref.split("/")[-1] not in schemas:
            fail(service, "document", f"dangling reference {ref}")

    for route, item in doc["paths"].items():
        for method, op in item.items():
            if method not in METHODS:
                continue
            operations += 1
            where = f"{method.upper()} {route}"
            op_id = op.get("operationId")
            if not op_id or not re.fullmatch(r"[a-z][A-Za-z0-9]*", op_id):
                fail(service, where, "needs a camelCase operationId")
            elif op_id in seen_ids and route != "/health":
                fail(service, where, f"operationId '{op_id}' already used by {seen_ids[op_id]}")
            else:
                seen_ids[op_id] = f"{service} {where}"

            params = {(p["in"], p["name"]): p for p in op.get("parameters", [])}
            if ("header", "X-Correlation-Id") not in params:
                fail(service, where, "must advertise the X-Correlation-Id header")

            admin = route.startswith("/admin/")
            if admin and params.get(("header", "X-Admin-Key"), {}).get("required") is not True:
                fail(service, where, "an admin operation must require the X-Admin-Key header")
            natural = op_id in NATURALLY_IDEMPOTENT.get(service, set())
            if method == "post" and not admin and not natural and not idempotent(op, params, schemas):
                fail(service, where, "a POST must require the Idempotency-Key header or a required reference in its body")

            if method in {"post", "put"}:
                body = op.get("requestBody")
                if body and not body.get("content", {}).get("application/json", {}).get("schema"):
                    fail(service, where, "request body has no schema")

            responses = op.get("responses", {})
            success = [code for code in responses if code.startswith("2")]
            if not success:
                fail(service, where, "declares no 2xx response")
            for code in success:
                content = responses[code].get("content", {})
                typed = any(media.get("schema") for media in content.values())
                if not typed and code not in BODYLESS_OK and route != "/health":
                    fail(service, where, f"{code} response has no typed body")

            if route != "/health":
                if "429" not in responses or "Retry-After" not in responses["429"].get("headers", {}):
                    fail(service, where, "must document 429 with a Retry-After header")
                if params.get(("header", "Idempotency-Key"), {}).get("required") is True and (
                    "503" not in responses or "Retry-After" not in responses["503"].get("headers", {})
                ):
                    fail(service, where, "a write must document 503 with a Retry-After header")

            default = responses.get("default", {}).get("content", {}).get("application/problem+json", {}).get("schema")
            if not default:
                fail(service, where, "needs a default problem+json response so errors are typed")

COMPOSE_NO_CUSTOMER_TOKENS = {"agenttools"}


def compose_revocation():
    text = open("infra/docker-compose.yml").read()
    anchor = re.search(r"^x-checkout: &checkout\n(.*?)^services:", text, re.S | re.M)
    anchor_text = anchor.group(1) if anchor else ""
    body = text[text.index("\nservices:") :]
    for match in re.finditer(r"^  ([a-z][a-z0-9-]*):\n(.*?)(?=^  [a-z][a-z0-9-]*:\n|^volumes:)", body, re.S | re.M):
        name, block = match.groups()
        block = block + (anchor_text if "<<: *checkout" in block else "")
        if "Auth__SigningKey" not in block or name in COMPOSE_NO_CUSTOMER_TOKENS:
            continue
        if "Auth__Revocation__ConnectionString" not in block and "Mongo__ConnectionString" not in block:
            problems.append(f"compose {name}: validates customer tokens but has no shared revocation list (Auth__Revocation__ConnectionString)")


compose_revocation()
problems.extend(pci_scope.check_contracts("contracts/openapi"))

if operations == 0:
    problems.append("no contract found under contracts/openapi")

print(f"{operations} operations in {len(glob.glob('contracts/openapi/*.json'))} contracts")
for problem in problems:
    print("  FAIL", problem)
sys.exit(1 if problems else 0)
