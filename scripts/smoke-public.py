#!/usr/bin/env python3
import http.client
import json
import os
import ssl
import sys
import threading
import time
import urllib.parse
import uuid

URL = os.environ.get("LAB_URL", "https://lab.mocktstudio.com").rstrip("/")
EMAIL = os.environ.get("DEMO_EMAIL", "smoke@uk.demo.test")
PASSWORD = os.environ.get("DEMO_PASSWORD", "")
parsed = urllib.parse.urlparse(URL)
HOST = parsed.netloc
COOKIE = "__Host-lab_session" if parsed.scheme == "https" else "lab_session"
ORIGIN = URL
context = ssl.create_default_context()
checks = []


def check(condition, message):
    checks.append((bool(condition), message))
    print(("ok   " if condition else "FAIL ") + message, flush=True)
    if not condition:
        sys.exit(f"smoke failed: {message}")


def connect(timeout=20):
    if parsed.scheme == "https":
        return http.client.HTTPSConnection(parsed.hostname, parsed.port or 443, timeout=timeout, context=context)
    return http.client.HTTPConnection(parsed.hostname, parsed.port or 80, timeout=timeout)


class Session:
    def __init__(self):
        self.cookie = None
        self.set_cookie_lines = []

    def request(self, method, path, body=None, headers=None, csrf=True, origin=True, key=False):
        h = {"Accept": "application/json"}
        if body is not None:
            h["Content-Type"] = "application/json"
        if csrf:
            h["X-Lab-Csrf"] = "1"
        if origin:
            h["Origin"] = ORIGIN
        if key:
            h["Idempotency-Key"] = str(uuid.uuid4())
        if self.cookie:
            h["Cookie"] = f"{COOKIE}={self.cookie}"
        h.update(headers or {})
        conn = connect()
        conn.request(method, path, json.dumps(body) if body is not None else None, h)
        response = conn.getresponse()
        raw = response.read()
        for name, value in response.getheaders():
            if name.lower() == "set-cookie":
                self.set_cookie_lines.append(value)
                pair = value.split(";")[0]
                key_name, _, val = pair.partition("=")
                if key_name == COOKIE:
                    self.cookie = val or None
        try:
            data = json.loads(raw) if raw else None
        except ValueError:
            data = raw.decode("utf-8", "replace")
        conn.close()
        return response.status, data, dict((k.lower(), v) for k, v in response.getheaders())


def plain_get(path):
    conn = connect()
    conn.request("GET", path, headers={"Accept": "*/*"})
    response = conn.getresponse()
    raw = response.read()
    headers = dict((k.lower(), v) for k, v in response.getheaders())
    conn.close()
    return response.status, headers, raw


def docs_checks():
    import re

    status, console, _ = plain_get("/")
    status, headers, html = plain_get("/docs/")
    text = html.decode("utf-8", "replace")
    check(status in (200, 302, 301), "the public docs answer at /docs/")
    status, headers, en = plain_get("/docs/en/")
    text = en.decode("utf-8", "replace")
    check(status == 200 and "Event Sourcing Lab" in text and 'lang="en"' in text, "the public docs load in English at /docs/en/")
    csp = headers.get("content-security-policy", "")
    check("default-src 'self'" in csp and "'unsafe-inline'" not in csp.split("script-src")[1].split(";")[0], "the public docs keep a strict CSP without inline scripts")
    check(csp != console.get("content-security-policy") and "script-src 'self';" in console.get("content-security-policy", ""), "the console CSP is unchanged and different from the docs CSP")
    check(headers.get("x-content-type-options") == "nosniff" and "," not in headers.get("x-content-type-options", ""), "docs security headers are not duplicated")
    check(console.get("content-security-policy", "").count("default-src") == 1, "the console sends one CSP")
    status, _, pt = plain_get("/docs/pt/")
    check(status == 200 and 'lang="pt-BR"' in pt.decode("utf-8", "replace"), "the Portuguese docs load at /docs/pt/")
    status, _, tour = plain_get("/docs/en/tour/3-the-money-path/")
    check(status == 200 and b"outbox" in tour.lower(), "a tour step loads")
    status, _, decisions = plain_get("/docs/en/decisions/")
    check(status == 200, "the decisions page loads")
    status, _, ref = plain_get("/docs/en/reference/")
    check(status == 200 and b"scalar" in ref.lower(), "the API reference page loads")
    status, headers, spec = plain_get("/docs/assets/openapi/en/accounts.json")
    check(status == 200 and json.loads(spec).get("openapi"), "the merged OpenAPI document for the reference loads")
    asset = re.search(r'/docs/assets/diagrams/[A-Za-z0-9_.-]+\.svg', text) or re.search(r'/docs/assets/[A-Za-z0-9_./-]+\.svg', text)
    if asset:
        status, headers, body = plain_get(asset.group(0))
        check(status == 200 and "svg" in headers.get("content-type", ""), "a diagram image loads")
    status, _, _ = plain_get("/docs/does-not-exist")
    check(status == 404, "an unknown docs path is a 404, not the console")
    status, headers, _ = plain_get("/estudo/")
    check(status == 401 and "basic" in headers.get("www-authenticate", "").lower(), "the study edition asks for a login (401 without credentials)")
    status, _, _ = plain_get("/estudo/en/")
    check(status == 401, "a study edition page is not reachable without credentials")
    status, _, body = plain_get("/docs/en/")
    check(b"/estudo" not in body, "the public docs never link to the study edition")


