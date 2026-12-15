#!/usr/bin/env python3
"""Fails when a test project has tests that need the real infrastructure but no CI integration job runs it.

The unit job runs the whole solution on a runner without the stack, where those tests skip themselves. Only the integration jobs, which
name each project they run, start the infrastructure. A new project with such tests that nobody adds to an integration job would therefore
stay green while never running. This check reads the gates from the source and the project paths from the workflow, so it needs no stack.
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
WORKFLOW = ROOT / ".github" / "workflows" / "ci.yml"
# Docker gated tests run in the unit job too, because every runner has a Docker socket. Env gated tests wait for sandbox keys CI does not have.
GATE = re.compile(r"\[(RequiresInfra|RequiresCheckoutInfra|RequiresKeycloak|RequiresDebezium|RequiresPostgres)(Fact|Theory)\b")


def integration_section(text):
    start = text.index("\n  integration:\n")
    end = re.search(r"\n  [a-z0-9-]+:\n", text[start + 1:])
    return text[start: start + 1 + end.start()] if end else text[start:]


def main():
    section = integration_section(WORKFLOW.read_text(encoding="utf-8"))
    projects = sorted(p.parent for p in (ROOT / "tests").glob("*/*/*.csproj") if p.parent.parent.name != "Support")
    missing = []
    gated = 0
    for project in projects:
        sources = [f for f in project.rglob("*.cs") if "/bin/" not in f.as_posix() and "/obj/" not in f.as_posix()]
        if not any(GATE.search(f.read_text(encoding="utf-8")) for f in sources):
            continue
        gated += 1
        relative = project.relative_to(ROOT).as_posix()
        if f"dotnet test {relative} " not in section and f"dotnet test {relative}\n" not in section:
            missing.append(relative)

    for project in missing:
        print(f"  FAIL {project} has tests that need the infrastructure, but no integration job in ci.yml runs it")
    print(f"{gated} of {len(projects)} test projects need the infrastructure; {gated - len(missing)} are run by an integration job")
    return 1 if missing else 0


if __name__ == "__main__":
    sys.exit(main())
