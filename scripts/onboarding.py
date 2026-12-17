#!/usr/bin/env python3
"""Prepares a fresh clone to run the lab and says what is missing, without printing any secret.

`bootstrap` writes .env from .env.example and fills every secret the compose file refuses to start without. It is idempotent: a secret
that already has a value is never replaced, and when nothing is missing the file is not rewritten, so running it twice leaves .env byte
for byte as it was. `doctor` checks the tools the lab needs and that each secret in .env has the shape the services accept, and exits
with 1 when something would stop `make lab`.
"""
import base64
import os
import pathlib
import re
import secrets
import shutil
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent

# Every secret the compose file marks with ${NAME:?...}, how many random bytes bootstrap generates and the rule the service applies.
# "base64-exact" and "base64-min" decode the value; "utf8-min" counts the bytes of the text itself, as TokenIssuer and SessionCipher do.
SECRETS = {
    "PRIVACY_MASTER_KEY": (32, "base64-exact"),
    "AUTH_SIGNING_KEY": (48, "utf8-min"),
    "BFF_SESSION_KEY": (48, "utf8-min"),
    "PASSWORD_PEPPER": (32, "base64-min"),
}
MINIMUM_BYTES = 32
MINIMUM_NODE = 20
MINIMUM_DOCKER_MEMORY = 6 * 1024 ** 3


def assignment(name):
    return re.compile(rf"^(?P<prefix>(?:export[ \t]+)?){re.escape(name)}[ \t]*=(?P<value>.*)$", re.MULTILINE)


def last_assignment(text, name):
    """The line compose reads: like a dotenv loader, it accepts an `export ` prefix and the last of two lines wins."""
    matches = list(assignment(name).finditer(text))
    return matches[-1] if matches else None


def read_value(text, name):
    """The value compose reads: a quoted value ends at its closing quote, and an unquoted one at its first " #", which starts
    an inline comment. A "#" with no space before it, as in "= # note" once the leading spaces are gone, is part of the value."""
    match = last_assignment(text, name)
    if match is None:
        return None
    value = match.group("value").strip()
    if value[:1] in ("\"", "'"):
        closing = value.find(value[0], 1)
        if closing > 0:
            return value[1:closing]
    return value.split(" #", 1)[0].rstrip()


def write_private(path, text):
    """Writes a new file that is readable by its owner alone from the moment it exists and then moves it over the old one, so
    a secret is never on disk under the umask mode or under the looser mode an older .env may have had."""
    path = pathlib.Path(path)
    staging = path.with_name(f".{path.name}.{secrets.token_hex(8)}.tmp")
    descriptor = os.open(staging, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8") as handle:
            handle.write(text)
        os.replace(staging, path)
    except BaseException:
        staging.unlink(missing_ok=True)
        raise


def new_secret(size):
    return base64.b64encode(secrets.token_bytes(size)).decode("ascii")


def bootstrap(env_path, template_path, generate=new_secret):
    """Returns the lines to report. Never returns or prints a secret value."""
    report = []
    created = not env_path.exists()
    original = template_path.read_text(encoding="utf-8") if created else env_path.read_text(encoding="utf-8")
    text = original
    for name, (size, _) in SECRETS.items():
        value = read_value(text, name)
        if value:
            report.append(f"kept      {name} (already set)")
            continue
        fresh = generate(size)
        if value is None:
            text = text + ("" if text.endswith("\n") or not text else "\n") + f"{name}={fresh}\n"
        else:
            line = last_assignment(text, name)
            text = text[: line.start()] + f"{line.group('prefix')}{name}={fresh}" + text[line.end():]
        report.append(f"generated {name}")
    if created or text != original:
        write_private(env_path, text)
        report.insert(0, f"{'created' if created else 'updated'}   {env_path.name}")
    else:
        report.insert(0, f"unchanged {env_path.name}")
    return report


def secret_problem(name, value):
    """Why a value would make a service refuse to start, or None when it is accepted."""
    _, rule = SECRETS[name]
    if not value:
        return "is empty"
    if rule == "utf8-min":
        return None if len(value.encode("utf-8")) >= MINIMUM_BYTES else f"has fewer than {MINIMUM_BYTES} bytes"
    try:
        decoded = base64.b64decode(value, validate=True)
    except ValueError:
        return "is not valid base64"
    if rule == "base64-exact" and len(decoded) != MINIMUM_BYTES:
        return f"must decode to exactly {MINIMUM_BYTES} bytes"
    if rule == "base64-min" and len(decoded) < MINIMUM_BYTES:
        return f"must decode to at least {MINIMUM_BYTES} bytes"
    return None


def env_checks(env_path):
    if not env_path.exists():
        return [("fail", ".env", "missing: run make bootstrap")]
    text = env_path.read_text(encoding="utf-8")
    checks = []
    for name in SECRETS:
        problem = secret_problem(name, read_value(text, name))
        checks.append(("ok", name, "set") if problem is None else ("fail", name, f"{problem}: clear it and run make bootstrap"))
    return checks


def run(command):
    try:
        done = subprocess.run(command, capture_output=True, text=True, timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        return None
    return done.stdout.strip() if done.returncode == 0 else None


def tool_checks():
    checks = []
    for tool in ("curl", "openssl", "npm"):
        checks.append(("ok", tool, "found") if shutil.which(tool) else ("fail", tool, "not found on PATH"))

    node = run(["node", "--version"])
    major = int(re.match(r"v(\d+)", node).group(1)) if node and re.match(r"v(\d+)", node) else 0
    checks.append(("ok", "node", node) if major >= MINIMUM_NODE else ("fail", "node", f"needs {MINIMUM_NODE} or newer, found {node or 'none'}"))

    if not shutil.which("docker"):
        return checks + [("fail", "docker", "not found on PATH")]
    compose = run(["docker", "compose", "version", "--short"])
    checks.append(("ok", "docker compose", compose) if compose else ("fail", "docker compose", "the v2 plugin is missing"))
    memory = run(["docker", "info", "--format", "{{.MemTotal}}"])
    if memory is None:
        checks.append(("fail", "docker daemon", "not reachable: start Docker"))
    elif memory.isdigit() and int(memory) < MINIMUM_DOCKER_MEMORY:
        checks.append(("warn", "docker memory", f"{int(memory) / 1024 ** 3:.1f} GiB; the full lab wants about 6 GiB"))
    else:
        checks.append(("ok", "docker daemon", "reachable"))
    return checks


def doctor(env_path, include_tools=True):
    checks = (tool_checks() if include_tools else []) + env_checks(env_path)
    for status, name, detail in checks:
        print(f"  {status:<4} {name}: {detail}")
    failed = [name for status, name, _ in checks if status == "fail"]
    print("doctor: ready" if not failed else f"doctor: fix {', '.join(failed)} before make lab")
    return 1 if failed else 0


def main(argv):
    env_path = pathlib.Path(os.environ.get("LAB_ENV_FILE", ROOT / ".env"))
    template_path = ROOT / ".env.example"
    if argv[1:] == ["bootstrap"]:
        for line in bootstrap(env_path, template_path):
            print(f"  {line}")
        return 0
    if argv[1:] == ["doctor"]:
        return doctor(env_path)
    print("usage: onboarding.py bootstrap|doctor", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
