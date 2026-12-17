#!/usr/bin/env python3
"""Keeps card data out of the platform (docs/ESCOPO-PCI.md).

Two checks share one definition of card data with src/BuildingBlocks/Lab.SharedKernel/CardData.cs:

  * contracts: no published OpenAPI contract may name a field or parameter after a card number, a security code or track data
    (pan, cardNumber, cvv, cvc, securityCode, track1, track2, trackData, pinBlock and their variants);
  * scan: no text (a log dump, a trace export, a Kafka or event store dump) may carry a card number or track data. A card number is a
    run of 13 to 19 digits, optionally split by single spaces or hyphens, that passes the Luhn check and starts with a prefix a card
    network issues. A run glued to a letter or a digit is part of a longer token, and GUIDs, W3C traceparent headers and the values of
    trace, span and parent ids are set aside first, because hexadecimal ids are full of decimal runs. So are the names a storage engine
    gives its tables, as in collection-0-<number> and index-1-<number> in the MongoDB log, whose number is random at every start. A
    finding prints where it is and the last four digits, never the number.

Usage:
  python3 scripts/pci-scope.py                     checks every contract under contracts/openapi
  python3 scripts/pci-scope.py contracts DIR       checks the contracts under DIR
  python3 scripts/pci-scope.py scan FILE... | -    scans files, or standard input
"""
from __future__ import annotations

import glob
import json
import os
import re
import sys

FORBIDDEN = {
    "pan", "cardpan", "cardno", "cardnumber", "primaryaccountnumber",
    "cvv", "cvv2", "cvc", "cvc2", "cvn", "cardverificationvalue", "cardverificationcode", "securitycode", "cardsecuritycode",
    "track1", "track2", "trackdata", "magstripe", "magneticstripe", "pinblock",
}
FORBIDDEN_SUFFIXES = ("cardnumber", "cvv", "cvv2", "cvc", "cvc2", "securitycode", "trackdata", "pinblock")

DIGIT_RUN = re.compile(r"(?<![0-9A-Za-z])\d(?:[ -]?\d){12,18}(?![0-9A-Za-z])")
PLAIN_RUN = re.compile(r"(?<![0-9A-Za-z])\d{13,19}(?![0-9A-Za-z])")
IDENTIFIERS = re.compile(
    r"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}"
    r"|[0-9a-f]{2}-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}"
    r"|(?i:(?:trace|span|parent)[_-]?id)[\"']?\s*[:=]\s*[\"']?[0-9A-Fa-f]+"
    r"|(?<![0-9A-Za-z])(?:collection|index)-\d+--?\d+"
)
TRACK_DATA = re.compile(r"%B\d{13,19}\^|;\d{13,19}=\d{4}")


def forbidden_name(name: str) -> bool:
    normalized = re.sub(r"[^a-z0-9]", "", name.lower())
    return normalized in FORBIDDEN or normalized.endswith(FORBIDDEN_SUFFIXES)


def luhn(digits: str) -> bool:
    total = 0
    for i, ch in enumerate(reversed(digits)):
        d = int(ch)
        if i % 2 == 1:
            d = d * 2 - 9 if d > 4 else d * 2
        total += d
    return total % 10 == 0


def issued_prefix(digits: str) -> bool:
    if not 13 <= len(digits) <= 19:
        return False
    two, three, four = int(digits[:2]), int(digits[:3]), int(digits[:4])
    return (
        digits[0] == "4"
        or 51 <= two <= 55 or 2221 <= four <= 2720
        or two in (34, 37)
        or 300 <= three <= 305 or two in (36, 38, 39)
        or four == 6011 or 644 <= three <= 649 or two == 65
        or 3528 <= four <= 3589
        or two == 62
        or two in (50, 56, 57, 58)
    )


def card_numbers(text: str) -> list[str]:
    """The last four digits of every card number in the text, plus 'track' for each track data layout."""
    found = ["track" for _ in TRACK_DATA.finditer(text)]
    text = IDENTIFIERS.sub(" ", text)
    numbers = {}
    for match in list(DIGIT_RUN.finditer(text)) + list(PLAIN_RUN.finditer(text)):
        digits = re.sub(r"\D", "", match.group())
        if issued_prefix(digits) and luhn(digits):
            numbers[(match.start(), digits)] = digits[-4:]
    return found + list(numbers.values())


def contract_findings(doc, where: str = "") -> list[str]:
    findings = []

    def walk(node, path):
        if isinstance(node, dict):
            properties = node.get("properties")
            for name in properties if isinstance(properties, dict) else ():
                if forbidden_name(name):
                    findings.append(f"{path}/properties/{name}")
            if node.get("in") in ("query", "header", "path", "cookie") and isinstance(node.get("name"), str) and forbidden_name(node["name"]):
                findings.append(f"{path} parameter {node['name']}")
            for key, value in node.items():
                walk(value, f"{path}/{key}")
        elif isinstance(node, list):
            for i, value in enumerate(node):
                walk(value, f"{path}/{i}")

    walk(doc, where)
    return findings


def check_contracts(directory: str) -> list[str]:
    problems = []
    for path in sorted(glob.glob(os.path.join(directory, "*.json"))):
        service = os.path.basename(path)[:-5]
        with open(path, encoding="utf-8") as handle:
            doc = json.load(handle)
        for finding in contract_findings(doc):
            problems.append(f"{service} {finding}: card data is out of scope, accept a payment token instead")
        for last4 in card_numbers(json.dumps(doc)):
            problems.append(f"{service}: an example or default carries a card number ending {last4}")
    return problems


def scan(paths: list[str]) -> list[str]:
    problems = []
    sources = [("-", sys.stdin.read())] if paths == ["-"] else [(p, open(p, encoding="utf-8", errors="replace").read()) for p in paths]
    for name, text in sources:
        for number, line in enumerate(text.splitlines(), 1):
            for last4 in card_numbers(line):
                problems.append(f"{name}:{number}: card data ({'track data' if last4 == 'track' else 'number ending ' + last4})")
    return problems


def main(argv: list[str]) -> int:
    if argv[:1] == ["scan"]:
        problems = scan(argv[1:] or ["-"])
        what = "scanned text"
    else:
        directory = argv[1] if argv[:1] == ["contracts"] and len(argv) > 1 else "contracts/openapi"
        problems = check_contracts(directory)
        what = f"{len(glob.glob(os.path.join(directory, '*.json')))} contracts"
    for problem in problems:
        print("  FAIL", problem)
    print(f"pci scope: {len(problems)} finding(s) in {what}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
