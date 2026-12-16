#!/usr/bin/env python3
"""Asks the running stack, after a CI job's traffic, whether it is still sound; the suites only check what each request answered.

Three questions, each answered by the system itself rather than by the test that drove it:

- The book balances: the ledger's trial balance, read with an operator token for every tenant of the demo catalog, is balanced and
  sums to zero. A test asserts the journals it posted; this sees every journal any test posted, so a leg that slipped through
  unbalanced shows up even if no test looked at that account.
- No outbox row is stuck: every Postgres database with an outbox table drains to zero unpublished rows within OUTBOX_WAIT_SECONDS.
  The traffic has stopped, so a row still waiting after that is an event that was committed and never delivered.
- No message died: every Kafka topic ending in .dlq is empty. A handler that exhausted its retries is a failure even when the request
  that caused it was answered with 202.

The stack jobs run on a fresh stack and none of their suites poisons a message on purpose, so any dead letter here is a defect. The
token is minted from AUTH_SIGNING_KEY in .env, as scripts/demo-product.sh does, and is never printed.
"""
import base64
import hashlib
import hmac
import json
import os
import pathlib
import shlex
import subprocess
import sys
import time
import urllib.error
import urllib.request
import uuid

ROOT = pathlib.Path(__file__).resolve().parent.parent
TENANTS = ("default", "uk", "us", "br")
PROFILES = "core saga checkout services transfers ledger"
KAFKA_BIN = "/opt/kafka/bin"


def env_file(path):
    values = {}
    if path.exists():
        for line in path.read_text(encoding="utf-8").splitlines():
            if "=" in line and not line.lstrip().startswith("#"):
                key, value = line.split("=", 1)
                values[key.strip()] = value.strip()
    return values


def operator_token(key, tenant, minutes=5):
    encode = lambda raw: base64.urlsafe_b64encode(raw).rstrip(b"=")
    now = int(time.time())
    head = encode(json.dumps({"alg": "HS256", "typ": "JWT"}, separators=(",", ":")).encode())
    claims = {"sub": "ci-invariants", "role": "operator", "tenant": tenant, "jti": uuid.uuid4().hex, "iss": "lab-identity", "aud": "lab",
              "iat": now, "nbf": now, "exp": now + minutes * 60}
    body = encode(json.dumps(claims, separators=(",", ":")).encode())
    signature = encode(hmac.new(key.encode(), head + b"." + body, hashlib.sha256).digest())
    return (head + b"." + body + b"." + signature).decode()


def trial_balance_problems(answers):
    """answers maps each tenant to (HTTP status, parsed body or None)."""
    problems = []
    for tenant, (status, body) in sorted(answers.items()):
        if status != 200 or not isinstance(body, dict):
            problems.append(f"the trial balance of tenant {tenant} did not answer (HTTP {status})")
        elif body.get("balanced") is not True or body.get("sumMinor") != 0:
            problems.append(f"the book of tenant {tenant} does not balance: balanced={body.get('balanced')} sumMinor={body.get('sumMinor')}")
    return problems


def outbox_problems(rows):
    """rows are (database, unpublished rows, age in seconds of the oldest one), read after the wait ran out.

    No outbox at all is a failure too: the stack always has some, so finding none means the lookup no longer sees them (a moved schema,
    a renamed table) and the check would otherwise pass without having checked anything."""
    if not rows:
        return ["no Postgres database has an outbox table, so no outbox was checked"]
    return [f"the outbox of database {database} still holds {pending} unpublished rows, the oldest {age:.0f} s old"
            for database, pending, age in rows if pending > 0]


def dead_letter_problems(offsets):
    """offsets maps each dead-letter topic to the number of messages it holds. Finding no topic ending in .dlq fails, for the same reason."""
    if not offsets:
        return ["no Kafka topic ends in .dlq, so no dead letter was checked"]
    return [f"{count} message(s) went to the dead-letter topic {topic}" for topic, count in sorted(offsets.items()) if count > 0]


def parse_offsets(output):
    """Sums kafka-get-offsets output (topic:partition:offset per line) by topic."""
    totals = {}
    for line in output.splitlines():
        parts = line.strip().rsplit(":", 2)
        if len(parts) == 3 and parts[1].isdigit() and parts[2].lstrip("-").isdigit():
            totals[parts[0]] = totals.get(parts[0], 0) + max(int(parts[2]), 0)
    return totals


