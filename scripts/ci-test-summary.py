#!/usr/bin/env python3
"""Writes the test results and the line coverage of a CI job as Markdown, for the job summary.

Usage: ci-test-summary.py [--skips names|count] TITLE DIRECTORY [DIRECTORY ...]

Each directory is one suite and is named after its last path segment. Inside it the script reads every TRX file `dotnet test --logger trx`
wrote and every `coverage.cobertura.xml` the `XPlat Code Coverage` collector wrote, at any depth, and prints one row per test assembly:
total, passed, failed, skipped and time. Below come the failed tests with the first line of their message, the skipped tests, and line
and branch coverage per assembly.

A skipped test is not a passing test, so the integration jobs list each skipped one by name. The unit job runs the whole solution on a
runner without the stack, where every test that needs real infrastructure skips itself on purpose, so it passes `--skips count` and the
summary keeps the count without burying the failures under that list.

Coverage is merged per assembly as a union: a line counts as covered when any report of the suite saw it run, and a branch point keeps
the highest number of covered branches any report saw. A line is known by the absolute path of its file and its number. The `filename`
of a Cobertura class is relative to a `<source>` root the collector picks per report (the repository, `src/` or a deeper folder,
depending on which projects the test assembly loads), so the same file arrives under different names in different reports; joining
each name with its root gives every report the same key for the same line. The collector also writes each report twice (once in a GUID
folder and once under the TRX run folder), and with one key per line the copy adds nothing. Generated code under an `obj/` folder is
left out, because it measures the code generators, not the code of the lab. The numbers are a report of what the job ran, never a
threshold.

The script only reports. It always exits 0 on valid arguments, because the `dotnet test` step already decided whether the job is red,
and a report that failed the job would hide the real failure behind its own.
"""
import pathlib
import posixpath
import re
import sys
import xml.etree.ElementTree as ElementTree
from datetime import datetime

NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
MAX_LISTED = 25
SKIPPED = ("NotExecuted", "Inconclusive", "Pending", "Disconnected", "Warning")


def moment(value):
    """A TRX timestamp, which carries seven fractional digits that Python does not read, as a datetime."""
    if not value:
        return None
    try:
        return datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", value))
    except ValueError:
        return None


def cell(text):
    """Text that can sit inside a Markdown table cell."""
    return " ".join(str(text).split()).replace("|", "/")


def read_trx(path):
    """The counts, the failed tests and the skipped tests of one TRX file, or None when it cannot be read."""
    try:
        root = ElementTree.parse(path).getroot()
    except (OSError, ElementTree.ParseError):
        return None
    counters = root.find(f"{NS}ResultSummary/{NS}Counters")
    count = (lambda key: int(counters.get(key, "0"))) if counters is not None else (lambda key: 0)
    code_bases = sorted({method.get("codeBase") for method in root.iter(f"{NS}TestMethod") if method.get("codeBase")})
    assembly = pathlib.PurePath(code_bases[0].replace("\\", "/")).stem if code_bases else path.stem
    times = root.find(f"{NS}Times")
    start = moment(times.get("start")) if times is not None else None
    finish = moment(times.get("finish")) if times is not None else None
    failed, skipped = [], []
    for result in root.iter(f"{NS}UnitTestResult"):
        outcome = result.get("outcome", "")
        name = result.get("testName", "?")
        if outcome in ("Failed", "Error", "Timeout", "Aborted"):
            message = result.find(f"{NS}Output/{NS}ErrorInfo/{NS}Message")
            lines = (message.text or "").strip().splitlines() if message is not None else []
            failed.append((name, lines[0] if lines else outcome))
        elif outcome in SKIPPED:
            skipped.append(name)
    return {
        "assembly": assembly,
        "total": count("total"),
        "passed": count("passed"),
        "failed": max(count("failed") + count("error") + count("timeout") + count("aborted"), len(failed)),
        "skipped": max(count("notExecuted") + count("inconclusive") + count("pending") + count("disconnected") + count("warning"), len(skipped)),
        "seconds": (finish - start).total_seconds() if start and finish else 0.0,
        "failed_tests": failed,
        "skipped_tests": skipped,
    }


def source_file(roots, filename):
    """The absolute path of a Cobertura `filename`, joined with the `<source>` root it is relative to.

    A report with one root, which is what the collector writes for the lab, needs no look at the disk. A report with several roots names
    each file relative to one of them; the root under which the file exists wins, and the first root stands in when the file is not on
    this machine, as when the reports are read after the run."""
    name = filename.replace("\\", "/")
    if not roots or posixpath.isabs(name):
        return posixpath.normpath(name) if name else name
    joined = [posixpath.normpath(posixpath.join(root.replace("\\", "/"), name)) for root in roots]
    if len(joined) == 1:
        return joined[0]
    return next((path for path in joined if pathlib.Path(path).is_file()), joined[0])


def generated(path):
    """Whether a source file was written by a generator into an `obj/` folder during the build."""
    return "obj" in path.split("/")[:-1]


