#!/usr/bin/env python3
"""Fails a pull request that breaks a published OpenAPI contract, unless the break is labelled and written in the API changelog.

Every document in contracts/openapi/ is compared with the same file at the base commit (by default the merge base with origin/main).
The rules follow the direction the data travels. In what a client sends (parameters and request bodies) a change breaks when an old
request stops being accepted: a removed field or parameter, a new required one, an enum that lost a value or appeared, a tighter limit,
a changed type or format. In what a client reads (response bodies and headers) a change breaks when an old reader stops understanding
the answer: a removed field or header, a required field that became optional, a field that became nullable, an enum that gained a value.
A removed contract, path, operation or success status, a renamed operationId and a new authentication requirement break both ways.
Adding an optional request field, a response field, an operation or a contract is not a break.

A break passes only with an explicit override: the pull request carries the label in OVERRIDE_LABEL and adds an entry to
docs/en/API-CHANGELOG.md that names every contract it breaks. The policy is in docs/en/API-CHANGELOG.md.
"""
import argparse
import json
import os
import re
import subprocess
import sys

CONTRACTS = "contracts/openapi"
CHANGELOG = "docs/en/API-CHANGELOG.md"
OVERRIDE_LABEL = "api-breaking-change"
METHODS = ("get", "put", "post", "delete", "patch", "head", "options", "trace")
UPPER_BOUNDS = ("maxLength", "maximum", "maxItems", "maxProperties")
LOWER_BOUNDS = ("minLength", "minimum", "minItems", "minProperties")
COMPOSITIONS = ("allOf", "oneOf", "anyOf")
REQUEST = "request"
RESPONSE = "response"


class Finding:
    """One breaking change: the contract, where in it, and what an existing client would see go wrong."""

    def __init__(self, service, where, message):
        self.service = service
        self.where = where
        self.message = message

    def __str__(self):
        return f"{self.service} {self.where}: {self.message}"

    def __repr__(self):
        return str(self)


def resolve(doc, node):
    """Follows local $ref chains and returns the target together with the name of the last component reached."""
    name = None
    hops = 0
    while isinstance(node, dict) and "$ref" in node and hops < 32:
        ref = node["$ref"]
        if not ref.startswith("#/"):
            return node, ref
        target = doc
        for part in ref[2:].split("/"):
            part = part.replace("~1", "/").replace("~0", "~")
            target = target.get(part) if isinstance(target, dict) else None
        name = ref
        node = target
        hops += 1
    return (node if isinstance(node, dict) else {}), name


def template(path):
    return re.sub(r"\{[^}]+\}", "{}", path)


def label(value):
    return json.dumps(value, ensure_ascii=False, sort_keys=True)


def listing(values):
    return ", ".join(sorted(values))


