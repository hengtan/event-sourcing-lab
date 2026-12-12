#!/usr/bin/env python3
import base64
import datetime
import hashlib
import hmac
import json
import os
import random
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

IDENTITY = os.environ.get("IDENTITY_URL", "http://identity:8080")
ACCOUNTS = os.environ.get("ACCOUNTS_URL", "http://accounts-api:8080")
TRANSFERS = os.environ.get("TRANSFERS_URL", "http://transfers:8080")
MAILPIT = os.environ.get("MAILPIT_URL", "http://mailpit:8025").rstrip("/")
PASSWORD = os.environ.get("DEMO_PASSWORD", "")
SIGNING_KEY = os.environ.get("AUTH_SIGNING_KEY", "")

if len(PASSWORD) < 12 or (not os.environ.get("SEED_VERIFY") and len(SIGNING_KEY) < 32):
    sys.exit("DEMO_PASSWORD (12+ characters) and AUTH_SIGNING_KEY (32+) are needed")

D, C, W = "deposits", "card-purchases", "withdrawals"
HISTORY_DAYS = int(os.environ.get("SEED_DAYS", "60"))
CLOCK_HEADER = "X-Seed-Clock"

PROFILES = {
    "GBP": {
        "salary": (2850.00, "Salary Acme Ltd"), "rent": (950.00, "Rent"), "save": 400.00, "interest": (3.20, "Interest"),
        "bills": [("Thames Water", 38.00), ("Octopus Energy", 96.40), ("Council Tax", 142.00), ("Vodafone", 28.00)],
        "subs": [("Spotify", 10.99), ("Netflix", 12.99), ("Gym Pure", 29.00)],
        "grocers": ["Tesco", "Sainsbury's", "Waitrose", "Lidl"], "grocery": 46.0,
        "small": [("Pret A Manger", 6.2), ("TfL Travel", 8.4), ("Costa Coffee", 4.1), ("Deliveroo", 21.0), ("Boots", 12.5)],
        "bigs": [("Currys", 389.00), ("John Lewis", 276.50)], "refund": (64.00, "Refund Amazon"), "atm": (60.00, "ATM"),
        "between": [(12, "ana", "diego", 40.00), (27, "diego", "ana", 25.00), (45, "ana", "diego", 60.00)],
        "live_save": 50.00, "live_between": 20.00, "insufficient": 25000.00, "cross": 15.00,
    },
    "USD": {
        "salary": (4200.00, "Payroll Northwind Inc"), "rent": (1450.00, "Rent"), "save": 600.00, "interest": (4.10, "Interest"),
        "bills": [("Con Edison", 96.40), ("Verizon", 78.00), ("Comcast", 64.99), ("Water Board", 41.00)],
        "subs": [("Netflix", 15.49), ("Apple iCloud", 2.99), ("Planet Fitness", 24.99)],
        "grocers": ["Whole Foods", "Trader Joe's", "Kroger", "Safeway"], "grocery": 62.0,
        "small": [("Starbucks", 7.4), ("Uber", 18.5), ("Chipotle", 13.2), ("Walgreens", 16.0), ("Shell", 38.0)],
        "bigs": [("Best Buy", 459.00), ("Home Depot", 318.75)], "refund": (89.00, "Refund Best Buy"), "atm": (80.00, "ATM"),
        "between": [],
        "live_save": 75.00, "live_between": 0.0, "insufficient": 40000.00, "cross": 20.00,
    },
    "BRL": {
        "salary": (6500.00, "Salario Empresa Alfa"), "rent": (1800.00, "Aluguel"), "save": 900.00, "interest": (12.40, "Rendimento"),
        "bills": [("Enel Energia", 187.45), ("Sabesp", 74.20), ("Vivo Fibra", 119.90), ("Condominio", 420.00)],
        "subs": [("Netflix", 39.90), ("Spotify", 21.90), ("Smart Fit", 109.90)],
        "grocers": ["Pao de Acucar", "Zaffari", "Carrefour", "Assai"], "grocery": 168.0,
        "small": [("iFood", 54.0), ("Uber", 28.5), ("Drogasil", 42.0), ("Padaria Central", 18.5), ("Posto Ipiranga", 150.0)],
        "bigs": [("Magazine Luiza", 1290.00), ("Renner", 489.90)], "refund": (250.00, "Estorno Mercado Livre"), "atm": (200.00, "Saque"),
        "between": [],
        "live_save": 150.00, "live_between": 0.0, "insufficient": 90000.00, "cross": 30.00,
    },
}

