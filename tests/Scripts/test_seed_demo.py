import json
import os
import pathlib
import secrets
import subprocess
import tempfile
import time
import threading
import unittest
import urllib.parse
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = pathlib.Path(__file__).resolve().parents[2]
PASSWORD = "demo-password-123"
EMAILS = ["ana@uk.demo.test", "bruno@us.demo.test", "carla@br.demo.test"]
POSTINGS = ("deposits", "card-purchases", "withdrawals")


class FakeLab:
    """Identity, Accounts and Mailpit as the seed sees them over HTTP, with the rules it relies on:
    registering a pending e-mail again revokes the old link and mails a new one, a login fails until the
    e-mail is confirmed, and a write answered once for an Idempotency-Key is replayed for that key."""

    def __init__(self):
        self.lock = threading.Lock()
        self.customers = {}
        self.tokens = {}
        self.mails = []
        self.accounts = {}
        self.replies = {}
        self.effects = []
        self.fail = set()
        self.hide_accounts = False
        self.mail_hidden_for = 0
        self.console_status = {}
        self.throttled = 0

    def mail(self, to, token=None):
        text = f"Confirm at http://localhost:5173/confirm?token={token}" if token else "You already have an account."
        self.mails.append({"ID": str(len(self.mails)), "To": to, "Text": text, "hidden": self.mail_hidden_for})

    def issue(self, email):
        customer = self.customers[email]
        for value, owner in list(self.tokens.items()):
            if owner == email:
                del self.tokens[value]
        token = secrets.token_urlsafe(32)[:43].ljust(43, "x")
        self.tokens[token] = email
        self.mail(email, token)
        return customer

    def register(self, email, password, tenant):
        existing = self.customers.get(email)
        if existing is None:
            self.customers[email] = {"id": str(uuid.uuid4()), "password": password, "tenant": tenant, "pending": True}
            self.issue(email)
        elif existing["pending"]:
            existing["password"] = password
            self.issue(email)
        else:
            self.mail(email)

    def pending(self, email, password=PASSWORD, tenant="us"):
        self.register(email, password, tenant)
        self.tokens.clear()

    def entries(self, email):
        holder = self.customers[email]["id"]
        return [effect for effect in self.effects if effect[0] == holder]

    def forget_keys(self):
        self.replies.clear()

    def handle(self, method, path, query, headers, body):
        with self.lock:
            for rule in self.fail:
                if rule[0] == method and path.startswith(rule[1]) and rule[2] in json.dumps(body or {}):
                    self.fail.discard(rule)
                    return 500, {"title": "injected"}
            if path == "/api/v1/search":
                to = urllib.parse.parse_qs(query)["query"][0].removeprefix("to:")
                visible = []
                for message in reversed(self.mails):
                    if message["To"] != to:
                        continue
                    if message["hidden"] > 0:
                        message["hidden"] -= 1
                        continue
                    visible.append({"ID": message["ID"]})
                return 200, {"messages": visible}
            if path.startswith("/api/v1/message/"):
                message = self.mails[int(path.rsplit("/", 1)[1])]
                return 200, {"Text": message["Text"]}
            if path == "/customers" and method == "POST":
                self.register(body["email"], body["password"], body["tenant"])
                return 202, {}
            if path == "/customers/confirm":
                email = self.tokens.pop(body["token"], None)
                if email is None:
                    return 400, {"title": "identity.invalid_confirmation"}
                self.customers[email]["pending"] = False
                return 204, None
            if path in ("/sessions", "/bff/session") and self.throttled > 0:
                self.throttled -= 1
                return 429, {"title": "rate_limited"}
            if path == "/sessions":
                customer = self.customers.get(body["email"])
                if customer is None or customer["pending"] or customer["password"] != body["password"]:
                    return 401, {"title": "identity.invalid_credentials"}
                return 200, {"accessToken": "t-" + customer["id"], "customerId": customer["id"]}
            if path == "/bff/session":
                return self.console_status.get(body["email"], 200), {}
            holder = headers.get("Authorization", "").removeprefix("Bearer t-")
            if method == "GET" and path.startswith("/accounts/") and path.endswith("/ledger"):
                account = self.accounts.get(path.split("/")[2])
                if account is None or account["holder"] != holder:
                    return 404, {}
                written = sum(1 for effect in self.effects if effect[1] == account["id"])
                return 200, {"accountId": account["id"], "currency": account["currency"], "version": written}
            if path == "/accounts" and method == "GET":
                owned = [] if self.hide_accounts else [a for a in self.accounts.values() if a["holder"] == holder]
                return 200, {"accounts": [{"accountId": a["id"], "currency": a["currency"], "tenantId": "x"} for a in owned]}
            if method == "POST" and path.startswith("/accounts"):
                key = (holder, headers["Idempotency-Key"])
                if key in self.replies:
                    return 200, self.replies[key]
                if path == "/accounts":
                    account = {"id": str(uuid.uuid4()), "holder": holder, "currency": body["currency"]}
                    self.accounts[account["id"]] = account
                    reply = {"accountId": account["id"]}
                else:
                    _, _, account, kind = path.split("/")
                    if kind not in POSTINGS or self.accounts[account]["holder"] != holder:
                        return 404, {}
                    self.effects.append((holder, account, kind, body["amount"]))
                    reply = {"accountId": account}
                self.replies[key] = reply
                return 201, reply
            return 404, {}