def main():
    if not PASSWORD:
        sys.exit("set DEMO_PASSWORD")

    if parsed.scheme == "https":
        for attempt in range(12):
            try:
                conn = connect()
                conn.request("GET", "/")
                r = conn.getresponse()
                r.read()
                break
            except ssl.SSLError:
                time.sleep(5)
        else:
            sys.exit("TLS handshake kept failing (certificate not issued yet?)")
        check(r.status == 200, "the console loads over valid TLS (certificate verified)")
        headers = dict((k.lower(), v) for k, v in r.getheaders())
        check("max-age" in headers.get("strict-transport-security", ""), "HSTS is sent")
        check("default-src 'self'" in headers.get("content-security-policy", ""), "CSP is sent")
        check(headers.get("x-content-type-options") == "nosniff" and headers.get("x-frame-options") == "DENY", "nosniff and frame denial are sent")
        conn.close()
        plain = http.client.HTTPConnection(parsed.hostname, 80, timeout=10)
        plain.request("GET", "/")
        pr = plain.getresponse()
        pr.read()
        check(pr.status in (301, 302, 307, 308) and pr.getheader("Location", "").startswith("https://"), "plain HTTP redirects to HTTPS")

    docs_checks()

    s = Session()
    status, data, _ = s.request("GET", "/api/identity/dev/outbox?to=a@b.c")
    check(status in (401, 404), f"/dev/outbox is not reachable publicly ({status})")
    status, data, _ = s.request("POST", "/api/identity/customers", {"email": "x@example.com", "password": "a-long-enough-password"})
    check(status == 403 and "demo.registration_closed" in json.dumps(data), "open registration is closed in the demo")
    status, _, headers = s.request("GET", "/bff/session")
    check(status == 401, "no session means 401")
    policy, state = headers.get("ratelimit-policy", ""), headers.get("ratelimit", "")
    check(policy.startswith('"all";q=') and state.startswith('"all";r='), f"the BFF reports the shared limit in RateLimit-Policy and RateLimit ({policy}; {state})")

    status, data, _ = s.request("POST", "/bff/session", {"email": EMAIL, "password": PASSWORD}, csrf=False)
    check(status == 403 and "csrf.rejected" in json.dumps(data), "login without the CSRF header is refused")
    status, data, _ = s.request("POST", "/bff/session", {"email": EMAIL, "password": PASSWORD})
    check(status == 200 and data.get("customerId"), "demo user signs in through the BFF")
    check(not any(k in json.dumps(data).lower() for k in ("token", "eyj")), "the login body carries no token")
    line = next((l for l in s.set_cookie_lines if l.startswith(COOKIE + "=")), "")
    low = line.lower()
    check("httponly" in low and "secure" in low and "samesite=strict" in low and "path=/" in low and "domain" not in low, f"cookie {COOKIE} is HttpOnly, Secure, SameSite=Strict, Path=/, no Domain")
    holder = data["customerId"]

    status, data, _ = s.request("GET", "/api/accounts/accounts")
    check(status == 200, "accounts list through the proxy")
    accounts = data.get("accounts") if isinstance(data, dict) else data
    ids = [a.get("accountId") or a.get("id") for a in (accounts or [])]
    if not ids:
        status, data, _ = s.request("POST", "/api/accounts/accounts", {"holderId": holder, "currency": "GBP"}, key=True)
        check(status in (200, 201), "an account is opened")
        ids = [data["accountId"]]
    if len(ids) < 2:
        status, data, _ = s.request("POST", "/api/accounts/accounts", {"holderId": holder, "currency": "GBP"}, key=True)
        check(status in (200, 201), "a second account is opened for the transfer")
        ids.append(data["accountId"])
    src, dst = ids[0], ids[1]

    status, before, _ = s.request("GET", f"/api/accounts/accounts/{src}/ledger")
    check(status == 200, "ledger read")
    base = before.get("balance")

    events = []
    first_event_at = []

    def listen():
        conn = connect(timeout=30)
        conn.request("GET", f"/api/accounts/accounts/{src}/stream", headers={"Accept": "text/event-stream", "Cookie": f"{COOKIE}={s.cookie}", "Origin": ORIGIN})
        resp = conn.getresponse()
        events.append(("status", resp.status, resp.getheader("Content-Type", "")))
        buf = b""
        end = time.time() + 25
        while time.time() < end:
            try:
                chunk = resp.fp.readline()
            except Exception:
                break
            if not chunk:
                break
            line = chunk.decode("utf-8", "replace").strip()
            if line.startswith("data:") and len(events) < 50:
                events.append(("data", time.time(), line))
        conn.close()

    t = threading.Thread(target=listen, daemon=True)
    t.start()
    for _ in range(50):
        if events:
            break
        time.sleep(0.1)
    check(events and events[0][1] == 200 and "text/event-stream" in events[0][2], "SSE stream opens through both proxies")
    time.sleep(1.0)
    sent_at = time.time()
    status, dep, _ = s.request("POST", f"/api/accounts/accounts/{src}/deposits", {"amount": 5}, key=True, headers={"X-Seed-Clock": "2020-01-01T00:00:00Z"})
    check(status in (200, 201), "deposit completes")
    seen = None
    for _ in range(60):
        seen = next((e for e in events if e[0] == "data" and e[1] >= sent_at and "balance" in e[2]), None)
        if seen:
            break
        time.sleep(0.1)
    check(seen is not None, "the balance event arrives on the stream")
    delay = seen[1] - sent_at
    check(delay < 3.0, f"the event arrived unbuffered ({delay:.2f}s after the deposit)")
    for _ in range(40):
        status, statement, _ = s.request("GET", f"/api/accounts/accounts/{src}/statement")
        if any(line["kind"] == "deposit" and line["amount"] == 5 for line in statement["lines"]):
            break
        time.sleep(0.5)
    latest = max(line["at"] for line in statement["lines"] if line["kind"] == "deposit" and line["amount"] == 5)
    age = time.time() - __import__("datetime").datetime.fromisoformat(__import__("re").sub(r"(\.\d{6})\d+", r"\1", latest).replace("Z", "+00:00")).timestamp()
    check(abs(age) < 120, f"the seed clock header sent from outside is ignored (latest event is {age:.0f}s old)")
    status, after, _ = s.request("GET", f"/api/accounts/accounts/{src}/ledger")
    check(after.get("balance") == (base or 0) + 5, "the balance moved by exactly the deposit")

    status, started, _ = s.request("POST", "/api/transfers/transfers", {"fromAccountId": src, "toAccountId": dst, "amount": 1}, key=True)
    check(status == 202 and started.get("transferId"), "transfer is accepted")
    state = None
    for _ in range(60):
        status, state, _ = s.request("GET", f"/api/transfers/transfers/{started['transferId']}")
        if state and state.get("status") == "Completed":
            break
        time.sleep(0.5)
    check(state and state.get("status") == "Completed", "the transfer saga completes")

    code = state.get("receiptCode")
    check(bool(code), f"the completed transfer carries a receipt code ({code})")
    status, receipt, _ = s.request("GET", f"/api/transfers/receipts/{code}")
    check(status == 200 and receipt.get("transferId") == started["transferId"], "the receipt code resolves to the same transfer for its owner")
    status, _, _ = s.request("GET", "/api/transfers/receipts/TRF-not-a-code")
    check(status == 404, "a malformed receipt code is a 404")

    target = word = None
    for account in ids:
        _, lines, _ = s.request("GET", f"/api/accounts/accounts/{account}/statement")
        text = next((l.get("merchant") or l.get("reference") for l in (lines or {}).get("lines", []) if (l.get("merchant") or l.get("reference") or "").strip()[:1].isalpha()), None)
        if text:
            target, word = account, text.split()[0]
            break
    check(word is not None, "a demo statement has a merchant or reference to search for")
    hits = None
    for _ in range(60):
        status, found, _ = s.request("GET", f"/api/accounts/accounts/{target}/statement/search?q={urllib.parse.quote(word)}&limit=5")
        hits = found.get("items") if status == 200 and isinstance(found, dict) else None
        if hits:
            break
        time.sleep(0.5)
    check(status == 200 and bool(hits), f"statement search finds '{word}' ({status}, match {found.get('match') if isinstance(found, dict) else None})")
    status, _, _ = s.request("GET", f"/api/accounts/accounts/{dst}/statement/search?q=")
    check(status == 400, "an empty statement search is refused with 400")

    status, _, _ = s.request("GET", "/api/accounts/tenant-admin/analytics")
    check(status == 403, f"tenant analytics is closed to a plain customer ({status})")
    status, _, _ = s.request("GET", "/api/transfers/transfers/waiting-room", headers={"Queue-Token": "forged.token"})
    check(status in (400, 410), f"a forged waiting room token is refused ({status})")

    status, _, _ = s.request("POST", f"/api/accounts/accounts/{src}/deposits", {"amount": 1}, csrf=False, key=True)
    check(status == 403, "a write without the CSRF header is refused")
    status, _, _ = s.request("DELETE", "/bff/session")
    check(status == 204, "logout answers 204")
    stolen = s.cookie
    s.cookie = None
    ghost = Session()
    ghost.cookie = stolen
    status, _, _ = ghost.request("GET", "/api/accounts/accounts")
    check(status == 401, "replaying the cookie after logout is a 401")
    print(f"\n{len(checks)} checks passed against {URL}")


main()
