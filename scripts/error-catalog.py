#!/usr/bin/env python3
"""Builds the catalog of stable error codes from the C# sources and checks that the committed copies still match.

A code is any value that reaches a client as the title of an application/problem+json answer (or, in one legacy case, as its
"code" extension). The script finds every place that sets one:

  * the first argument of Error.Validation(...), Error.NotFound(...) and the other Error factories, and of new Error(...);
  * the title of Results.Problem(...) and TypedResults.Problem(...);
  * the code argument of LabRateLimiting.Retryable(status, code, ...);
  * the "code" entry of the extensions of such a problem;
  * every constant named Code or *Code whose value has the shape of a code and that the code base uses somewhere else.

An argument that is a constant is resolved to its value, and a call to a method of the same file (FrameworkProblems.CodeFor) is
resolved to every code that method returns. An argument that is neither, such as error.Code, which relays a code set elsewhere,
has to be listed in RELAYS with the number of places it is used and the reason it is safe, so a new dynamic code cannot slip in
unseen, not even in a file that already relays one. A title that is a sentence
instead of a code has to be listed in LEGACY_TITLES for the same reason. A code is domain.reason (lowercase words joined by _,
segments joined by .); the few codes that predate the domain prefix are frozen in LEGACY_FLAT, and a new one without a domain fails.

Usage:
  python3 scripts/error-catalog.py           writes contracts/errors/catalog.json, the TypeScript union and the doc tables
  python3 scripts/error-catalog.py --check   fails when any of them differs from what the sources produce
"""

from __future__ import annotations

import json
import re
import sys
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "src"
CATALOG = ROOT / "contracts" / "errors" / "catalog.json"
TYPESCRIPT = ROOT / "clients" / "typescript" / "src" / "error-codes.ts"
DOCS = {
    "pt": ROOT / "docs" / "CODIGOS-DE-ERRO.md",
    "en": ROOT / "docs" / "en" / "ERROR-CODES.md",
}
START = "<!-- error-catalog:start -->"
END = "<!-- error-catalog:end -->"

CODE = re.compile(r"^[a-z][a-z0-9_]*(?:\.[a-z0-9_]+)*$")
TEMPLATE = re.compile(r"^[a-z][a-z0-9_]*(?:\.(?:[a-z0-9_]+|\{[a-z]+\}))*$")

KIND_STATUS = {
    "Failure": 500,
    "Validation": 400,
    "NotFound": 404,
    "Conflict": 409,
    "BusinessRule": 422,
    "Unauthorized": 401,
    "Forbidden": 403,
    "TooManyRequests": 429,
    "Unavailable": 503,
}

RELAYS = {
    ("BuildingBlocks/Lab.Web/LabWebExtensions.cs", "error.Code"): (3, "ToProblem writes the code of an Error, which is cataloged where the Error is made."),
    ("BuildingBlocks/Lab.Web/RateLimiting.cs", "title"): (1, "Retryable writes the code its caller passes, which is cataloged at each call."),
    ("BuildingBlocks/Lab.Web/StoreOutcomeUnknown.cs", "code"): (1, "Picks StoreOutcomeUnknownException.Code or StoreUnavailableException.Code, both cataloged constants."),
    ("Services/Transfers/Lab.Transfers.Host/HttpAccountsGateway.cs", "code"): (2, "Relays the code the Accounts service answered, which is cataloged in Accounts."),
    ("Services/Bff/Lab.Bff.Host/BffProblems.cs", "error.Code"): (1, "Writes the code of an Error made by the session service, which is cataloged there."),
    ("Services/Transfers/Lab.Transfers.Host/TransferOpsStore.cs", "reader.GetString(2)"): (1, "Replays the code stored with the first answer to the same Idempotency-Key, which came from an Error cataloged where it was made."),
}

LEGACY_TITLES = {
    ("BuildingBlocks/Lab.Web/LabWebExtensions.cs", "Idempotency-Key header is required"): "Older than the code convention, kept so existing clients do not break.",
    ("Services/Transfers/Lab.Transfers.Host/TransfersService.cs", "Idempotency-Key must be a GUID"): "Older than the code convention, kept so existing clients do not break.",
    ("Services/Checkout/Lab.Orders.Host/OrdersService.cs", "Idempotency-Key must be a GUID"): "Older than the code convention, kept so existing clients do not break.",
    ("Services/Accounts/Lab.Accounts.Api/SeedClock.cs", "The seed clock was refused"): "The stable code of this answer is in its code extension, seed_clock.rejected.",
}

