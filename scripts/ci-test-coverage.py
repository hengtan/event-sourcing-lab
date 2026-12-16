#!/usr/bin/env python3
"""Fails when a test that needs the real infrastructure is not run by a CI integration job that starts what it needs.

The unit job runs the whole solution on a runner without the stack, where those tests skip themselves. Only the integration jobs, which
name each project they run, start the infrastructure, so a project left out of them would stay green while never running. The check reads
the gates from the test sources and the commands from the workflow, so it needs no stack. It looks only at real `dotnet test` command lines,
refuses a filter that could leave a gated test out, wants Keycloak tests in the step that starts Keycloak and Service Bus tests in the step
that switches the broker, and refuses a step whose `if:` matches no matrix entry. It also keeps the images built once: every job that starts
the full stack must wait for the images job and pass its digests and its fork flag to the lab-stack action, and promote must wait for every
other job and run under exactly PROMOTE_IF, so no status function such as always() can promote images after a failed or skipped job.
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
WORKFLOW = ROOT / ".github" / "workflows" / "ci.yml"
# Docker gated tests run in the unit job too, because every runner has a Docker socket. Env gated tests wait for sandbox keys CI does not have.
GATE = re.compile(r"\[(RequiresInfra|RequiresCheckoutInfra|RequiresKeycloak|RequiresDebezium|RequiresPostgres)(Fact|Theory)\b")
KEYCLOAK = re.compile(r"\[RequiresKeycloak(Fact|Theory)\b")
SERVICE_BUS = re.compile(r"\[RequiresCheckoutInfra(Fact|Theory)\(LabBroker\.ServiceBusSimulated\)")
# The only filter allowed on a gated project: it removes the timing tests, which run alone in the unit job and carry no gate.
ALLOWED_FILTER = '--filter "Category!=TimingParity"'
# Broker chaos tests stop the shared Kafka container, so they skip in the full run and get a run of their own, opted in and filtered to them.
BROKER_CHAOS = re.compile(r"\[RequiresBrokerChaos(Fact|Theory)\b")
CHAOS_RUN = 'LAB_BROKER_CHAOS=1 dotnet test'
CHAOS_FILTER = '--filter "Category=BrokerChaos" --logger "console;verbosity=detailed"'
# Gates CI does not satisfy yet. The projects still run, and these tests skip; listed so the summary does not overstate coverage.
KNOWN_SKIPPED = {
    "tests/Integration/Lab.Messaging.IntegrationTests": "the Debezium tests need the connect image, which CI does not pull",
    "tests/Integration/Lab.Observability.IntegrationTests": "Loki, Alertmanager and the alert sink are not started in CI",
}

PROMOTE_IF = "github.event_name == 'push' && github.ref == 'refs/heads/main'"


def integration_section(text):
    start = text.index("\n  integration:\n")
    end = re.search(r"\n  [a-z0-9-]+:\n", text[start + 1:])
    return text[start: start + 1 + end.start()] if end else text[start:]


def steps(section):
    """The integration job's steps, each with the matrix key its `if:` names (None when it runs for every leg) and its command lines."""
    parts = re.split(r"\n      - ", section)
    for part in parts[1:]:
        condition = re.search(r"\n        if: matrix\.key == '([a-z0-9-]+)'", part)
        commands = [line.strip() for line in part.splitlines() if not line.strip().startswith("#")]
        yield (condition.group(1) if condition else None), part, commands


def jobs(text):
    """Every job of the workflow by name, with its text."""
    body = text[text.index("\njobs:\n"):]
    marks = list(re.finditer(r"\n  ([a-z0-9-]+):\n", body))
    return {m.group(1): body[m.start(): marks[i + 1].start() if i + 1 < len(marks) else len(body)] for i, m in enumerate(marks)}


def needs(job_text):
    match = re.search(r"\n    needs: (\[[^\]]*\]|[a-z0-9-]+)\n", job_text)
    return set(re.findall(r"[a-z0-9-]+", match.group(1))) if match else set()


