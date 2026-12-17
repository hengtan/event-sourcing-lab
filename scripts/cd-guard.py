#!/usr/bin/env python3
"""Fails when the deploy workflow, the one that holds the production key, is loosened.

The workflow-hygiene guard already holds every workflow to pinned actions, checkouts without the token, timeouts and read-only
workflow permissions. This guard adds the rules that only matter where a key to the server lives, read line by line from
.github/workflows/deploy.yml with no YAML library:

- It runs only on workflow_run of ci (completed, main) and on workflow_dispatch. A push, pull_request, pull_request_target, schedule
  or any other trigger would run the job next to the key for code or events that never passed CI.
- Every job's `if:` is exactly the gate below: the repository variable LAB_CD has to be on, a manual run has to come from main, and
  a workflow_run has to be a successful push run on main of this repository. workflow_run matches a fork branch named main too, so
  the event and head repository clauses are the real gate.
- Every job runs in the production environment, whose secrets only main can read.
- The workflow-level permissions are exactly `contents: read`, and no job asks for more.
- One concurrency group, deploy-production, that never cancels a deploy in progress.
- No `${{ }}` expression inside a run script, where a value would become shell code; values reach the script through env.
- Secrets are read only as env values, and only VPS_DEPLOY_KEY, VPS_KNOWN_HOSTS and VPS_TARGET.
- No run step calls ssh, scp or rsync itself: the only way to the server is scripts/cd-deploy.sh, whose tests prove it sends only
  `deploy <sha>` and `status`.
- No continue-on-error, which would turn a failed deploy into a green run.
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
WORKFLOW = ".github/workflows/deploy.yml"
GATE = (
    "vars.LAB_CD == 'on' && ((github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main') || "
    "(github.event_name == 'workflow_run' && github.event.workflow_run.conclusion == 'success' && "
    "github.event.workflow_run.event == 'push' && github.event.workflow_run.head_branch == 'main' && "
    "github.event.workflow_run.head_repository.full_name == github.repository))"
)
SECRETS = {"VPS_DEPLOY_KEY", "VPS_KNOWN_HOSTS", "VPS_TARGET"}
TRIGGERS = ["workflow_run:", "  workflows: [ci]", "  types: [completed]", "  branches: [main]", "workflow_dispatch:"]


def indent(line):
    return len(line) - len(line.lstrip(" "))


def block(lines, start, owner_indent):
    end = start + 1
    while end < len(lines) and (not lines[end].strip() or indent(lines[end]) > owner_indent):
        end += 1
    return lines[start + 1:end]


def top_level(lines, key):
    for number, line in enumerate(lines):
        if re.fullmatch(rf"{key}:\s*(.*)", line):
            return number
    return None


def jobs(lines):
    start = top_level(lines, "jobs")
    if start is None:
        return []
    found = []
    for number in range(start + 1, len(lines)):
        line = lines[number]
        if line.strip() and indent(line) == 0 and not line.startswith("#"):
            break
        match = re.fullmatch(r"  ([A-Za-z0-9_-]+):\s*", line)
        if match:
            found.append((number + 1, match.group(1), block(lines, number, 2)))
    return found


def trigger_problems(lines):
    start = top_level(lines, "on")
    if start is None:
        return [f"{WORKFLOW}: no `on:` block"]
    body = [line.split(" #")[0].rstrip() for line in block(lines, start, 0) if line.strip() and not line.strip().startswith("#")]
    keys = [line.strip() for line in body if indent(line) == 2]
    problems = []
    for key in keys:
        if key not in ("workflow_run:", "workflow_dispatch:"):
            problems.append(f"{WORKFLOW}: trigger `{key.rstrip(':')}` would run the deploy job for an event that never passed CI; only workflow_run of ci and workflow_dispatch are allowed")
    text = "\n".join(line[2:] for line in body)
    for wanted in TRIGGERS:
        if not re.search(rf"^{re.escape(wanted)}\s*$", text, re.M):
            problems.append(f"{WORKFLOW}: the trigger has to include `{wanted.strip()}`, so a deploy follows only a completed ci run on main or a manual run")
    return problems


def gate_problems(lines):
    found = jobs(lines)
    if not found:
        return [f"{WORKFLOW}: no job found"]
    problems = []
    for number, name, body in found:
        ifs = [line for line in body if re.match(r"    if:", line)]
        if len(ifs) != 1 or ifs[0].strip()[len("if:"):].strip() != GATE:
            problems.append(f"{WORKFLOW}:{number}: job {name} has to carry exactly the gate `if: {GATE}`, on one line, so it stays inert until LAB_CD is on and never runs for a fork, a failed run or a branch other than main")
        environment = [index for index, line in enumerate(body) if re.fullmatch(r"    environment:\s*(\S.*)?", line)]
        named = False
        if environment:
            line = body[environment[0]]
            value = line.split(":", 1)[1].strip()
            named = value == "production" or any(re.fullmatch(r"      name:\s*production\s*", inner) for inner in block(body, environment[0], 4))
        if not named:
            problems.append(f"{WORKFLOW}:{number}: job {name} has to run in the production environment, whose secrets only main can read")
        if any(re.match(r"    permissions:", line) for line in body):
            problems.append(f"{WORKFLOW}:{number}: job {name} asks for its own permissions; the deploy job needs nothing beyond the workflow's `contents: read`")
    return problems


def permission_problems(lines):
    start = top_level(lines, "permissions")
    if start is None:
        return [f"{WORKFLOW}: no workflow-level `permissions:`; it has to be exactly `contents: read`"]
    inline = lines[start].split(":", 1)[1].strip()
    entries = [line.strip() for line in block(lines, start, 0) if line.strip() and not line.strip().startswith("#")]
    if inline or entries != ["contents: read"]:
        return [f"{WORKFLOW}:{start + 1}: workflow-level permissions have to be exactly `contents: read`, since the deploy only reads the repository"]
    return []


def concurrency_problems(lines):
    start = top_level(lines, "concurrency")
    entries = [] if start is None else [line.strip() for line in block(lines, start, 0) if line.strip() and not line.strip().startswith("#")]
    if sorted(entries) != ["cancel-in-progress: false", "group: deploy-production"]:
        return [f"{WORKFLOW}: workflow-level concurrency has to be `group: deploy-production` with `cancel-in-progress: false`, so two deploys never overlap and none is cut between the swap and its rollback"]
    return []


def run_scripts(lines):
    """Each run script as (line number, its lines), the one-line form and the block form alike."""
    found = []
    for number, line in enumerate(lines):
        match = re.fullmatch(r"(\s*)(?:- )?run:\s*(.*)", line)
        if not match:
            continue
        inline = match.group(2).strip()
        if inline and inline not in ("|", ">", "|-", ">-", "|+", ">+"):
            found.append((number + 1, [inline]))
        else:
            found.append((number + 1, [inner.strip() for inner in block(lines, number, indent(line))]))
    return found


def script_problems(lines):
    problems = []
    for number, script in run_scripts(lines):
        for text in script:
            if "${{" in text:
                problems.append(f"{WORKFLOW}:{number}: a `${{{{ }}}}` expression inside a run script turns a value into shell code; pass it through env")
            if re.search(r"(^|[\s;&|(`])(ssh|scp|sftp|rsync)(\s|$)", text):
                problems.append(f"{WORKFLOW}:{number}: a run step calls the server directly; only scripts/cd-deploy.sh may, since its tests prove it sends nothing but `deploy <sha>` and `status`")
    return problems


def secret_problems(lines):
    problems = []
    env_value = re.compile(r"\s+[A-Z][A-Z0-9_]*:\s*\$\{\{\s*secrets\.([A-Z0-9_]+)\s*\}\}\s*")
    for number, line in enumerate(lines, 1):
        if "secrets" not in line or line.lstrip().startswith("#"):
            continue
        match = env_value.fullmatch(line)
        if not match:
            problems.append(f"{WORKFLOW}:{number}: secrets may only be read as a whole env value (`NAME: ${{{{ secrets.X }}}}`), never inherited, serialized or used elsewhere")
        elif match.group(1) not in SECRETS:
            problems.append(f"{WORKFLOW}:{number}: secret {match.group(1)} is not one of {', '.join(sorted(SECRETS))}, the three the production environment holds")
    return problems


def misc_problems(lines):
    return [f"{WORKFLOW}:{number}: continue-on-error would let a failed deploy end green" for number, line in enumerate(lines, 1) if re.match(r"\s*continue-on-error:", line)]


def problems_in(text):
    lines = text.split("\n")
    return (trigger_problems(lines) + gate_problems(lines) + permission_problems(lines) + concurrency_problems(lines)
            + script_problems(lines) + secret_problems(lines) + misc_problems(lines))


def main(root=ROOT):
    path = root / WORKFLOW
    if not path.exists():
        print(f"  FAIL {WORKFLOW} is missing")
        return 1
    problems = problems_in(path.read_text(encoding="utf-8"))
    for problem in problems:
        print(f"  FAIL {problem}")
    print(f"deploy workflow guard: problems found: {len(problems)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(pathlib.Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else ROOT))