class Stack:
    def __init__(self, root, values, profiles):
        self.values = values
        self.compose = ["docker", "compose", "-f", str(root / "infra" / "docker-compose.yml"), "--env-file", str(root / ".env")]
        for profile in profiles.split():
            self.compose += ["--profile", profile]
        self.ledger = os.environ.get("LEDGER_URL", f"http://localhost:{values.get('LEDGER_PORT', '5089')}")

    def exec(self, service, *command):
        done = subprocess.run([*self.compose, "exec", "-T", service, *command], capture_output=True, text=True, check=False)
        if done.returncode != 0:
            raise RuntimeError(f"{service}: {shlex.join(command[:3])} failed: {done.stderr.strip()[:300]}")
        return done.stdout

    def trial_balances(self):
        key = self.values.get("AUTH_SIGNING_KEY") or os.environ.get("AUTH_SIGNING_KEY", "")
        if not key:
            raise RuntimeError("AUTH_SIGNING_KEY is not in .env, so no operator token can be minted")
        answers = {}
        for tenant in TENANTS:
            request = urllib.request.Request(f"{self.ledger}/ledger/trial-balance", headers={"Authorization": f"Bearer {operator_token(key, tenant)}"})
            try:
                with urllib.request.urlopen(request, timeout=15) as response:
                    answers[tenant] = (response.status, json.loads(response.read()))
            except urllib.error.HTTPError as error:
                answers[tenant] = (error.code, None)
            except (urllib.error.URLError, TimeoutError, ValueError) as error:
                answers[tenant] = (f"unreachable: {error}", None)
        return answers

    def psql(self, database, sql):
        user = self.values.get("POSTGRES_USER", "lab")
        return self.exec("postgres", "psql", "-U", user, "-d", database, "-v", "ON_ERROR_STOP=1", "-Atc", sql).strip()

    def outboxes(self):
        databases = self.psql(self.values.get("POSTGRES_DB", "ledger"), "SELECT datname FROM pg_database WHERE NOT datistemplate ORDER BY 1").split()
        rows = []
        for database in databases:
            if self.psql(database, "SELECT to_regclass('outbox') IS NOT NULL") != "t":
                continue
            pending, age = self.psql(database, "SELECT count(*), coalesce(extract(epoch FROM now() - min(created_at)), 0)::float8 FROM outbox WHERE published_at IS NULL").split("|")
            rows.append((database, int(pending), float(age)))
        return rows

    def dead_letters(self):
        topics = [t for t in self.exec("kafka", f"{KAFKA_BIN}/kafka-topics.sh", "--bootstrap-server", "localhost:9092", "--list").split() if t.endswith(".dlq")]
        if not topics:
            return {}
        output = self.exec("kafka", f"{KAFKA_BIN}/kafka-get-offsets.sh", "--bootstrap-server", "localhost:9092", "--topic", "|".join(t.replace(".", "\\.") for t in topics))
        totals = parse_offsets(output)
        return {topic: totals.get(topic, 0) for topic in topics}


def main():
    root = pathlib.Path(os.environ.get("LAB_ROOT", ROOT))
    stack = Stack(root, env_file(root / ".env"), os.environ.get("LAB_PROFILES", PROFILES))
    wait = int(os.environ.get("OUTBOX_WAIT_SECONDS", "90"))
    problems = []
    try:
        balances = stack.trial_balances()
        problems += trial_balance_problems(balances)
        print(f"ci-invariants: trial balance read for {', '.join(sorted(balances))}")
        deadline = time.monotonic() + wait
        rows = stack.outboxes()
        while outbox_problems(rows) and time.monotonic() < deadline:
            time.sleep(3)
            rows = stack.outboxes()
        problems += outbox_problems(rows)
        print(f"ci-invariants: {len(rows)} outbox table(s) read: {', '.join(f'{d}={p}' for d, p, _ in rows) or 'none'}")
        letters = stack.dead_letters()
        problems += dead_letter_problems(letters)
        print(f"ci-invariants: {len(letters)} dead-letter topic(s) read")
    except RuntimeError as error:
        problems.append(str(error))
    for problem in problems:
        print(f"  FAIL {problem}", file=sys.stderr)
    print(f"ci-invariants: problems found: {len(problems)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
