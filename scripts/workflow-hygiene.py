#!/usr/bin/env python3
"""Fails when a workflow or a composite action loosens how CI holds its token and its runners.

Four rules, read line by line from every workflow in .github/workflows and every action.yml in .github/actions, under either
extension (.yml or .yaml, which GitHub runs alike), so they need no YAML library and no network:

- Every action from another repository is pinned to a full commit SHA, with the release it came from in a trailing comment
  (`uses: actions/checkout@<40 hex> # v4.3.0`). A tag can be moved to other code after review; a commit cannot. A container action is
  pinned by its image digest. Local actions (`./.github/actions/...`) are part of the commit and need no pin.
- Every actions/checkout step sets `persist-credentials: false`, so the job token is not left in .git/config for every later step,
  npm install scripts and test code included. No job here pushes with git.
- Every job sets `timeout-minutes`, so a hung container fails in minutes instead of holding a runner for the six hour default.
- The workflow-level `permissions:` block grants nothing beyond read. A job that has to write (packages, pages, an OIDC token) asks for
  it in its own `permissions:` block, naming each scope, so a write scope reaches only the job that lists it and never every job at
  once. A job-level `write-all` is refused for the same reason. The guard does not decide which job deserves which scope: that is
  read in review, and for package write the pipeline guard also requires the job to wait for the guardrails.

A fifth rule reads .github/dependabot.yml: it has to watch nuget, npm, docker and github-actions, each weekly and in one group, and
list every folder that holds a manifest of that ecosystem (Directory.Packages.props, package.json, Dockerfile, a composite action),
so a new manifest that nobody watches fails here instead of drifting quietly.
"""
import os
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
USES = re.compile(r"^(\s*)(?:- )?uses:\s*(\S+)(.*)$")
PINNED = re.compile(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40}")
VERSION_COMMENT = re.compile(r"\s+#\s*v\d+(\.\d+)*\s*$")
IMAGE_DIGEST = re.compile(r"docker://\S+@sha256:[0-9a-f]{64}")
CHECKOUT = re.compile(r"actions/checkout@")
READ_ONLY = {"read", "none"}


def indent(line):
    return len(line) - len(line.lstrip(" "))


def block(lines, start, owner_indent):
    """The lines after `start` that are nested deeper than `owner_indent`, blank lines included."""
    end = start + 1
    while end < len(lines) and (not lines[end].strip() or indent(lines[end]) > owner_indent):
        end += 1
    return lines[start + 1:end]


def pin_problems(path, lines):
    problems = []
    for number, line in enumerate(lines, 1):
        match = USES.match(line)
        if not match or line.lstrip().startswith("#"):
            continue
        ref, rest = match.group(2), match.group(3)
        if ref.startswith("./"):
            continue
        if ref.startswith("docker://"):
            if not IMAGE_DIGEST.fullmatch(ref):
                problems.append(f"{path}:{number}: `{ref}` is not pinned by image digest (docker://image@sha256:...)")
            continue
        if not PINNED.fullmatch(ref):
            problems.append(f"{path}:{number}: `{ref}` is not pinned to a full commit SHA; write `owner/repo@<40 hex> # vX.Y.Z`")
        elif not VERSION_COMMENT.fullmatch(rest):
            problems.append(f"{path}:{number}: `{ref}` is pinned but does not say which release the SHA is; add `# vX.Y.Z` after it")
    return problems


def step_of(lines, index):
    """The whole step a `uses:` line belongs to: its `- ` line and everything nested under it."""
    start = index
    while start > 0 and not (lines[start].lstrip().startswith("- ") and indent(lines[start]) <= indent(lines[index])):
        start -= 1
    return lines[start:start + 1] + block(lines, start, indent(lines[start]))


def checkout_problems(path, lines):
    problems = []
    for number, line in enumerate(lines, 1):
        match = USES.match(line)
        if not match or not CHECKOUT.search(match.group(2)) or line.lstrip().startswith("#"):
            continue
        if not any(re.fullmatch(r"\s+persist-credentials:\s*false\s*", other) for other in step_of(lines, number - 1)):
            problems.append(f"{path}:{number}: actions/checkout without `persist-credentials: false` leaves the job token in .git/config")
    return problems


def jobs(lines):
    """Each job of a workflow as (line number of its key, its id, its lines)."""
    try:
        start = lines.index("jobs:")
    except ValueError:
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


def timeout_problems(path, lines):
    problems = []
    for number, name, body in jobs(lines):
        if not any(re.fullmatch(r"    timeout-minutes:\s*[1-9][0-9]*\s*", line) for line in body):
            problems.append(f"{path}:{number}: job {name} has no `timeout-minutes:` (a whole number), so a hang would hold the runner for six hours")
    return problems