def read_coverage(path, merged):
    """Adds one Cobertura report to `merged`: assembly -> (absolute file, line) -> [hit, covered branches, branches]."""
    try:
        root = ElementTree.parse(path).getroot()
    except (OSError, ElementTree.ParseError):
        return False
    roots = [source.text.strip() for source in root.findall("sources/source") if source.text and source.text.strip()]
    for package in root.iter("package"):
        lines = merged.setdefault(package.get("name", "?"), {})
        for cls in package.iter("class"):
            file = source_file(roots, cls.get("filename", ""))
            if generated(file):
                continue
            for line in cls.findall("lines/line"):
                key = (file, line.get("number", ""))
                entry = lines.setdefault(key, [False, 0, 0])
                entry[0] = entry[0] or int(line.get("hits", "0")) > 0
                found = re.search(r"\((\d+)/(\d+)\)", line.get("condition-coverage") or "")
                if line.get("branch") == "True" and found:
                    entry[1] = max(entry[1], int(found.group(1)))
                    entry[2] = max(entry[2], int(found.group(2)))
    return True


def percent(covered, valid):
    return f"{100.0 * covered / valid:.1f}%" if valid else "n/a"


def render(title, directories, skips="names"):
    out = [f"## {title}", ""]
    rows, failures, skipped_tests, coverage_rows = [], [], [], []
    skipped_total = 0
    for directory in directories:
        suite = directory.name
        runs = [run for run in (read_trx(path) for path in sorted(directory.rglob("*.trx"))) if run] if directory.is_dir() else []
        if not runs:
            rows.append(f"| {cell(suite)} | | no results | | | | | |")
        for run in runs:
            status = "failed" if run["failed"] else ("passed, with skips" if run["skipped"] else "passed")
            rows.append(f"| {cell(suite)} | {cell(run['assembly'])} | {status} | {run['total']} | {run['passed']} | {run['failed']} | {run['skipped']} | {run['seconds']:.1f} s |")
            failures += [(suite, name, message) for name, message in run["failed_tests"]]
            skipped_tests += [(suite, name) for name in run["skipped_tests"]]
            skipped_total += run["skipped"]
        merged = {}
        if directory.is_dir():
            for path in sorted(directory.rglob("coverage.cobertura.xml")):
                read_coverage(path, merged)
        for assembly, lines in sorted(merged.items()):
            covered = sum(1 for hit, _, _ in lines.values() if hit)
            branches_covered = sum(entry[1] for entry in lines.values())
            branches = sum(entry[2] for entry in lines.values())
            coverage_rows.append(f"| {cell(suite)} | {cell(assembly)} | {percent(covered, len(lines))} | {covered} of {len(lines)} | {percent(branches_covered, branches)} |")

    out += ["| Suite | Assembly | Result | Total | Passed | Failed | Skipped | Time |", "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |", *rows, ""]
    if failures:
        out += ["### Failed tests", "", "| Suite | Test | First line of the message |", "| --- | --- | --- |"]
        out += [f"| {cell(suite)} | `{cell(name)}` | {cell(message)} |" for suite, name, message in failures[:MAX_LISTED]]
        if len(failures) > MAX_LISTED:
            out.append(f"| | and {len(failures) - MAX_LISTED} more | |")
        out.append("")
    if skipped_total and skips == "count":
        out += ["### Skipped tests", "", f"{skipped_total} tests skipped themselves. This job runs without the infrastructure, so every test that needs it skips here and runs in an integration job, whose summary names each one that still skips.", ""]
    elif skipped_total:
        out += ["### Skipped tests", "", "A skipped test is not a passing test, so each one is named here.", ""]
        out += [f"- {cell(suite)}: `{cell(name)}`" for suite, name in skipped_tests[:MAX_LISTED]]
        if len(skipped_tests) > MAX_LISTED:
            out.append(f"- and {len(skipped_tests) - MAX_LISTED} more")
        out.append("")
    if coverage_rows:
        out += ["### Line coverage", "", "| Suite | Assembly | Lines | Covered | Branches |", "| --- | --- | ---: | ---: | ---: |", *coverage_rows, ""]
    else:
        out += ["No coverage report was found.", ""]
    return "\n".join(out)


def main(arguments):
    skips = "names"
    if arguments[:1] and arguments[0].startswith("--skips"):
        option = arguments.pop(0)
        value = option.split("=", 1)[1] if "=" in option else (arguments.pop(0) if arguments else "")
        if value not in ("names", "count"):
            print("ci-test-summary: --skips takes names or count", file=sys.stderr)
            return 2
        skips = value
    if len(arguments) < 2:
        print("usage: ci-test-summary.py [--skips names|count] TITLE DIRECTORY [DIRECTORY ...]", file=sys.stderr)
        return 2
    print(render(arguments[0], [pathlib.Path(directory) for directory in arguments[1:]], skips))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
