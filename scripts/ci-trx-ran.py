#!/usr/bin/env python3
"""Fails a test step that went green without proving anything.

`dotnet test` exits 0 when a filter matches no test and when every test it found skipped itself. For a step that exists to run one opted
in suite, such as the broker chaos tests, either case is a silent pass. This reads the TRX file the step wrote and is green only when at
least one test ran, none was skipped or left out, and none failed. A missing or unreadable file fails too, so the check cannot pass by
never having looked.
"""
import sys
import xml.etree.ElementTree as ElementTree

NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


def verdict(path):
    """The counts read from the file and the reasons the step proved nothing. No reasons means the step ran its tests."""
    try:
        root = ElementTree.parse(path).getroot()
    except (OSError, ElementTree.ParseError) as error:
        return {}, [f"cannot read {path}: {error}"]
    counters = root.find(f"{NS}ResultSummary/{NS}Counters")
    if counters is None:
        return {}, [f"{path} has no result counters"]
    counts = {name: int(counters.get(name, "0")) for name in ("total", "executed", "passed", "failed", "notExecuted")}
    outcomes = [result.get("outcome") for result in root.iter(f"{NS}UnitTestResult")]
    skipped = sum(1 for outcome in outcomes if outcome != "Passed")
    reasons = []
    if counts["executed"] == 0 or not outcomes:
        reasons.append("no test ran; the filter matched nothing or every test was left out")
    if skipped or counts["notExecuted"]:
        reasons.append(f"{max(skipped, counts['notExecuted'])} test(s) did not pass, skipped included; a skipped test proves nothing here")
    if counts["failed"]:
        reasons.append(f"{counts['failed']} test(s) failed")
    return counts, reasons


def main(arguments):
    if len(arguments) != 1:
        print("usage: ci-trx-ran.py <file.trx>", file=sys.stderr)
        return 2
    counts, reasons = verdict(arguments[0])
    if counts:
        print("  " + ", ".join(f"{name} {value}" for name, value in counts.items()))
    for reason in reasons:
        print(f"ci-trx-ran: {reason}", file=sys.stderr)
    if not reasons:
        print(f"ci-trx-ran: {counts['passed']} test(s) ran and passed")
    return 1 if reasons else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