class ContractDiff:
    """Compares one service's contract at the base with the same contract in the pull request."""

    def __init__(self, service, old, new):
        self.service = service
        self.old = old
        self.new = new
        self.findings = []
        self.ancestors = set()

    def report(self, where, message):
        self.findings.append(Finding(self.service, where, message))

    def run(self):
        new_paths = {template(path): (path, item) for path, item in self.new.get("paths", {}).items()}
        for path, old_item in self.old.get("paths", {}).items():
            match = new_paths.get(template(path))
            old_item, _ = resolve(self.old, old_item)
            if match is None:
                for method in METHODS:
                    if method in old_item:
                        self.report(f"{method.upper()} {path}", "operation removed" + self.deprecation_note(old_item[method]))
                continue
            new_path, new_item = match
            new_item, _ = resolve(self.new, new_item)
            for method in METHODS:
                if method not in old_item:
                    continue
                where = f"{method.upper()} {path}"
                if method not in new_item:
                    self.report(where, "operation removed" + self.deprecation_note(old_item[method]))
                    continue
                self.operation(where, path, new_path, old_item, new_item, method)
        return self.findings

    @staticmethod
    def deprecation_note(operation):
        if isinstance(operation, dict) and operation.get("deprecated") is True:
            return " (it was deprecated first)"
        return " (it was never marked deprecated)"

    def operation(self, where, old_path, new_path, old_item, new_item, method):
        old_op, new_op = old_item[method], new_item[method]
        if old_op.get("operationId") is not None and old_op.get("operationId") != new_op.get("operationId"):
            self.report(where, f"operationId changed from {old_op.get('operationId')} to {new_op.get('operationId')}, "
                               "which renames the generated client method")
        self.security(where, old_op, new_op)
        self.parameters(where, old_path, new_path, old_item, new_item, old_op, new_op)
        self.request_body(where, old_op, new_op)
        self.responses(where, old_op, new_op)

    def security(self, where, old_op, new_op):
        def alternatives(doc, op):
            requirement = op["security"] if "security" in op else doc.get("security", [])
            return [frozenset(entry) for entry in requirement or []]

        old_alternatives = alternatives(self.old, old_op)
        new_alternatives = alternatives(self.new, new_op)
        if not new_alternatives or frozenset() in new_alternatives:
            return
        if not old_alternatives or frozenset() in old_alternatives:
            self.report(where, "now requires authentication")
            return
        for old_set in old_alternatives:
            if not any(new_set <= old_set for new_set in new_alternatives):
                self.report(where, f"a caller authenticated with {sorted(old_set)} is no longer accepted")

    def parameters(self, where, old_path, new_path, old_item, new_item, old_op, new_op):
        old_params = self.parameter_map(self.old, old_path, old_item, old_op)
        new_params = self.parameter_map(self.new, new_path, new_item, new_op)
        for key, old_param in old_params.items():
            place = f"{where} {old_param.get('in')} parameter {old_param.get('name')}"
            new_param = new_params.get(key)
            if new_param is None:
                self.report(place, "parameter removed")
                continue
            if new_param.get("required") is True and old_param.get("required") is not True:
                self.report(place, "parameter became required")
            self.schema(place, old_param.get("schema", {}), new_param.get("schema", {}), REQUEST)
        for key, new_param in new_params.items():
            if key not in old_params and new_param.get("required") is True:
                self.report(f"{where} {new_param.get('in')} parameter {new_param.get('name')}", "new required parameter")

    @staticmethod
    def parameter_map(doc, path, item, op):
        positions = {name: index for index, name in enumerate(re.findall(r"\{([^}]+)\}", path))}
        merged = {}
        for raw in list(item.get("parameters", [])) + list(op.get("parameters", [])):
            param, _ = resolve(doc, raw)
            place, name = param.get("in"), param.get("name", "")
            if place == "path":
                key = ("path", positions.get(name, name))
            elif place == "header":
                key = ("header", name.lower())
            else:
                key = (place, name)
            merged[key] = param
        return merged

    def request_body(self, where, old_op, new_op):
        old_body, _ = resolve(self.old, old_op.get("requestBody")) if "requestBody" in old_op else (None, None)
        new_body, _ = resolve(self.new, new_op.get("requestBody")) if "requestBody" in new_op else (None, None)
        place = f"{where} request body"
        if old_body is None:
            if new_body is not None and new_body.get("required") is True:
                self.report(place, "new required request body")
            return
        if new_body is None:
            self.report(place, "request body removed")
            return
        if new_body.get("required") is True and old_body.get("required") is not True:
            self.report(place, "request body became required")
        new_content = new_body.get("content", {})
        for media, old_media in old_body.get("content", {}).items():
            if media not in new_content:
                self.report(f"{place} {media}", "media type no longer accepted")
                continue
            self.schema(f"{place} {media}", old_media.get("schema", {}), new_content[media].get("schema", {}), REQUEST)

    def responses(self, where, old_op, new_op):
        new_responses = new_op.get("responses", {})
        for status, raw_old in old_op.get("responses", {}).items():
            place = f"{where} response {status}"
            if status not in new_responses:
                if str(status).startswith("2"):
                    self.report(place, "success response removed")
                continue
            old_response, _ = resolve(self.old, raw_old)
            new_response, _ = resolve(self.new, new_responses[status])
            new_content = new_response.get("content", {})
            for media, old_media in old_response.get("content", {}).items():
                if media not in new_content:
                    self.report(f"{place} {media}", "media type no longer returned")
                    continue
                self.schema(f"{place} {media}", old_media.get("schema", {}), new_content[media].get("schema", {}), RESPONSE)
            new_headers = {name.lower(): header for name, header in new_response.get("headers", {}).items()}
            for name, raw_header in old_response.get("headers", {}).items():
                if name.lower() not in new_headers:
                    self.report(f"{place} header {name}", "response header removed")
                    continue
                old_header, _ = resolve(self.old, raw_header)
                new_header, _ = resolve(self.new, new_headers[name.lower()])
                self.schema(f"{place} header {name}", old_header.get("schema", {}), new_header.get("schema", {}), RESPONSE)

    def schema(self, where, old_raw, new_raw, direction):
        old, old_ref = resolve(self.old, old_raw)
        new, new_ref = resolve(self.new, new_raw)
        key = (old_ref, new_ref, direction) if old_ref is not None and new_ref is not None else None
        if key in self.ancestors:
            return
        if key is not None:
            self.ancestors.add(key)
        try:
            self.schema_body(where, old, new, direction)
        finally:
            self.ancestors.discard(key)

    def schema_body(self, where, old, new, direction):
        self.type_and_format(where, old, new, direction)
        self.nullability(where, old, new, direction)
        self.enum(where, old, new, direction)
        if direction == REQUEST:
            self.limits(where, old, new)
        self.properties(where, old, new, direction)
        self.items(where, old, new, direction)
        self.additional_properties(where, old, new, direction)
        self.compositions(where, old, new, direction)

    def items(self, where, old, new, direction):
        old_items, new_items = old.get("items"), new.get("items")
        if isinstance(old_items, dict) and isinstance(new_items, dict):
            self.schema(f"{where}[]", old_items, new_items, direction)
        elif direction == RESPONSE and isinstance(old_items, dict):
            self.report(where, "array items schema removed, so an item of any shape may now come back")
        elif direction == REQUEST and isinstance(new_items, dict):
            self.report(where, "array items now restricted to a schema")

    def type_and_format(self, where, old, new, direction):
        old_type, new_type = old.get("type"), new.get("type")
        if direction == REQUEST and old_type is None and new_type is not None:
            self.report(where, f"now restricted to type {new_type}")
            return
        widening = ("integer", "number") if direction == REQUEST else ("number", "integer")
        if old_type is not None and old_type != new_type and (old_type, new_type) != widening:
            self.report(where, f"type changed from {old_type} to {new_type}")
            return
        old_format, new_format = old.get("format"), new.get("format")
        allowed = ("int32", "int64") if direction == REQUEST else ("int64", "int32")
        if old_format != new_format and (old_format, new_format) != allowed:
            if direction == REQUEST and new_format is None:
                return
            if direction == RESPONSE and old_format is None:
                return
            self.report(where, f"format changed from {old_format} to {new_format}")

    def nullability(self, where, old, new, direction):
        if direction == REQUEST and old.get("nullable") is True and new.get("nullable") is not True:
            self.report(where, "no longer accepts null")
        if direction == RESPONSE and old.get("nullable") is not True and new.get("nullable") is True:
            self.report(where, "may now be null")

    def enum(self, where, old, new, direction):
        old_values = None if "enum" not in old else {label(value) for value in old["enum"]}
        new_values = None if "enum" not in new else {label(value) for value in new["enum"]}
        if direction == REQUEST and new_values is not None:
            if old_values is None:
                self.report(where, f"now restricted to the enum {listing(new_values)}")
            elif old_values - new_values:
                self.report(where, f"enum no longer accepts {listing(old_values - new_values)}")
        if direction == RESPONSE and old_values is not None:
            if new_values is None:
                self.report(where, "enum removed, so any value may now come back")
            elif new_values - old_values:
                self.report(where, f"enum may now return {listing(new_values - old_values)}")

    def limits(self, where, old, new):
        for keyword in UPPER_BOUNDS:
            if keyword in new and (keyword not in old or new[keyword] < old[keyword]):
                self.report(where, f"{keyword} tightened from {old.get(keyword)} to {new[keyword]}")
        for keyword in LOWER_BOUNDS:
            if keyword in new and (keyword not in old or new[keyword] > old[keyword]):
                self.report(where, f"{keyword} tightened from {old.get(keyword)} to {new[keyword]}")
        for keyword in ("exclusiveMinimum", "exclusiveMaximum", "uniqueItems"):
            if new.get(keyword) is True and old.get(keyword) is not True:
                self.report(where, f"{keyword} added")
        if "pattern" in new and new.get("pattern") != old.get("pattern"):
            self.report(where, f"pattern changed from {old.get('pattern')} to {new['pattern']}")

    def properties(self, where, old, new, direction):
        old_props, new_props = old.get("properties", {}), new.get("properties", {})
        old_required, new_required = set(old.get("required", [])), set(new.get("required", []))
        for name, old_prop in old_props.items():
            if name not in new_props:
                self.report(f"{where}.{name}", "field removed")
                continue
            self.schema(f"{where}.{name}", old_prop, new_props[name], direction)
        if direction == REQUEST:
            for name in sorted(new_required - old_required):
                self.report(f"{where}.{name}", "new required field" if name not in old_props else "field became required")
        else:
            for name in sorted(old_required - new_required):
                if name in new_props:
                    self.report(f"{where}.{name}", "field is no longer always returned")

    def additional_properties(self, where, old, new, direction):
        old_extra, new_extra = old.get("additionalProperties"), new.get("additionalProperties")
        if isinstance(old_extra, dict) and isinstance(new_extra, dict):
            self.schema(f"{where}{{*}}", old_extra, new_extra, direction)
        elif direction == REQUEST and new_extra is False and old_extra is not False:
            self.report(where, "no longer accepts extra fields")
        elif direction == REQUEST and isinstance(new_extra, dict):
            self.report(where, "extra fields now restricted to a schema")
        elif direction == RESPONSE and isinstance(old_extra, dict) and new_extra is not False:
            self.report(where, "additionalProperties schema removed, so an extra field of any shape may now come back")

    def compositions(self, where, old, new, direction):
        for keyword in COMPOSITIONS:
            old_list, new_list = old.get(keyword, []), new.get(keyword, [])
            if not old_list and not new_list:
                continue
            if len(old_list) != len(new_list):
                self.report(where, f"{keyword} changed from {len(old_list)} to {len(new_list)} schemas")
                continue
            for index, (old_item, new_item) in enumerate(zip(old_list, new_list)):
                self.schema(f"{where}<{keyword}[{index}]>", old_item, new_item, direction)