LEGACY_FLAT = {
    "queue_token_expired",
    "queue_token_invalid",
    "rate_limit_unavailable",
    "rate_limited",
    "service_saturated",
    "tenant_quota_exceeded",
    "tenant_quota_unavailable",
    "transfer_queued",
}

TYPE_DECL = re.compile(r"\b(?:class|record|struct|interface)\s+(\w+)")
CONST_DECL = re.compile(r"\bconst\s+string\s+(\w+)\s*=\s*\"([^\"]*)\"\s*;")


@dataclass
class Entry:
    statuses: set[int] = field(default_factory=set)
    sources: set[str] = field(default_factory=set)


@dataclass
class Scan:
    entries: dict[str, Entry] = field(default_factory=dict)
    problems: list[str] = field(default_factory=list)
    relays_seen: dict[tuple[str, str], int] = field(default_factory=dict)
    legacy_seen: set[tuple[str, str]] = field(default_factory=set)

    def add(self, code: str, source: str, status: int | None) -> None:
        entry = self.entries.setdefault(code, Entry())
        entry.sources.add(source)
        if status is not None:
            entry.statuses.add(status)


def strip_comments(text: str) -> str:
    """Blanks // and /* */ comments, keeping string literals and offsets intact."""
    out = []
    i, n = 0, len(text)
    while i < n:
        c = text[i]
        if text.startswith("//", i):
            j = text.find("\n", i)
            j = n if j < 0 else j
            out.append(" " * (j - i))
            i = j
        elif text.startswith("/*", i):
            j = text.find("*/", i + 2)
            j = n if j < 0 else j + 2
            out.append(re.sub(r"[^\n]", " ", text[i:j]))
            i = j
        elif c == '"' or text.startswith('$"', i) or text.startswith('@"', i):
            j = skip_string(text, i)
            out.append(text[i:j])
            i = j
        elif c == "'":
            j = skip_char(text, i)
            out.append(text[i:j])
            i = j
        else:
            out.append(c)
            i += 1
    return "".join(out)


def skip_char(text: str, i: int) -> int:
    """The offset just past the char literal that opens at i, such as '"', '\\'' or '\\u0022', so a quote inside it opens no string."""
    j = i + 1
    j += 2 if text.startswith("\\", j) else 1
    while j < len(text) and text[j] != "'":
        j += 1
    return min(j + 1, len(text))


def skip_string(text: str, i: int) -> int:
    verbatim = False
    while text[i] in "$@":
        verbatim |= text[i] == "@"
        i += 1
    if text.startswith('"""', i):
        end = text.find('"""', i + 3)
        return len(text) if end < 0 else end + 3
    i += 1
    while i < len(text):
        if text[i] == "\\" and not verbatim:
            i += 2
            continue
        if text[i] == '"':
            if verbatim and text.startswith('""', i):
                i += 2
                continue
            return i + 1
        i += 1
    return i


def call_arguments(text: str, open_paren: int) -> tuple[list[str], int]:
    """Splits the arguments of the call whose opening parenthesis is at open_paren, at top level commas."""
    depth = 0
    args, current = [], []
    i = open_paren + 1
    while i < len(text):
        c = text[i]
        if c == '"' or (c in "$@" and i + 1 < len(text) and text[i + 1] in '"$@'):
            j = skip_string(text, i)
            current.append(text[i:j])
            i = j
            continue
        if c == "'":
            j = skip_char(text, i)
            current.append(text[i:j])
            i = j
            continue
        if c in "([{":
            depth += 1
        elif c in ")]}":
            if depth == 0:
                args.append("".join(current).strip())
                return [a for a in args if a], i
            depth -= 1
        elif c == "," and depth == 0:
            args.append("".join(current).strip())
            current = []
            i += 1
            continue
        current.append(c)
        i += 1
    raise ValueError(f"unbalanced call at offset {open_paren}")


def named(args: list[str], name: str) -> str | None:
    for arg in args:
        match = re.match(rf"^{name}\s*:\s*(.+)$", arg, re.S)
        if match:
            return match.group(1).strip()
    return None


def literal(expression: str) -> str | None:
    match = re.fullmatch(r'\$?"([^"\\]*)"', expression.strip())
    return match.group(1) if match else None


def status_of(expression: str | None) -> int | None:
    if not expression:
        return None
    match = re.search(r"Status(\d{3})", expression)
    return int(match.group(1)) if match else None