def permission_problems(path, lines):
    top = [number for number, line in enumerate(lines) if re.fullmatch(r"permissions:.*", line)]
    if not top:
        return [f"{path}: no workflow-level `permissions:`, so every job gets the repository's default token; start from `contents: read`"]
    problems = []
    number = top[0]
    value = lines[number].split(":", 1)[1].strip()
    if value and value not in ("read-all", "{}"):
        problems.append(f"{path}:{number + 1}: workflow-level `permissions: {value}` grants more than read; raise it only in the job that needs it")
    for offset, line in enumerate([] if value else block(lines, number, 0), number + 2):
        match = re.fullmatch(r"\s+([a-z-]+):\s*(\S+)\s*", line)
        if match and match.group(2) not in READ_ONLY:
            problems.append(f"{path}:{offset}: workflow-level `{match.group(1)}: {match.group(2)}` reaches every job; move it to the job that needs it")
    for job_line, name, body in jobs(lines):
        for offset, line in enumerate(body, job_line + 1):
            match = re.fullmatch(r"    permissions:\s*(\S.*?)\s*", line)
            if match and match.group(1) not in ("read-all", "{}"):
                problems.append(f"{path}:{offset}: job {name} has `permissions: {match.group(1)}`; name each scope it writes instead")
    return problems


def problems_in(path, text, workflow):
    lines = text.split("\n")
    found = pin_problems(path, lines) + checkout_problems(path, lines)
    if workflow:
        found += timeout_problems(path, lines) + permission_problems(path, lines)
    return found


def workflow_files(root):
    """Every file GitHub would run: workflows and composite actions, under either YAML extension."""
    workflows = root / ".github" / "workflows"
    actions = root / ".github" / "actions"
    return sorted([*workflows.glob("*.yml"), *workflows.glob("*.yaml")]) + sorted([*actions.glob("*/action.yml"), *actions.glob("*/action.yaml")])


DEPENDABOT_MANIFESTS = {
    "nuget": ("Directory.Packages.props",),
    "npm": ("package.json",),
    "docker": ("Dockerfile",),
    "github-actions": ("action.yml", "action.yaml"),
}
SKIPPED_FOLDERS = {"node_modules", "bin", "obj", "dist", "build", "test-results"}


def manifest_folders(root):
    """Every folder that holds a manifest, per ecosystem, as Dependabot names it (`/` for the root, `/a/b` below it).

    Hidden folders other than .github are skipped: none of them holds a tracked manifest, and local tool or cache folders could.
    """
    found = {ecosystem: set() for ecosystem in DEPENDABOT_MANIFESTS}
    found["github-actions"].add("/")
    for folder, subfolders, files in os.walk(root):
        subfolders[:] = sorted(name for name in subfolders if name not in SKIPPED_FOLDERS and (name == ".github" or not name.startswith(".")))
        relative = pathlib.Path(folder).relative_to(root).as_posix()
        name = "/" if relative == "." else f"/{relative}"
        for ecosystem, manifests in DEPENDABOT_MANIFESTS.items():
            if any(manifest in files for manifest in manifests):
                found[ecosystem].add(name)
    return found


def dependabot_problems(root):
    path = root / ".github" / "dependabot.yml"
    if not path.exists():
        return [".github/dependabot.yml is missing, so no dependency update is ever proposed"]
    text = path.read_text(encoding="utf-8")
    blocks = {}
    for block in re.split(r"\n(?=  - package-ecosystem:)", text)[1:]:
        ecosystem = re.match(r"  - package-ecosystem:\s*(\S+)", block).group(1)
        folders = set(re.findall(r"\n    directory:\s*(\S+)", block)) | set(re.findall(r"\n      - (/\S*)", block))
        blocks[ecosystem] = (block, folders)
    problems = []
    folders_needed = manifest_folders(root)
    for ecosystem in DEPENDABOT_MANIFESTS:
        if ecosystem not in blocks:
            problems.append(f".github/dependabot.yml does not watch {ecosystem}")
            continue
        block, folders = blocks[ecosystem]
        if not re.search(r"\n      interval:\s*weekly\s*\n", block):
            problems.append(f".github/dependabot.yml checks {ecosystem} on another schedule than weekly")
        if not re.search(r"\n    groups:\n      \S+:\n        patterns: \[\"\*\"\]", block):
            problems.append(f".github/dependabot.yml does not group every {ecosystem} update into one pull request")
        for folder in sorted(folders_needed[ecosystem] - folders):
            problems.append(f".github/dependabot.yml does not watch {ecosystem} in {folder}, which holds one of its manifests")
    return problems


def main(root=ROOT):
    files = workflow_files(root)
    problems = dependabot_problems(root)
    for file in files:
        relative = file.relative_to(root).as_posix()
        problems += problems_in(relative, file.read_text(encoding="utf-8"), relative.startswith(".github/workflows/"))
    for problem in problems:
        print(f"  FAIL {problem}")
    print(f"workflow hygiene: {len(files)} files read; problems found: {len(problems)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(pathlib.Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else ROOT))
