#!/usr/bin/env python3
"""Fails when a test that needs the real infrastructure is not run by a CI integration job that starts what it needs.

The unit job runs the whole solution on a runner without the stack, where those tests skip themselves. Only the integration jobs, which
name each project they run, start the infrastructure, so a project left out of them would stay green while never running. The check reads
the gates from the test sources and the commands from the workflow, so it needs no stack. It looks only at real `dotnet test` command lines,
refuses a filter that could leave a gated test out, wants Keycloak tests in the step that starts Keycloak and Service Bus tests in the step
that switches the broker, and refuses a step whose `if:` matches no matrix entry. It also keeps the images built once: every job that starts
the full stack must wait for the images job and pass its digests and its fork flag to the lab-stack action, and promote must wait for every
other job and run under exactly PROMOTE_IF, so no status function such as always() can promote images after a failed or skipped job, and
the concurrency group keeps manual runs apart from the push runs that promote.

Two more rules keep the gates honest. Each workflow ends in one aggregate job (ci-ok, docs-ok) that a branch rule can require: it must
wait for every job except the one that publishes, be the only job whose `if:` carries a status function, and hand `toJSON(needs)` to
scripts/ci-ok.py, so it can go red but never be skipped or green by construction. And no job may write packages before the guardrails
job, which runs the secret scan, has passed.

The supply chain has its own rule: only the supply-chain job may mint an OIDC token, it has to sign, attest the SBOM and verify every
pushed digest, and promote has to run the signature check, never with --optional, before it writes release.json.

The test reports have rules of their own. Every `dotnet test` of an integration leg ends by writing a TRX file named after its suite into
TestResults/<suite>, no two runs share a folder, and the only options a run may add to its command are that report and the coverage
collector; the unit job and each integration leg turn those folders into the job summary and keep them as an artifact. Without the report
a project would vanish from the summary that names every skipped test, and a shared folder would let one run overwrite the TRX of another.

The security checks are held as well: ci.yml has a dependency-review job that runs on every event, so ci-ok never sees it skipped, and
runs the review on pull requests with a failing severity of high or lower; codeql.yml analyses every language the repository holds, on a
weekly schedule too, with the security-and-quality suite and the config file that leaves the generated client out.
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
WORKFLOW = ROOT / ".github" / "workflows" / "ci.yml"
DOCS_WORKFLOW = ROOT / ".github" / "workflows" / "docs.yml"
CODEQL_WORKFLOW = ROOT / ".github" / "workflows" / "codeql.yml"
# Docker gated tests run in the unit job too, because every runner has a Docker socket. Env gated tests wait for sandbox keys CI does not have.
GATE = re.compile(r"\[(RequiresInfra|RequiresCheckoutInfra|RequiresKeycloak|RequiresDebezium|RequiresPostgres)(Fact|Theory)\b")
KEYCLOAK = re.compile(r"\[RequiresKeycloak(Fact|Theory)\b")
SERVICE_BUS = re.compile(r"\[RequiresCheckoutInfra(Fact|Theory)\(LabBroker\.ServiceBusSimulated\)")
# The only filter allowed on a gated project: it removes the timing tests, which run alone in the unit job and carry no gate.
ALLOWED_FILTER = '--filter "Category!=TimingParity"'
# Broker chaos tests stop the shared Kafka container, so they skip in the full run and get a run of their own, opted in and filtered to them.
BROKER_CHAOS = re.compile(r"\[RequiresBrokerChaos(Fact|Theory)\b")
CHAOS_RUN = 'LAB_BROKER_CHAOS=1 dotnet test'
CHAOS_FILTER = '--filter "Category=BrokerChaos" --logger "console;verbosity=detailed" --logger "trx;LogFileName=broker-chaos.trx" --results-directory /tmp/broker-chaos'
# A filtered run exits 0 when it matches nothing or every test skips, so the step has to read the results and fail on either.
CHAOS_VERIFY = "python3 scripts/ci-trx-ran.py /tmp/broker-chaos/broker-chaos.trx"
# What every integration run appends to its command: a TRX file named after its suite, in a folder of its own, and optionally coverage.
REPORT = re.compile(r'\s*--logger "trx;LogFileName=([a-z0-9-]+)\.trx" --results-directory TestResults/([a-z0-9-]+)(?: --collect "XPlat Code Coverage")?$')
SUMMARY_RUN = "python3 scripts/ci-test-summary.py"
REVIEW_ACTION = "uses: actions/dependency-review-action@"
REVIEW_IF = "if: github.event_name == 'pull_request'"
REVIEW_SEVERITY = re.compile(r"\n +fail-on-severity: (low|moderate|high)\n")
CODEQL_LANGUAGES = {"csharp", "javascript-typescript", "python", "actions"}
CODEQL_CONFIG = ".github/codeql/codeql-config.yml"
GENERATED_CLIENT = "clients/typescript/src/generated"
# Gates CI does not satisfy yet. The projects still run, and these tests skip; listed so the summary does not overstate coverage.
KNOWN_SKIPPED = {
    "tests/Integration/Lab.Messaging.IntegrationTests": "the Debezium tests need the connect image, which CI does not pull",
    "tests/Integration/Lab.Observability.IntegrationTests": "Loki, Alertmanager and the alert sink are not started in CI",
}

STACK = re.compile(r"^[ \t]*stack:[ \t]*[\"']?(?:full|images)\b", re.MULTILINE)
PROMOTE_IF = "github.event_name == 'push' && github.ref == 'refs/heads/main'"
GATE_IF = "always()"
GATE_RUN = "python3 scripts/ci-ok.py"
GATE_NEEDS = "NEEDS: ${{ toJSON(needs) }}"
STATUS_FUNCTION = re.compile(r"\b(always|failure|cancelled|success)\s*\(")
SECRET_SCAN = "scripts/secret-scan.sh --all"
# Matches the scope written out and write-all, which grants every scope, packages included.
PACKAGE_WRITE = re.compile(r"""\bpackages["']?\s*:\s*["']?write\b|\bwrite-all\b""")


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


def jobs_body(text):
    """The `jobs:` block, from its key up to the next top-level key or the end of the file."""
    start = text.index("\njobs:\n")
    end = re.search(r"\n[^\s#]", text[start + 1:])
    return text[start: start + 1 + end.start()] if end else text[start:]


def jobs(text):
    """Every job of the workflow by name, with its text."""
    body = jobs_body(text)
    marks = list(re.finditer(r"\n  ([a-z0-9-]+):\n", body))
    return {m.group(1): body[m.start(): marks[i + 1].start() if i + 1 < len(marks) else len(body)] for i, m in enumerate(marks)}


def shape_problems(text, workflow):
    """The other rules read the workflow line by line, so a line they cannot read is refused instead of being taken for something else.

    A job key with a capital, an underscore or a trailing comment would not start a job of its own: its lines would be read as part of
    the job above, and no rule would see that ci-ok and promote do not wait for it. A job-level `if:` or `needs:` written over several
    lines (a block scalar, a quoted or a folded value) would hide a status function or a dependency from the line the rules read.
    """
    problems = []
    for line in jobs_body(text).split("\n")[2:]:
        stripped = line.lstrip(" ")
        indent = len(line) - len(stripped)
        if not stripped or stripped.startswith("#") or indent >= 4:
            continue
        if indent != 2 or not re.fullmatch(r"[a-z0-9-]+:", stripped):
            problems.append(f"{workflow} has `{line.strip()}` under jobs, which the guard cannot read as a job; write each job id in lower case letters, digits and hyphens with nothing after the colon")
    for name, job in jobs(text).items():
        lines = job.split("\n")
        for index, line in enumerate(lines):
            match = re.fullmatch(r"    (if|needs):(.*)", line)
            if not match:
                continue
            value = match.group(2).strip()
            following = next((later for later in lines[index + 1:] if later.strip()), "")
            continued = len(following) - len(following.lstrip(" ")) > 4
            if not value or value[0] in "|>\"'&*{" or continued:
                problems.append(f"job {name} in {workflow} writes its `{match.group(1)}:` over more than one plain line, which the guard cannot read; keep it on one line")
    return problems


def needs(job_text):
    match = re.search(r"\n    needs: (\[[^\]]*\]|[a-z0-9-]+)\n", job_text)
    return set(re.findall(r"[a-z0-9-]+", match.group(1))) if match else set()


def conditions(job_text):
    """The job's own `if:` lines, not the ones of its steps."""
    return re.findall(r"\n    if: (.*)(?=\n)", job_text)


def waits_for(all_jobs, name):
    """Every job that has to finish before this one starts, directly or through another job."""
    found, pending = set(), list(needs(all_jobs[name]))
    while pending:
        job = pending.pop()
        if job in all_jobs and job not in found:
            found.add(job)
            pending.extend(needs(all_jobs[job]))
    return found


def gate_problems(text, workflow, gate, publisher):
    """The aggregate job is what a branch rule requires, so it has to judge every job and can never be skipped or green by construction."""
    all_jobs = jobs(text)
    if gate not in all_jobs or publisher not in all_jobs:
        return [f"{workflow} needs a {gate} job and a {publisher} job"]
    problems = shape_problems(text, workflow)
    job = all_jobs[gate]
    missing = sorted(set(all_jobs) - {gate, publisher} - needs(job))
    if missing:
        problems.append(f"{gate} does not wait for {', '.join(missing)}, so a red run there would leave the required check green")
    if publisher in needs(job):
        problems.append(f"{gate} waits for {publisher}, which is skipped on pull requests, so the required check could never be green there")
    found = conditions(job)
    if found != [GATE_IF]:
        problems.append(f"{gate} must run under exactly `if: {GATE_IF}`, found `{found[0].strip() if found else 'no if'}`: without it a failed job leaves {gate} skipped, and a skipped required check does not block a merge")
    if GATE_NEEDS not in job or re.findall(r"\n +(?:- )?run: (.*)", job) != [GATE_RUN]:
        problems.append(f"{gate} must pass `{GATE_NEEDS}` to `{GATE_RUN}` and run nothing else, or it could go green without judging any job")
    for name, other in all_jobs.items():
        for condition in conditions(other):
            if name != gate and STATUS_FUNCTION.search(condition):
                problems.append(f"job {name} in {workflow} uses a status function in `if: {condition.strip()}`; only {gate} may, because any other job has to stop when a job it waits for fails")
    waiting = sorted(set(all_jobs) - {publisher} - needs(all_jobs[publisher]))
    if waiting:
        problems.append(f"{publisher} does not wait for {', '.join(waiting)}")
    if "continue-on-error" in text:
        problems.append(f"{workflow} uses continue-on-error, which lets a failed step count as a green job in the eyes of {gate}")
    return problems


def guardrail_problems(text):
    """Nothing reaches the registry before the cheap checks passed: every job that can write packages waits for the secret scan."""
    all_jobs = jobs(text)
    if "guardrails" not in all_jobs:
        return ["the workflow needs a guardrails job"]
    problems = []
    if f"\n        run: {SECRET_SCAN}\n" not in all_jobs["guardrails"]:
        problems.append(f"the guardrails job does not run `{SECRET_SCAN}`")
    if PACKAGE_WRITE.search(text[: text.index("\njobs:\n")]):
        problems.append("the workflow grants packages: write to every job; only the jobs that publish may have it")
    for name, job in all_jobs.items():
        if PACKAGE_WRITE.search(job) and "guardrails" not in waits_for(all_jobs, name):
            problems.append(f"job {name} can write packages but does not wait for guardrails, so an image could be published before the secret scan passed")
    return problems


def image_problems(text):
    """A job that starts the services without the images job would build them again; promote must not run before every job passed."""
    problems = []
    all_jobs = jobs(text)
    if "images" not in all_jobs or "promote" not in all_jobs:
        return ["the workflow needs an images job and a promote job"]
    for name, job in all_jobs.items():
        stacks = len(STACK.findall(job))
        if stacks:
            if "images" not in needs(job):
                problems.append(f"job {name} starts the full stack but does not wait for the images job")
            if job.count("images: ${{ needs.images.outputs.images }}") != stacks:
                problems.append(f"job {name} starts the full stack without passing the image digests, so it would build them again")
            if job.count("fork: ${{ needs.images.outputs.fork }}") != stacks:
                problems.append(f"job {name} starts the full stack without passing the fork flag, so an empty image map could not fail it")
    group = re.search(r"\nconcurrency:\n  group: (.*)\n", text)
    if not group or "${{ github.event_name }}" not in group.group(1):
        problems.append("the concurrency group must carry `${{ github.event_name }}`, or a manual run on main could take the place of a pending push run and that commit would never be promoted")
    found = conditions(all_jobs["promote"])
    if found != [PROMOTE_IF]:
        problems.append(f"promote must run under exactly `if: {PROMOTE_IF}`, found `{found[0].strip() if found else 'no if'}`, which could promote after a failed or skipped job")
    return problems


RELEASE_PROMOTION = ("RELEASE: ${{ needs.images.outputs.release }}", 'for tag in main "promoted-$GITHUB_SHA"; do', 'scripts/vps/fetch-release.sh "$GITHUB_SHA"')


def report_problems(text):
    """The unit job and every integration leg turn their test results into the job summary and keep them as an artifact."""
    all_jobs = jobs(text)
    problems = []
    for name in ("build-and-unit", "integration"):
        job = all_jobs.get(name, "")
        if SUMMARY_RUN not in job:
            problems.append(f"job {name} does not write its test results to the job summary with `{SUMMARY_RUN}`")
        uploads = [part for part in re.split(r"\n      - ", job) if "uses: actions/upload-artifact@" in part]
        if not any(re.search(r"\n          (?:path: |  )TestResults\n", part + "\n") for part in uploads):
            problems.append(f"job {name} does not keep TestResults as an artifact, so the raw TRX and coverage files are lost with the runner")
    return problems


def security_problems(text, codeql):
    """Dependency review gates every pull request through ci-ok, and CodeQL reads every language, weekly as well as on each change."""
    problems = []
    review = jobs(text).get("dependency-review")
    if review is None:
        problems.append("ci.yml has no dependency-review job, so a pull request could add a dependency with a known vulnerability")
    else:
        if conditions(review):
            problems.append("dependency-review has a job-level `if:`; it would be skipped outside pull requests and ci-ok counts a skipped job as a failure, so put the condition on the step")
        found = [part for part in re.split(r"\n      - ", review) if REVIEW_ACTION in part]
        if len(found) != 1 or review.count(REVIEW_ACTION) != 1:
            problems.append(f"dependency-review must run `{REVIEW_ACTION}` exactly once")
        else:
            step = "\n        " + found[0] + "\n"
            if f"\n        {REVIEW_IF}\n" not in step:
                problems.append(f"the review step must run under exactly `{REVIEW_IF}`, or it would be skipped on pull requests or fail on pushes")
            if not REVIEW_SEVERITY.search(step):
                problems.append("the review step must set `fail-on-severity` to high or lower, or a known high vulnerability would pass")
    if codeql is None:
        return problems + ["there is no .github/workflows/codeql.yml, so no code is scanned"]
    languages = re.search(r"\n +language: \[([^\]]*)\]\n", codeql)
    missing = sorted(CODEQL_LANGUAGES - set(re.findall(r"[a-z-]+", languages.group(1) if languages else "")))
    if missing:
        problems.append(f"codeql.yml does not analyse {', '.join(missing)}, which the repository holds")
    if not re.search(r"\n  schedule:\n    - cron: ", codeql):
        problems.append("codeql.yml has no schedule, so queries GitHub adds to the suite are not run while no one pushes")
    if not re.search(r"\n +queries: security-and-quality\n", codeql):
        problems.append("codeql.yml must run the security-and-quality suite")
    if not re.search(rf"\n +config-file: \./{re.escape(CODEQL_CONFIG)}\n", codeql):
        problems.append(f"codeql.yml must read {CODEQL_CONFIG}, which leaves the generated client out")
    elif GENERATED_CLIENT not in (ROOT / CODEQL_CONFIG).read_text(encoding="utf-8"):
        problems.append(f"{CODEQL_CONFIG} does not leave {GENERATED_CLIENT} out, so alerts would point at generated code")
    return problems


def release_problems():
    """Promote must tag the release image the images job pushed as promoted-<commit> and then fetch it back by the commit alone, because
    that tag is the only thing a server has to tell a tested commit from one that was merely built."""
    promote = jobs(WORKFLOW.read_text(encoding="utf-8")).get("promote", "")
    return [f"promote lacks `{piece}`, so no server could fetch a tested release from the commit alone" for piece in RELEASE_PROMOTION if piece not in promote]


OIDC_JOBS = {"supply-chain"}
ID_TOKEN_WRITE = re.compile(r"""\bid-token["']?\s*:\s*["']?write\b|\bwrite-all\b""")
SIGNING = ("cosign sign --yes", "cosign attest --yes --type spdxjson", "scripts/verify-signatures.sh")
PROMOTE_VERIFY = 'scripts/verify-signatures.sh --repo "$GITHUB_REPOSITORY" --ref refs/heads/main --sha "$GITHUB_SHA"'
PROMOTE_WRITES_RELEASE = 'cp "$RUNNER_TEMP/candidate/release.json" release.json'


def supply_chain_problems(text):
    """Only the signing job holds an OIDC token, it signs, attests and verifies every pushed digest, and promote checks those
    signatures, in a step that cannot skip, before it writes the release.json a server deploys from."""
    all_jobs = jobs(text)
    problems = []
    header = "\n".join(line for line in text[: text.index("\njobs:\n")].split("\n") if not line.lstrip().startswith("#"))
    if ID_TOKEN_WRITE.search(header):
        problems.append("the workflow grants id-token: write to every job; only the signing job may mint an OIDC token")
    for name, job in all_jobs.items():
        if name not in OIDC_JOBS and ID_TOKEN_WRITE.search(job):
            problems.append(f"job {name} can mint an OIDC token, which only {', '.join(sorted(OIDC_JOBS))} may, because that token signs images")
    signer = all_jobs.get("supply-chain")
    if signer is None:
        return problems + ["the workflow needs a supply-chain job that signs every pushed image"]
    if "images" not in needs(signer):
        problems.append("supply-chain does not wait for the images job, so it has no digest to sign")
    problems += [f"supply-chain lacks `{piece}`, so a pushed image could reach promote unsigned or without its SBOM" for piece in SIGNING if piece not in signer]
    promote = all_jobs.get("promote", "")
    verify, write = promote.find(PROMOTE_VERIFY), promote.find(PROMOTE_WRITES_RELEASE)
    if verify < 0:
        problems.append(f"promote does not run `{PROMOTE_VERIFY}`, so an unsigned digest could be promoted")
    elif write < 0 or verify > write:
        problems.append("promote writes release.json before it verifies the signatures, so a server could deploy an unsigned digest")
    if "--optional" in promote:
        problems.append("promote verifies with --optional, which would skip the check on a runner without cosign")
    return problems


def main():
    text = WORKFLOW.read_text(encoding="utf-8")
    section = integration_section(text)
    keys = set(re.findall(r"\n            key: ([a-z0-9-]+)", section))
    problems = image_problems(text) + guardrail_problems(text) + supply_chain_problems(text) + gate_problems(text, "ci.yml", "ci-ok", "promote")
    problems += gate_problems(DOCS_WORKFLOW.read_text(encoding="utf-8"), "docs.yml", "docs-ok", "deploy")
    problems += report_problems(text)
    problems += security_problems(text, CODEQL_WORKFLOW.read_text(encoding="utf-8") if CODEQL_WORKFLOW.exists() else None)
    runs = {}
    for key, text, commands in steps(section):
        if key is not None and key not in keys:
            problems.append(f"a step runs only when matrix.key == '{key}', but no matrix entry has that key")
            continue
        for line in commands:
            match = re.fullmatch(r"(?:[A-Z_]+=\S+\s+)*dotnet test (\S+)(.*)", line)
            if match:
                runs.setdefault(match.group(1).rstrip("/"), []).append((text, match.group(2).strip(), line))

    folders = {}
    for line in (line for found in runs.values() for _, _, line in found if not line.startswith(CHAOS_RUN)):
        report = REPORT.search(line)
        if report is None or report.group(1) != report.group(2):
            problems.append(f"`{line}` does not end with `--logger \"trx;LogFileName=<suite>.trx\" --results-directory TestResults/<suite>`, so the job summary and the artifact would leave it out")
        elif report.group(2) in folders:
            problems.append(f"two runs write to TestResults/{report.group(2)}, so one TRX would overwrite the other ({folders[report.group(2)]} and {line})")
        else:
            folders[report.group(2)] = line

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
        for step, arguments, line in found:
            rest = REPORT.sub("", arguments).replace("--no-build", "").replace("--nologo", "").strip()
            if line.startswith(CHAOS_RUN) and rest == CHAOS_FILTER:
                if CHAOS_VERIFY not in step:
                    problems.append(f"{relative} runs its broker chaos tests without '{CHAOS_VERIFY}', so a run that skipped them all would pass")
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

    problems += release_problems()
    for problem in problems:
        print(f"  FAIL {problem}")
    for project, reason in KNOWN_SKIPPED.items():
        print(f"  note {project}: runs, but some tests still skip because {reason}")
    print(f"{gated} of {len(projects)} test projects need the infrastructure; problems found: {len(problems)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