def serve(lab):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def answer(self, method):
            parsed = urllib.parse.urlparse(self.path)
            length = int(self.headers.get("Content-Length") or 0)
            body = json.loads(self.rfile.read(length)) if length else None
            status, reply = lab.handle(method, parsed.path, parsed.query, dict(self.headers), body)
            payload = b"" if reply is None else json.dumps(reply).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

        def do_GET(self):
            self.answer("GET")

        def do_POST(self):
            self.answer("POST")

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


class Seed(unittest.TestCase):
    def setUp(self):
        self.lab = FakeLab()
        self.server = serve(self.lab)
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"

    def seed(self, password=PASSWORD, accounts=None):
        env = dict(os.environ, IDENTITY_URL=self.url, ACCOUNTS_URL=accounts or self.url, MAILPIT_URL=self.url,
                   DEMO_PASSWORD=password, MAILBOX_ATTEMPTS="6", LAB_RETRY_SECONDS="0.1")
        return subprocess.run(["bash", str(ROOT / "scripts" / "seed-demo.sh")], env=env, capture_output=True, text=True, timeout=120)

    def assert_fully_seeded(self):
        for email in EMAILS:
            customer = self.lab.customers[email]
            self.assertFalse(customer["pending"], email)
            owned = [a for a in self.lab.accounts.values() if a["holder"] == customer["id"]]
            self.assertEqual(len(owned), 1, email)
            self.assertEqual([e[2] for e in self.lab.entries(email)],
                             ["deposits", "card-purchases", "card-purchases", "withdrawals", "deposits"], email)

    def test_a_fresh_run_gives_each_customer_one_account_and_five_entries(self):
        run = self.seed()

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assert_fully_seeded()
        self.assertEqual(run.stdout.count("  seeded"), 3)

    def test_a_second_run_writes_nothing_and_says_so_for_every_customer(self):
        self.seed()
        effects, accounts = list(self.lab.effects), dict(self.lab.accounts)

        run = self.seed()

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(self.lab.effects, effects)
        self.assertEqual(self.lab.accounts, accounts)
        self.assertEqual(run.stdout.count("already seeded, nothing written"), 3)

    def test_a_rerun_after_the_idempotency_keys_expired_still_writes_nothing(self):
        self.seed()
        effects, accounts = list(self.lab.effects), dict(self.lab.accounts)
        self.lab.forget_keys()

        run = self.seed()

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(self.lab.effects, effects)
        self.assertEqual(self.lab.accounts, accounts)

    def test_a_rerun_before_the_account_list_shows_the_account_replays_the_same_keys(self):
        self.lab.hide_accounts = True
        self.seed()

        run = self.seed()

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assert_fully_seeded()

    def test_a_run_that_died_on_bruno_is_finished_by_the_next_one_without_touching_ana(self):
        self.lab.fail.add(("POST", "/accounts", "\"USD\""))
        first = self.seed()
        self.assertNotEqual(first.returncode, 0)
        self.assertNotIn("carla@br.demo.test", self.lab.customers)
        ana = list(self.lab.entries("ana@uk.demo.test"))

        second = self.seed()

        self.assertEqual(second.returncode, 0, second.stderr)
        self.assert_fully_seeded()
        self.assertEqual(self.lab.entries("ana@uk.demo.test"), ana)

    def test_a_run_that_died_on_a_posting_is_finished_by_the_next_one(self):
        self.lab.fail.add(("POST", "/accounts/", "312.9"))
        first = self.seed()
        self.assertNotEqual(first.returncode, 0)
        self.assertIn("posting entry 3 of 5 (card-purchases) for ana@uk.demo.test failed", first.stderr)
        self.assertEqual([e[2] for e in self.lab.entries("ana@uk.demo.test")], ["deposits", "card-purchases"])

        second = self.seed()

        self.assertEqual(second.returncode, 0, second.stderr)
        self.assert_fully_seeded()
        self.assertIn("ana@uk.demo.test", second.stdout)
        self.assertNotIn("already seeded", second.stdout.split("ana@uk.demo.test", 1)[1].splitlines()[0])

    def test_a_run_that_died_on_a_posting_is_finished_once_even_after_the_keys_expired(self):
        self.lab.fail.add(("POST", "/accounts/", "\"amount\": 200"))
        self.assertNotEqual(self.seed().returncode, 0)
        self.lab.forget_keys()

        run = self.seed()

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assert_fully_seeded()

    def test_a_rejected_registration_names_the_customer_instead_of_ending_silently(self):
        self.lab.fail.add(("POST", "/customers", "ana@uk.demo.test"))

        run = self.seed()

        self.assertNotEqual(run.returncode, 0)
        self.assertIn("registering ana@uk.demo.test failed", run.stderr)
        self.assertEqual(self.lab.effects, [])

    def test_accounts_that_do_not_answer_are_named_instead_of_ending_silently(self):
        closed = ThreadingHTTPServer(("127.0.0.1", 0), BaseHTTPRequestHandler)
        port = closed.server_address[1]
        closed.server_close()

        run = self.seed(accounts=f"http://127.0.0.1:{port}")

        self.assertNotEqual(run.returncode, 0)
        self.assertIn("listing the accounts of ana@uk.demo.test failed", run.stderr)

    def test_a_sign_in_still_rate_limited_after_every_retry_registers_nothing(self):
        self.seed()
        mails, effects = len(self.lab.mails), list(self.lab.effects)
        self.lab.throttled = 100

        run = self.seed()

        self.assertNotEqual(run.returncode, 0)
        self.assertIn("still rate limited after 8 tries", run.stderr)
        self.assertNotIn("DEMO_PASSWORD", run.stderr)
        self.assertEqual(len(self.lab.mails), mails)
        self.assertEqual(self.lab.effects, effects)

    def test_a_customer_left_unconfirmed_is_confirmed_with_the_new_link_on_the_next_run(self):
        self.lab.pending("bruno@us.demo.test")
        self.lab.mail("bruno@us.demo.test", "s" * 43)
        self.lab.mail_hidden_for = 2

        run = self.seed()

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assert_fully_seeded()

    def test_a_rate_limited_sign_in_waits_and_tries_again_instead_of_registering(self):
        self.seed()
        effects = list(self.lab.effects)
        self.lab.throttled = 3

        run = self.seed()

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertIn("rate limiting", run.stderr)
        self.assertEqual(self.lab.effects, effects)
        self.assertEqual(run.stdout.count("already seeded, nothing written"), 3)

    def test_a_wrong_password_stops_before_any_money_moves(self):
        self.seed()
        effects, accounts = list(self.lab.effects), dict(self.lab.accounts)

        run = self.seed(password="not-the-seeded-password")

        self.assertNotEqual(run.returncode, 0)
        self.assertIn("DEMO_PASSWORD", run.stderr)
        self.assertEqual(self.lab.effects, effects)
        self.assertEqual(self.lab.accounts, accounts)