class Sources:
    def __init__(self, root: Path):
        self.files: dict[str, str] = {}
        for path in sorted(root.rglob("*.cs")):
            parts = set(path.relative_to(root).parts)
            if "obj" in parts or "bin" in parts:
                continue
            self.files[path.relative_to(root).as_posix()] = strip_comments(path.read_text(encoding="utf-8"))
        self.consts: dict[str, list[tuple[str, str, str]]] = {}
        for rel, text in self.files.items():
            for match in CONST_DECL.finditer(text):
                owners = [m.group(1) for m in TYPE_DECL.finditer(text, 0, match.start())]
                owner = owners[-1] if owners else ""
                self.consts.setdefault(match.group(1), []).append((rel, owner, match.group(2)))
        self.all_text = "\n".join(self.files.values())

    def resolve(self, expression: str, rel: str) -> list[str] | None:
        """The code values an argument stands for, or None when it is not a literal, a constant or a local method call."""
        expression = expression.strip()
        value = literal(expression)
        if value is not None:
            return [value]
        qualified = re.fullmatch(r"(?:(\w+)\.)?(\w+)", expression)
        if qualified:
            owner, name = qualified.groups()
            candidates = self.consts.get(name, [])
            if owner:
                candidates = [c for c in candidates if c[1] == owner]
            else:
                local = [c for c in candidates if c[0] == rel]
                candidates = local or candidates
            values = {c[2] for c in candidates}
            if len(values) == 1:
                return [values.pop()]
            if len(values) > 1:
                raise ValueError(f"{rel}: {expression} names {len(values)} different constants; qualify it")
            return None
        call = re.fullmatch(r"(\w+)\(.*\)", expression, re.S)
        if call:
            return self.method_codes(call.group(1), rel)
        return None

    def method_codes(self, method: str, rel: str) -> list[str] | None:
        text = self.files[rel]
        match = re.search(rf"\b{method}\s*\([^)]*\)\s*=>", text)
        if not match:
            return None
        end = text.find(";", match.end())
        body = text[match.end():end]
        codes = [m.group(1) for m in re.finditer(r'\$?"([^"]*)"', body)]
        for name in re.findall(r"=>\s*(\w+)\s*,", body):
            resolved = self.resolve(name, rel)
            codes.extend(resolved or [])
        return codes or None


def switch_statuses(text: str) -> dict[str, int]:
    """Status of each constant a switch arm maps from a status, as FrameworkProblems.CodeFor does."""
    return {m.group(2): int(m.group(1)) for m in re.finditer(r"StatusCodes\.Status(\d{3})\w*\s*=>\s*(\w+)\s*,", text)}