def compare(old_docs, new_docs):
    """Breaking changes between two sets of contracts keyed by service name."""
    findings = []
    for service in sorted(old_docs):
        if service not in new_docs:
            findings.append(Finding(service, "document", "contract removed"))
            continue
        findings.extend(ContractDiff(service, old_docs[service], new_docs[service]).run())
    return findings


def override_problems(findings, labels, changelog_added):
    """What is missing for the breaks to pass: the label, and a changelog entry added in this pull request that names each contract."""
    problems = []
    if OVERRIDE_LABEL not in labels:
        problems.append(f"the pull request does not carry the label {OVERRIDE_LABEL}")
    services = sorted({finding.service for finding in findings})
    if not changelog_added.strip():
        problems.append(f"{CHANGELOG} has no entry added by this pull request")
    else:
        for service in services:
            if not re.search(rf"(?<![\w-]){re.escape(service)}(?![\w-])", changelog_added, re.IGNORECASE):
                problems.append(f"the entry added to {CHANGELOG} does not name the {service} contract")
    return problems


def git(*args):
    return subprocess.run(["git", *args], check=True, capture_output=True, text=True).stdout


def base_documents(base):
    docs = {}
    for path in git("ls-tree", "--name-only", f"{base}:{CONTRACTS}").split():
        if path.endswith(".json"):
            docs[path[:-5]] = json.loads(git("show", f"{base}:{CONTRACTS}/{path}"))
    return docs


