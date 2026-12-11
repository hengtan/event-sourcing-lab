#!/usr/bin/env python3
import json
import os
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

if len(PASSWORD) < 12:
    sys.exit("DEMO_PASSWORD must have at least 12 characters")

D, C, W = "deposits", "card-purchases", "withdrawals"

PROFILES = {
    "GBP": {
        "main": [
            (D, 2850.00, "Salary Acme Ltd"), (C, 64.30, "Tesco"), (C, 4.85, "Pret A Manger"), (C, 89.99, "Thames Water"),
            (C, 112.40, "Octopus Energy"), (C, 28.00, "Vodafone"), (W, 100.00, "ATM Oxford Street"), (C, 47.60, "Waterstones"),
            (C, 16.50, "TfL Travel"), (D, 120.00, "Refund Amazon"), (C, 53.20, "Sainsbury's"), (W, 60.00, "ATM King's Cross"),
            (C, 9.99, "Spotify"),
        ],
        "savings": [(D, 500.00, "Opening savings"), (D, 250.00, "Monthly saving")],
        "to_savings": 600.00, "insufficient": 25000.00, "cross": 15.00, "between": 75.00,
    },
    "USD": {
        "main": [
            (D, 4200.00, "Payroll Northwind Inc"), (C, 87.15, "Whole Foods"), (C, 14.20, "Starbucks"), (C, 96.40, "Con Edison"),
            (C, 129.00, "Verizon"), (C, 31.75, "Uber"), (W, 200.00, "ATM Broadway"), (C, 15.49, "Netflix"),
            (C, 64.90, "Target"), (D, 180.00, "Refund Best Buy"), (C, 42.30, "Walgreens"), (W, 80.00, "ATM 5th Avenue"),
            (C, 11.99, "Apple iCloud"),
        ],
        "savings": [(D, 800.00, "Opening savings"), (D, 300.00, "Monthly saving")],
        "to_savings": 900.00, "insufficient": 40000.00, "cross": 20.00, "between": 90.00,
    },
    "BRL": {
        "main": [
            (D, 6500.00, "Salario Empresa Alfa"), (C, 238.70, "Pao de Acucar"), (C, 54.90, "iFood"), (C, 187.45, "Enel Energia"),
            (C, 119.90, "Vivo Fibra"), (C, 36.80, "Uber"), (W, 300.00, "Saque Caixa Eletronico"), (C, 39.90, "Netflix"),
            (C, 156.00, "Drogasil"), (D, 250.00, "Estorno Mercado Livre"), (C, 92.35, "Zaffari"), (W, 150.00, "Saque Banco24Horas"),
            (C, 21.90, "Spotify"),
        ],
        "savings": [(D, 1200.00, "Reserva inicial"), (D, 400.00, "Aporte mensal")],
        "to_savings": 1500.00, "insufficient": 90000.00, "cross": 30.00, "between": 120.00,
    },
}

USERS = [
    {"email": "ana@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": "GBP"},
    {"email": "diego@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": "GBP"},
    {"email": "bruno@us.demo.test", "tenant": "us", "currency": "USD", "profile": "USD"},
    {"email": "carla@br.demo.test", "tenant": "br", "currency": "BRL", "profile": "BRL"},
    {"email": "smoke@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": None},
]


def call(method, url, body=None, token=None, idempotent=False, retry=True):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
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


def open_account(user):
    status, account = call("POST", f"{ACCOUNTS}/accounts", {"holderId": user["holder"], "currency": user["currency"]}, user["token"], True)
    if status not in (200, 201):
        sys.exit(f"open account for {user['email']} answered {status}")
    return account["accountId"]


def move(user, account, kind, amount, label):
    body = {"amount": amount, "merchant": label} if kind == C else {"amount": amount, "reference": label}
    status, _ = call("POST", f"{ACCOUNTS}/accounts/{account}/{kind}", body, user["token"], True)
    if status not in (200, 201, 202):
        sys.exit(f"{kind} {label} for {user['email']} answered {status}")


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

for user in fresh:
    user["accounts"] = [open_account(user), open_account(user)]

for user in fresh:
    profile = PROFILES.get(user["profile"] or "")
    if not profile:
        print(f"  {user['email']}: two empty accounts (used by the smoke check)")
        continue
    main, savings = user["accounts"]
    for kind, amount, label in profile["main"]:
        move(user, main, kind, amount, label)
    for kind, amount, label in profile["savings"]:
        move(user, savings, kind, amount, label)
    print(f"  {user['email']}: {len(profile['main']) + len(profile['savings'])} movements")

by_email = {u["email"]: u for u in USERS}
ana, diego, bruno = by_email["ana@uk.demo.test"], by_email["diego@uk.demo.test"], by_email["bruno@us.demo.test"]
steps = []
for u in (ana, diego, bruno, by_email["carla@br.demo.test"]):
    p = PROFILES[u["profile"]]
    steps.append((u, f"{u['email']} main to savings", u["accounts"][0], u["accounts"][1], p["to_savings"]))
steps.append((ana, "ana to diego (same tenant)", ana["accounts"][0], diego["accounts"][0], PROFILES["GBP"]["between"]))
steps.append((diego, "diego to ana (same tenant)", diego["accounts"][0], ana["accounts"][0], PROFILES["GBP"]["between"] / 3))
steps.append((ana, "ana savings to main, more than the balance (insufficient funds)", ana["accounts"][1], ana["accounts"][0], PROFILES["GBP"]["insufficient"]))
steps.append((bruno, "bruno main to ana, a different tenant", bruno["accounts"][0], ana["accounts"][0], PROFILES["USD"]["cross"]))
steps.append((ana, "ana main to bruno, a different tenant", ana["accounts"][0], bruno["accounts"][0], PROFILES["GBP"]["cross"]))
for user, label, source, destination, amount in steps:
    print(f"  transfer {label}: {transfer(user, source, destination, amount)}")

print("Balances")
for u in USERS:
    print("  " + u["email"] + "  " + "  ".join(f"{a[:8]}={balance(u, a)}" for a in u["accounts"]))
print("Done.")