def scan(
    root: Path = SRC,
    relays: dict = RELAYS,
    legacy_titles: dict = LEGACY_TITLES,
    legacy_flat: set[str] = LEGACY_FLAT,
) -> Scan:
    sources = Sources(root)
    result = Scan()

    def take(expression: str, rel: str, status: int | None, line: int) -> None:
        values = sources.resolve(expression, rel)
        if values is None:
            key = (rel, expression.strip())
            if key in relays:
                result.relays_seen[key] = result.relays_seen.get(key, 0) + 1
                return
            result.problems.append(f"{rel}:{line}: the code {expression.strip()!r} is not a literal or a constant; make it one or add it to RELAYS")
            return
        arms = switch_statuses(sources.files[rel])
        for value in values:
            if CODE.match(value) or ("{" in value and TEMPLATE.match(value)):
                arm = next((s for n, s in arms.items() if sources.resolve(n, rel) == [value]), None)
                result.add(value, rel, status if status is not None else arm)
            elif (rel, value) in legacy_titles:
                result.legacy_seen.add((rel, value))
            else:
                result.problems.append(f"{rel}:{line}: {value!r} is not a stable code (lowercase words joined by _ and .)")

    for rel, text in sources.files.items():
        def line_of(offset: int, text: str = text) -> int:
            return text.count("\n", 0, offset) + 1

        for match in re.finditer(r"\bError\.(\w+)\s*\(", text):
            kind = match.group(1)
            if kind not in KIND_STATUS:
                continue
            args, close = call_arguments(text, match.end() - 1)
            override = re.match(r"\s*\.ToProblem\(\s*(StatusCodes\.Status\d{3}\w*)", text[close + 1:])
            status = status_of(override.group(1)) if override else KIND_STATUS[kind]
            if args:
                take(args[0], rel, status, line_of(match.start()))

        for match in re.finditer(r"\bnew\s+Error\s*\(", text):
            args, _ = call_arguments(text, match.end() - 1)
            kind = next((k for a in args for k in re.findall(r"ErrorType\.(\w+)", a)), "Failure")
            take(args[0], rel, KIND_STATUS.get(kind), line_of(match.start()))

        for match in re.finditer(r"\b(?:Typed)?Results\.Problem\s*\(", text):
            args, _ = call_arguments(text, match.end() - 1)
            title = named(args, "title")
            if title is None:
                result.problems.append(f"{rel}:{line_of(match.start())}: Results.Problem without a title answers a reason phrase, not a code")
                continue
            status = status_of(named(args, "statusCode"))
            take(title, rel, status, line_of(match.start()))
            for extension in re.finditer(r'\["code"\]\s*=\s*("[^"]*")', named(args, "extensions") or ""):
                take(extension.group(1), rel, status, line_of(match.start()))

        for match in re.finditer(r"\bRetryable\s*\(", text):
            if re.search(r"\bstatic\s+IResult\s+$", text[max(0, match.start() - 40):match.start()]):
                continue
            args, _ = call_arguments(text, match.end() - 1)
            if len(args) >= 2:
                take(args[1], rel, status_of(args[0]), line_of(match.start()))

    for name, declarations in sources.consts.items():
        if name != "Code" and not name.endswith("Code"):
            continue
        for rel, owner, value in declarations:
            if not CODE.match(value) or not ("." in value or "_" in value):
                continue
            local = len(re.findall(rf"(?<![\w.]){name}\b", sources.files[rel])) - 1
            qualified = len(re.findall(rf"\b{owner}\.{name}\b", sources.all_text))
            if local + qualified > 0:
                arms = switch_statuses(sources.files[rel])
                result.add(value, rel, arms.get(name))

    for code in sorted(result.entries):
        if "." not in code and code not in legacy_flat:
            result.problems.append(f"{code} has no domain; name it domain.reason, for example transfer.{code}")
    for code in sorted(legacy_flat - set(result.entries)):
        result.problems.append(f"LEGACY_FLAT lists {code} but no code answers it any more; remove the entry")
    for key, (uses, _) in relays.items():
        seen = result.relays_seen.get(key, 0)
        if seen == 0:
            result.problems.append(f"RELAYS lists {key} but the sources no longer have it; remove the entry")
        elif seen != uses:
            result.problems.append(f"RELAYS allows {uses} use(s) of {key} but the sources have {seen}; review each one and update the count")
    for key in legacy_titles:
        if key not in result.legacy_seen:
            result.problems.append(f"LEGACY_TITLES lists {key} but the sources no longer have it; remove the entry")
    return result


def service_of(source: str) -> str:
    parts = source.split("/")
    return "shared" if parts[0] == "BuildingBlocks" else parts[1].lower()


def catalog(result: Scan, legacy_flat: set[str] = LEGACY_FLAT) -> dict:
    codes = []
    for code in sorted(result.entries):
        entry = result.entries[code]
        item = {
            "code": code,
            "status": sorted(entry.statuses),
            "services": sorted({service_of(s) for s in entry.sources}),
            "sources": sorted(f"src/{s}" for s in entry.sources),
        }
        if "{" in code:
            item["template"] = True
        if code in legacy_flat:
            item["legacy"] = True
        codes.append(item)
    return {
        "description": "Every stable error code a service can answer, as the title of an application/problem+json body. Generated by scripts/error-catalog.py from src/; do not edit by hand.",
        "codes": codes,
    }


PLACEHOLDERS = {
    "status": ("${number}", r"\d{3}"),
}


def placeholder(name: str) -> tuple[str, str]:
    """The TypeScript template type and the pattern that a placeholder such as {status} stands for."""
    return PLACEHOLDERS.get(name, ("${string}", "[a-z0-9_]+"))


def template_type(code: str) -> str:
    """http.{status} becomes `http.${number}`, a type every concrete code of the template satisfies."""
    return "`" + re.sub(r"\{(\w+)\}", lambda m: placeholder(m.group(1))[0], code) + "`"


def template_pattern(code: str) -> str:
    """http.{status} becomes /^http\\.\\d{3}$/, which accepts http.408 and refuses the template itself."""
    parts = re.split(r"(\{\w+\})", code)
    body = "".join(placeholder(p[1:-1])[1] if p.startswith("{") else re.escape(p) for p in parts)
    return f"/^{body}$/"