def head_documents():
    docs = {}
    if os.path.isdir(CONTRACTS):
        for path in sorted(os.listdir(CONTRACTS)):
            if path.endswith(".json"):
                with open(os.path.join(CONTRACTS, path), encoding="utf-8") as handle:
                    docs[path[:-5]] = json.load(handle)
    return docs


def changelog_added(base):
    diff = git("diff", "--unified=0", "--no-color", base, "--", CHANGELOG)
    return "\n".join(line[1:] for line in diff.splitlines() if line.startswith("+") and not line.startswith("+++"))


def parse_labels(raw):
    return {part.strip() for part in re.split(r"[,\n]", raw or "") if part.strip()}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--base", help="commit to compare with (default: merge base of origin/main and HEAD)")
    parser.add_argument("--labels", default=os.environ.get("PR_LABELS", ""), help="comma separated pull request labels")
    args = parser.parse_args(argv)

    base = args.base or git("merge-base", "origin/main", "HEAD").strip()
    old_docs, new_docs = base_documents(base), head_documents()
    findings = compare(old_docs, new_docs)
    compared = ", ".join(sorted(set(old_docs) & set(new_docs))) or "none"
    print(f"Compared {len(old_docs)} contract(s) at {base[:12]} with the working tree: {compared}.")
    if not findings:
        print("No breaking change.")
        return 0

    print(f"{len(findings)} breaking change(s):")
    for finding in findings:
        print(f"  {finding}")
    problems = override_problems(findings, parse_labels(args.labels), changelog_added(base))
    if not problems:
        print(f"Accepted: the pull request carries {OVERRIDE_LABEL} and {CHANGELOG} records the break.")
        return 0
    print("Blocked, because:")
    for problem in problems:
        print(f"  {problem}")
    print(f"To ship a break on purpose, follow the policy in {CHANGELOG}.")
    return 1


if __name__ == "__main__":
    sys.exit(main())