USERS = [
    {"email": "ana@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": "GBP"},
    {"email": "diego@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": "GBP"},
    {"email": "bruno@us.demo.test", "tenant": "us", "currency": "USD", "profile": "USD"},
    {"email": "carla@br.demo.test", "tenant": "br", "currency": "BRL", "profile": "BRL"},
    {"email": "smoke@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": None},
]


def call(method, url, body=None, token=None, idempotent=False, retry=True, clock=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if clock:
        headers[CLOCK_HEADER] = clock
    key = str(uuid.uuid4()) if idempotent else None
    if key:
        headers["Idempotency-Key"] = key
    data = json.dumps(body).encode() if body is not None else None
    for _ in range(12):
        request = urllib.request.Request(url, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(request, timeout=20) as response:
                raw = response.read()
                return response.status, (json.loads(raw) if raw else None)
        except urllib.error.HTTPError as error:
            raw = error.read()
            if error.code in (429, 503) and retry:
                time.sleep(float(error.headers.get("Retry-After") or 20) + 1)
                continue
            try:
                return error.code, json.loads(raw) if raw else None
            except ValueError:
                return error.code, None
    return 429, None


def confirmation_token(email):
    for _ in range(60):
        try:
            query = urllib.parse.urlencode({"query": f"to:{email}"})
            with urllib.request.urlopen(f"{MAILPIT}/api/v1/search?{query}", timeout=5) as listing:
                messages = json.load(listing).get("messages") or []
            for entry in messages:
                with urllib.request.urlopen(f"{MAILPIT}/api/v1/message/{entry['ID']}", timeout=5) as message:
                    found = re.search(r"[?&]token=([A-Za-z0-9_-]{43})", json.load(message).get("Text") or "")
                if found:
                    return found.group(1)
        except Exception:
            pass
        time.sleep(0.5)
    sys.exit(f"no confirmation e-mail reached the mailbox for {email}")


def sign_in(user):
    status, login = call("POST", f"{IDENTITY}/sessions", {"email": user["email"], "password": PASSWORD})
    if status != 200:
        status, _ = call("POST", f"{IDENTITY}/customers", {"email": user["email"], "password": PASSWORD, "tenant": user["tenant"]})
        if status != 202:
            sys.exit(f"register {user['email']} answered {status}")
        status, _ = call("POST", f"{IDENTITY}/customers/confirm", {"token": confirmation_token(user["email"])})
        if status != 204:
            sys.exit(f"confirm {user['email']} answered {status}")
        status, login = call("POST", f"{IDENTITY}/sessions", {"email": user["email"], "password": PASSWORD})
        if status != 200:
            sys.exit(f"login {user['email']} answered {status}")
    user["token"], user["holder"] = login["accessToken"], login["customerId"]


def list_accounts(user):
    status, listed = call("GET", f"{ACCOUNTS}/accounts", token=user["token"])
    return [a["accountId"] for a in (listed or {}).get("accounts", [])] if status == 200 else []


def balance(user, account):
    status, ledger = call("GET", f"{ACCOUNTS}/accounts/{account}/ledger", token=user["token"])
    return ledger.get("balance") if status == 200 else None


def transfer(user, source, destination, amount):
    status, started = call("POST", f"{TRANSFERS}/transfers", {"fromAccountId": source, "toAccountId": destination, "amount": amount}, user["token"], True)
    if status != 202:
        return f"rejected with HTTP {status}"
    for _ in range(80):
        status, state = call("GET", f"{TRANSFERS}/transfers/{started['transferId']}", token=user["token"])
        if state and state.get("status") not in ("Pending", "Running", "InProgress", "Started"):
            return f"{state.get('status')}" + (f" ({state['failureReason']})" if state.get("failureReason") else "")
        time.sleep(0.5)
    return "still running"



def iso(moment):
    return moment.astimezone(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def build_timeline(user, start, end, rng, partners):
    profile = PROFILES[user["profile"]]
    events, balance = [], {0: 0.0, 1: 0.0}
    big_days = rng.sample(range(10, HISTORY_DAYS - 3), len(profile["bigs"]))
    refund_day = rng.randrange(14, HISTORY_DAYS - 5)

    def at(day, early=False):
        hour = rng.randint(5, 6) if early else rng.randint(8, 21)
        moment = start + datetime.timedelta(days=day, hours=hour, minutes=rng.randint(0, 59), seconds=rng.randint(0, 59))
        return min(moment, end)

    def spend(day, kind, label, amount, account=0):
        amount = round(amount, 2)
        if balance[account] - amount < 50:
            return
        balance[account] -= amount
        events.append({"t": at(day), "type": "move", "user": user, "kind": kind, "account": account, "label": label, "amount": amount})

    def credit(day, label, amount, account=0):
        amount = round(amount, 2)
        balance[account] += amount
        events.append({"t": at(day, early=True), "type": "move", "user": user, "kind": D, "account": account, "label": label, "amount": amount})

    def save(day, amount):
        if balance[0] - amount < 50:
            return
        balance[0] -= amount
        balance[1] += amount
        events.append({"t": at(day), "type": "xfer", "user": user, "to": user, "src": 0, "dst": 1, "amount": amount, "label": "Savings"})

    for day in range(HISTORY_DAYS + 1):
        cycle = day % 30
        if cycle == 0:
            credit(day, profile["salary"][1], profile["salary"][0])
        if cycle == 4:
            spend(day, W, profile["rent"][1], profile["rent"][0])
        if cycle == 5:
            save(day, profile["save"])
        if cycle in (7, 8, 9, 10):
            name, amount = profile["bills"][cycle - 7]
            spend(day, C, name, amount * rng.uniform(0.94, 1.08))
        if cycle in (11, 13, 17):
            name, amount = profile["subs"][[11, 13, 17].index(cycle)]
            spend(day, C, name, amount)
        if cycle == 28:
            credit(day, profile["interest"][1], profile["interest"][0] * rng.uniform(0.9, 1.1), 1)
        if rng.random() < 0.42:
            spend(day, C, rng.choice(profile["grocers"]), profile["grocery"] * rng.uniform(0.4, 1.9))
        if rng.random() < 0.45:
            name, mean = rng.choice(profile["small"])
            spend(day, C, name, mean * rng.uniform(0.6, 1.5))
        if rng.random() < 0.08:
            spend(day, W, profile["atm"][1], profile["atm"][0] * rng.choice([1, 1, 2]))
        if day in big_days:
            name, amount = profile["bigs"][big_days.index(day)]
            spend(day, C, name, amount)
        if day == refund_day:
            credit(day, profile["refund"][1], profile["refund"][0])
        for when, source, target, amount in profile["between"]:
            if when == day and source == user["email"].split("@")[0] and balance[0] - amount >= 50:
                balance[0] -= amount
                events.append({"t": at(day), "type": "xfer", "user": user, "to": partners[target], "src": 0, "dst": 0, "amount": amount, "label": f"To {target}"})
    return events


def service_token(tenant):
    def part(value):
        return base64.urlsafe_b64encode(json.dumps(value, separators=(",", ":")).encode()).rstrip(b"=").decode()

    issued = int(time.time())
    head = part({"alg": "HS256", "typ": "JWT"})
    body = part({"sub": "seed", "role": "service", "tenant": tenant, "jti": uuid.uuid4().hex, "iss": "lab-identity", "aud": "lab", "iat": issued, "nbf": issued, "exp": issued + 240})
    signature = hmac.new(SIGNING_KEY.encode(), f"{head}.{body}".encode(), hashlib.sha256).digest()
    return f"{head}.{body}.{base64.urlsafe_b64encode(signature).rstrip(b'=').decode()}"


def post_move(user, account, kind, amount, label, moment, counterparty=None):
    if kind == C:
        body = {"amount": amount, "merchant": label}
    else:
        body = {"amount": amount, "reference": label if counterparty else f"{label} {moment:%d %b %Y}"}
        if counterparty:
            body["counterpartyAccountId"] = counterparty
    token = service_token(user["tenant"]) if counterparty else user["token"]
    status, _ = call("POST", f"{ACCOUNTS}/accounts/{account}/{kind}", body, token, True, clock=iso(moment))
    if status not in (200, 201, 202):
        sys.exit(f"{kind} {label} for {user['email']} at {iso(moment)} answered {status}")


def post_transfer_out(user, source, destination, amount, reference, moment):
    status, _ = call("POST", f"{ACCOUNTS}/accounts/{source}/transfers-out", {"destinationAccountId": destination, "amount": amount, "reference": reference}, user["token"], True, clock=iso(moment))
    if status not in (200, 201, 202):
        sys.exit(f"transfer-out for {user['email']} at {iso(moment)} answered {status}")


def verify_clock_disabled():
    smoke = next(u for u in USERS if u["email"].startswith("smoke@"))
    sign_in(smoke)
    account = list_accounts(smoke)[0]
    status, _ = call("POST", f"{ACCOUNTS}/accounts/{account}/deposits", {"amount": 1, "reference": "clock check"}, smoke["token"], True, clock="2020-01-01T00:00:00Z")
    if status != 200:
        sys.exit(f"clock check deposit answered {status}")
    line = None
    for _ in range(40):
        status, statement = call("GET", f"{ACCOUNTS}/accounts/{account}/statement", token=smoke["token"])
        line = next((l for l in (statement or {}).get("lines", []) if l.get("reference") == "clock check"), None)
        if line:
            break
        time.sleep(0.5)
    if not line:
        sys.exit("the clock check deposit never reached the statement")
    age = (datetime.datetime.now(datetime.timezone.utc) - datetime.datetime.fromisoformat(line["at"].replace("Z", "+00:00"))).total_seconds()
    if abs(age) > 120:
        sys.exit(f"the seed clock header was honoured after it was disabled (the check event is {age:.0f}s old)")
    print("The seed clock header is ignored now: the check deposit carries the real time.")


if os.environ.get("SEED_VERIFY"):
    verify_clock_disabled()
    sys.exit(0)

print("Seeding the demo customers through the real flow (register, mailbox, confirm, sign in)")
for user in USERS:
    sign_in(user)
    user["accounts"] = list_accounts(user)

fresh = [u for u in USERS if not u["accounts"]]
partial = [u for u in USERS if len(u["accounts"]) == 1]
if partial:
    sys.exit("partially seeded users found (" + ", ".join(u["email"] for u in partial) + "): run scripts/reset-vps.sh for a clean seed")
if not fresh:
    print("  every demo user already has accounts, nothing to do")
    sys.exit(0)

now = datetime.datetime.now(datetime.timezone.utc)
end = now - datetime.timedelta(hours=1)
start = end - datetime.timedelta(days=HISTORY_DAYS)
opened_at = start - datetime.timedelta(days=1)

for user in fresh:
    user["accounts"] = []
    for _ in range(2):
        status, account = call("POST", f"{ACCOUNTS}/accounts", {"holderId": user["holder"], "currency": user["currency"]}, user["token"], True, clock=iso(opened_at))
        if status not in (200, 201):
            sys.exit(f"open account for {user['email']} answered {status}")
        user["accounts"].append(account["accountId"])

by_name = {u["email"].split("@")[0]: u for u in USERS}
timeline = []
for user in fresh:
    if user["profile"]:
        timeline += build_timeline(user, start, end, random.Random(user["email"]), by_name)
timeline.sort(key=lambda e: e["t"])
for event in timeline:
    user = event["user"]
    if event["type"] == "move":
        post_move(user, user["accounts"][event["account"]], event["kind"], event["amount"], event["label"], event["t"])
    else:
        source, target = user["accounts"][event["src"]], event["to"]["accounts"][event["dst"]]
        reference = f"seed:{uuid.uuid4()}"
        post_transfer_out(user, source, target, event["amount"], f"{reference}:debit", event["t"])
        post_move(event["to"], target, D, event["amount"], f"{reference}:credit", event["t"], counterparty=source)
print(f"  {len(timeline)} events over {HISTORY_DAYS} days, {iso(start)} to {iso(end)}")

by_email = {u["email"]: u for u in USERS}
ana, diego, bruno = by_email["ana@uk.demo.test"], by_email["diego@uk.demo.test"], by_email["bruno@us.demo.test"]
steps = []
for u in (ana, diego, bruno, by_email["carla@br.demo.test"]):
    p = PROFILES[u["profile"]]
    steps.append((u, f"{u['email']} main to savings", u["accounts"][0], u["accounts"][1], p["live_save"]))
steps.append((ana, "ana to diego (same tenant)", ana["accounts"][0], diego["accounts"][0], PROFILES["GBP"]["live_between"]))
steps.append((diego, "diego to ana (same tenant)", diego["accounts"][0], ana["accounts"][0], PROFILES["GBP"]["live_between"] / 2))
steps.append((ana, "ana savings to main, more than the balance (insufficient funds)", ana["accounts"][1], ana["accounts"][0], PROFILES["GBP"]["insufficient"]))
steps.append((bruno, "bruno main to ana, a different tenant", bruno["accounts"][0], ana["accounts"][0], PROFILES["USD"]["cross"]))
steps.append((ana, "ana main to bruno, a different tenant", ana["accounts"][0], bruno["accounts"][0], PROFILES["GBP"]["cross"]))
for user, label, source, destination, amount in steps:
    print(f"  transfer {label}: {transfer(user, source, destination, amount)}")

print("Balances")
for u in USERS:
    print("  " + u["email"] + "  " + "  ".join(f"{a[:8]}={balance(u, a)}" for a in u["accounts"]))
print("Done.")