class ConsoleGate(unittest.TestCase):
    def setUp(self):
        self.lab = FakeLab()
        self.server = serve(self.lab)
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"

    def gate(self, console):
        script = f'set -euo pipefail; . "{ROOT}/scripts/lib/demo-customers.sh"; verify_console_sign_ins "$1" "{PASSWORD}"'
        env = dict(os.environ, LAB_RETRY_SECONDS="0.1")
        return subprocess.run(["bash", "-c", script, "gate", console], env=env, capture_output=True, text=True, timeout=60)

    def test_every_demo_customer_signing_in_opens_the_gate(self):
        run = self.gate(self.url)

        self.assertEqual(run.returncode, 0, run.stderr)
        for email in EMAILS:
            self.assertIn(email, run.stdout)

    def test_a_rate_limited_console_sign_in_is_tried_again(self):
        self.lab.throttled = 4

        run = self.gate(self.url)

        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(run.stdout.count("signs in through the console"), 3)

    def test_ana_alone_signing_in_does_not_open_the_gate(self):
        self.lab.console_status = {"bruno@us.demo.test": 401, "carla@br.demo.test": 401}

        run = self.gate(self.url)

        self.assertNotEqual(run.returncode, 0)
        self.assertIn("bruno@us.demo.test", run.stderr)
        self.assertIn("carla@br.demo.test", run.stderr)

    def test_a_console_that_does_not_answer_is_reported_instead_of_ending_the_script_silently(self):
        closed = ThreadingHTTPServer(("127.0.0.1", 0), BaseHTTPRequestHandler)
        port = closed.server_address[1]
        closed.server_close()

        run = self.gate(f"http://127.0.0.1:{port}")

        self.assertNotEqual(run.returncode, 0)
        self.assertIn("returned 000 instead of 200", run.stderr)