def typescript(data: dict) -> str:
    codes = [c["code"] for c in data["codes"] if not c.get("template")]
    templates = [c["code"] for c in data["codes"] if c.get("template")]
    union = " | ".join(["(typeof errorCodes)[number]", *[template_type(t) for t in templates]])
    lines = [
        "/** Generated by scripts/error-catalog.py from contracts/errors/catalog.json. Do not edit by hand. */",
        "export const errorCodes = [",
        *[f'  "{c}",' for c in codes],
        "] as const;",
        "",
        "/** Codes with a placeholder, such as http.{status}: a service answers each with the placeholder filled in, for example http.408. */",
        "export const errorCodeTemplates = [",
        *[f'  "{t}",' for t in templates],
        "] as const;",
        "",
        "/** A stable error code: the title of an application/problem+json answer from any service. */",
        f"export type ErrorCode = {union};",
        "",
        "const known: ReadonlySet<string> = new Set(errorCodes);",
        "",
        "const templatePatterns: readonly RegExp[] = [",
        *[f"  {template_pattern(t)}," for t in templates],
        "];",
        "",
        "/** True when the value is a code of the catalog, or fills in one of its templates, so a client can branch on it with a typed switch. */",
        "export const isErrorCode = (value: unknown): value is ErrorCode =>",
        "  typeof value === \"string\" && (known.has(value) || templatePatterns.some((pattern) => pattern.test(value)));",
        "",
    ]
    return "\n".join(lines)


HEADERS = {
    "pt": ("Código", "HTTP", "Serviços", "Onde nasce"),
    "en": ("Code", "HTTP", "Services", "Where it comes from"),
}


def table(data: dict, language: str) -> str:
    code, status, services, origin = HEADERS[language]
    rows = [f"| {code} | {status} | {services} | {origin} |", "|---|---|---|---|"]
    for entry in data["codes"]:
        statuses = ", ".join(str(s) for s in entry["status"]) or "-"
        files = "<br>".join(f"`{s}`" for s in entry["sources"])
        rows.append(f"| `{entry['code']}` | {statuses} | {', '.join(entry['services'])} | {files} |")
    return "\n".join(rows)


def with_table(document: str, generated: str) -> str:
    start, end = document.find(START), document.find(END)
    if start < 0 or end < start:
        raise ValueError(f"the page has no {START} ... {END} block")
    return document[: start + len(START)] + "\n" + generated + "\n" + document[end:]


def outputs(data: dict) -> dict[Path, str]:
    files = {
        CATALOG: json.dumps(data, indent=2, ensure_ascii=False) + "\n",
        TYPESCRIPT: typescript(data),
    }
    for language, path in DOCS.items():
        files[path] = with_table(path.read_text(encoding="utf-8"), table(data, language))
    return files


def main(argv: list[str]) -> int:
    check = "--check" in argv
    result = scan(SRC, RELAYS, LEGACY_TITLES, LEGACY_FLAT)
    if result.problems:
        for problem in result.problems:
            print(f"error-catalog: {problem}", file=sys.stderr)
        return 1

    data = catalog(result, LEGACY_FLAT)
    if not check:
        for path, content in outputs(data).items():
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content, encoding="utf-8")
        print(f"error-catalog: {len(data['codes'])} codes written")
        return 0

    failed = False
    committed = json.loads(CATALOG.read_text(encoding="utf-8")) if CATALOG.exists() else {"codes": []}
    listed = {c["code"] for c in committed["codes"]}
    thrown = {c["code"] for c in data["codes"]}
    for code in sorted(thrown - listed):
        print(f"error-catalog: {code} is answered by the code but missing from the catalog", file=sys.stderr)
        failed = True
    for code in sorted(listed - thrown):
        print(f"error-catalog: {code} is in the catalog but no code answers it any more", file=sys.stderr)
        failed = True
    for path, content in outputs(data).items():
        if not path.exists() or path.read_text(encoding="utf-8") != content:
            print(f"error-catalog: {path.relative_to(ROOT)} is out of date", file=sys.stderr)
            failed = True
    if failed:
        print("error-catalog: run python3 scripts/error-catalog.py (make error-catalog) and commit the result", file=sys.stderr)
        return 1
    print(f"error-catalog: {len(data['codes'])} codes, catalog, client union and docs are current")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