def image_problems(text):
    """A job that starts the services without the images job would build them again; promote must not run before every job passed."""
    problems = []
    all_jobs = jobs(text)
    if "images" not in all_jobs or "promote" not in all_jobs:
        return ["the workflow needs an images job and a promote job"]
    for name, job in all_jobs.items():
        if "stack: full" in job:
            if "images" not in needs(job):
                problems.append(f"job {name} starts the full stack but does not wait for the images job")
            if job.count("images: ${{ needs.images.outputs.images }}") != job.count("stack: full"):
                problems.append(f"job {name} starts the full stack without passing the image digests, so it would build them again")
            if job.count("fork: ${{ needs.images.outputs.fork }}") != job.count("stack: full"):
                problems.append(f"job {name} starts the full stack without passing the fork flag, so an empty image map could not fail it")
    promote = all_jobs["promote"]
    missing = sorted(set(all_jobs) - {"promote"} - needs(promote))
    if missing:
        problems.append(f"promote does not wait for {', '.join(missing)}")
    conditions = re.findall(r"\n    if: (.*)\n", promote)
    if conditions != [PROMOTE_IF]:
        found = conditions[0].strip() if conditions else "no if"
        problems.append(f"promote must run under exactly `if: {PROMOTE_IF}`, found `{found}`, which could promote after a failed or skipped job")
    return problems


def main():
    text = WORKFLOW.read_text(encoding="utf-8")
    section = integration_section(text)
    keys = set(re.findall(r"\n            key: ([a-z0-9-]+)", section))
    problems = image_problems(text)
    runs = {}
    for key, text, commands in steps(section):
        if key is not None and key not in keys:
            problems.append(f"a step runs only when matrix.key == '{key}', but no matrix entry has that key")
            continue
        for line in commands:
            match = re.fullmatch(r"(?:[A-Z_]+=\S+\s+)*dotnet test (\S+)(.*)", line)
            if match:
                runs.setdefault(match.group(1).rstrip("/"), []).append((text, match.group(2).strip(), line))

    projects = sorted(p.parent for p in (ROOT / "tests").glob("*/*/*.csproj") if p.parent.parent.name != "Support")
    gated = 0
    for project in projects:
        relative = project.relative_to(ROOT).as_posix()
        sources = [f.read_text(encoding="utf-8") for f in project.rglob("*.cs") if "/bin/" not in f.as_posix() and "/obj/" not in f.as_posix()]
        gated_sources = [s for s in sources if GATE.search(s)]
        if not gated_sources:
            continue
        gated += 1
        found = runs.get(relative, [])
        if not found:
            problems.append(f"{relative} has tests that need the infrastructure, but no integration step runs it")
            continue
        if not any(not line.startswith(CHAOS_RUN) for _, _, line in found):
            problems.append(f"{relative} only runs its broker chaos tests; the rest of the project needs a full run too")
        for _, arguments, line in found:
            rest = arguments.replace("--no-build", "").replace("--nologo", "").strip()
            if line.startswith(CHAOS_RUN) and rest == CHAOS_FILTER:
                continue
            if rest and rest != ALLOWED_FILTER:
                problems.append(f"{relative} is run with '{rest}', which could leave gated tests out; run the whole project ({line})")
        if any("TimingParity" in s for s in gated_sources):
            problems.append(f"{relative} mixes gated tests with TimingParity tests, which the integration jobs filter out")
        if any(KEYCLOAK.search(s) for s in sources) and not any("LAB_KEYCLOAK_URL" in text for text, _, _ in found):
            problems.append(f"{relative} has Keycloak tests, but no step that runs it sets LAB_KEYCLOAK_URL")
        if any(BROKER_CHAOS.search(s) for s in sources) and not any(line.startswith(CHAOS_RUN) for _, _, line in found):
            problems.append(f"{relative} has broker chaos tests, but no step runs it with LAB_BROKER_CHAOS=1")
        if any(SERVICE_BUS.search(s) for s in sources) and not any("LAB_BROKER=servicebus dotnet test" in line for _, _, line in found):
            problems.append(f"{relative} has Service Bus tests, but no step runs it with LAB_BROKER=servicebus")

    for problem in problems:
        print(f"  FAIL {problem}")
    for project, reason in KNOWN_SKIPPED.items():
        print(f"  note {project}: runs, but some tests still skip because {reason}")
    print(f"{gated} of {len(projects)} test projects need the infrastructure; problems found: {len(problems)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