class LabStop(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = pathlib.Path(folder.name)
        (self.folder / ".lab").mkdir()

    def start(self, name):
        program = self.folder / name
        program.write_text("#!/bin/sh\nsleep 60\n", encoding="utf-8")
        program.chmod(0o755)
        process = subprocess.Popen([str(program)])
        self.addCleanup(process.wait)
        self.addCleanup(process.kill)
        time.sleep(0.3)
        (self.folder / ".lab" / "web.pid").write_text(str(process.pid), encoding="utf-8")
        return process

    def stop(self):
        return subprocess.run(["make", "-s", "-C", str(self.folder), "-f", str(ROOT / "Makefile"), "lab-stop"],
                              capture_output=True, text=True, timeout=30)

    def test_the_console_it_started_is_stopped(self):
        console = self.start("vite")

        run = self.stop()

        self.assertIn("console stopped", run.stdout)
        self.assertIsNotNone(console.wait(timeout=10))
        self.assertFalse((self.folder / ".lab" / "web.pid").exists())

    def test_a_process_that_reused_the_pid_is_left_alone(self):
        other = self.start("someone-else")

        run = self.stop()

        self.assertIn("not the console any more", run.stdout)
        self.assertIsNone(other.poll())
        self.assertFalse((self.folder / ".lab" / "web.pid").exists())


if __name__ == "__main__":
    unittest.main()
