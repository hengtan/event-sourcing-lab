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
MAILPIT = os.environ.get("MAILPIT_URL", "http://mailpit:8025").rstrip("/")
PASSWORD = os.environ.get("DEMO_PASSWORD", "")

if len(PASSWORD) < 12:
    sys.exit("DEMO_PASSWORD must have at least 12 characters")


def call(method, url, body=None, token=None, idempotent=False):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if idempotent:
        headers["Idempotency-Key"] = str(uuid.uuid4())
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(url, data=data, method=method, headers=headers)
    for _ in range(8):
        try:
            with urllib.request.urlopen(request, timeout=15) as response:
                raw = response.read()
                return response.status, (json.loads(raw) if raw else None)
        except urllib.error.HTTPError as error:
            if error.code != 429:
                return error.code, None
            time.sleep(float(error.headers.get("Retry-After") or 20) + 1)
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


def seed(email, tenant, currency):
    status, login = call("POST", f"{IDENTITY}/sessions", {"email": email, "password": PASSWORD})
    if status != 200:
        status, _ = call("POST", f"{IDENTITY}/customers", {"email": email, "password": PASSWORD, "tenant": tenant})
        if status != 202:
            sys.exit(f"register {email} answered {status}")
        status, _ = call("POST", f"{IDENTITY}/customers/confirm", {"token": confirmation_token(email)})
        if status != 204:
            sys.exit(f"confirm {email} answered {status}")
        status, login = call("POST", f"{IDENTITY}/sessions", {"email": email, "password": PASSWORD})
        if status != 200:
            sys.exit(f"login {email} answered {status}")
    token, holder = login["accessToken"], login["customerId"]
    status, listed = call("GET", f"{ACCOUNTS}/accounts", token=token)
    if status == 200 and (listed or {}).get("accounts"):
        print(f"  {tenant}  {email}  already has an account")
        return
    status, account = call("POST", f"{ACCOUNTS}/accounts", {"holderId": holder, "currency": currency}, token, True)
    if status not in (200, 201):
        sys.exit(f"open account for {email} answered {status}")
    base = f"{ACCOUNTS}/accounts/{account['accountId']}"
    for path, body in [
        ("deposits", {"amount": 4200}),
        ("card-purchases", {"amount": 86.4, "merchant": "Corner Coffee"}),
        ("card-purchases", {"amount": 312.9, "merchant": "City Market"}),
        ("withdrawals", {"amount": 200}),
        ("deposits", {"amount": 950.5}),
    ]:
        status, _ = call("POST", f"{base}/{path}", body, token, True)
        if status not in (200, 201, 202):
            sys.exit(f"{path} for {email} answered {status}")
    print(f"  {tenant}  {email}  {account['accountId']}")


print("Seeding the demo customers through the real flow (register, mailbox, confirm, sign in)")
seed("ana@uk.demo.test", "uk", "GBP")
seed("bruno@us.demo.test", "us", "USD")
seed("carla@br.demo.test", "br", "BRL")
print("Done.")
