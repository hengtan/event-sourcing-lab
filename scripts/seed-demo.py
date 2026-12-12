#!/usr/bin/env python3
import base64
import bisect
import calendar
import datetime
import hashlib
import hmac
import json
import math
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

D, C, W = "deposits", "card-purchases", "withdrawals"
HISTORY_DAYS = int(os.environ.get("SEED_DAYS", "60"))
CLOCK_HEADER = "X-Seed-Clock"
UTC = datetime.timezone.utc

LIVE = {
    "GBP": {"save": 50.00, "between": 20.00, "insufficient": 25000.00, "cross": 15.00},
    "USD": {"save": 75.00, "between": 0.0, "insufficient": 40000.00, "cross": 20.00},
    "BRL": {"save": 150.00, "between": 0.0, "insufficient": 90000.00, "cross": 30.00},
}

PEERS = [(47.3, "ana", "diego", 45.00, "Rent share"), (33.1, "diego", "ana", 30.00, "Dinner split"), (15.6, "ana", "diego", 65.00, "Concert tickets")]

PROFILES = {
    "ana": {
        "currency": "GBP",
        "pay": {"mode": "monthly", "amount": 2980.00, "label": "Salary Brightwell Consulting"},
        "opening": ["Transfer from Barclays", "Transfer from Monzo", "Transfer from Nationwide"],
        "rent": ("Rent", 1050.00, 0),
        "bills": [("Thames Water", 38.00, 4), ("Octopus Energy", 96.40, 6), ("Council Tax", 142.00, 8), ("Vodafone", 28.00, 10), ("BT Broadband", 34.99, 12)],
        "subs": [("Spotify", 10.99, 13), ("Netflix", 12.99, 15), ("Gym Pure", 29.00, 17), ("Apple iCloud", 2.49, 19)],
        "save": (300.00, 2),
        "interest": ("Interest", 3.20, 26),
        "extra_gap": (1.6, 4.0),
        "extras": [
            ("Freelance Bluebird Studio", 140.00, 340.00, 3, "freelance"), ("Payment Harlow Design", 90.00, 240.00, 3, "freelance"),
            ("Faster Payment S Patel", 8.00, 40.00, 4, "peer"), ("Faster Payment L Okafor", 6.00, 30.00, 3, "peer"),
            ("Vinted sale", 8.00, 36.00, 2, "resale"), ("Refund Amazon UK", 10.00, 44.00, 2, "refund"),
            ("Refund John Lewis", 18.00, 60.00, 1, "refund"), ("Cashback Octopus Rewards", 3.00, 9.00, 1, "refund"),
        ],
        "spend": [
            {"cat": "groceries", "kind": C, "rate": 1.9, "min": 0,
             "merchants": [("Tesco", 58.0), ("Sainsbury's", 69.5), ("Waitrose", 88.5), ("Lidl", 46.0), ("M&S Food", 41.0), ("Co-op", 20.5)]},
            {"cat": "eating_out", "kind": C, "rate": 1.6, "min": 0,
             "merchants": [("Pret A Manger", 10.5), ("Costa Coffee", 7.0), ("Deliveroo", 37.5), ("Nando's", 52.5), ("Wagamama", 47.5), ("Dishoom", 78.0), ("Gail's Bakery", 16.0), ("The Crown Pub", 61.0)]},
            {"cat": "transport", "kind": C, "rate": 1.3, "min": 0,
             "merchants": [("TfL Travel", 14.5), ("TfL Travel", 26.0), ("Uber", 27.0), ("Trainline", 58.0)]},
            {"cat": "health", "kind": C, "rate": 0.3, "min": 1,
             "merchants": [("Boots", 24.0), ("Superdrug", 18.5), ("Smile Dental", 110.5), ("Pharmacy2U", 16.0)]},
            {"cat": "shopping", "kind": C, "rate": 0.25, "min": 1,
             "merchants": [("Currys", 491.5), ("John Lewis", 299.0), ("IKEA", 241.5), ("Zara", 151.5), ("Apple Store", 219.5)]},
            {"cat": "cash", "kind": W, "rate": 0.28, "min": 1, "merchants": [("ATM", 68.0), ("ATM", 102.0)]},
        ],
    },
    "diego": {
        "currency": "GBP",
        "pay": {"mode": "biweekly", "amount": 1180.00, "label": "Payroll Arcadia Logistics"},
        "opening": ["Transfer from Lloyds", "Transfer from Starling", "Transfer from HSBC"],
        "rent": ("Rent", 880.00, 2),
        "bills": [("British Gas", 71.20, 5), ("EE Mobile", 22.00, 7), ("Council Tax", 118.00, 9), ("Virgin Media", 36.00, 11)],
        "subs": [("Disney Plus", 7.99, 12), ("Spotify", 10.99, 14), ("PureGym", 24.99, 16)],
        "save": (200.00, 3),
        "interest": ("Interest", 2.70, 25),
        "extra_gap": (2.0, 4.2),
        "extras": [
            ("Transfer G Moreira", 10.00, 48.00, 4, "peer"), ("Transfer R Finch", 8.00, 36.00, 3, "peer"),
            ("eBay sale", 10.00, 44.00, 2, "resale"), ("Expenses Arcadia Logistics", 50.00, 130.00, 2, "reimbursement"),
            ("Refund Zalando", 12.00, 48.00, 1, "refund"), ("Cash deposit", 20.00, 80.00, 2, "deposit"),
        ],
        "spend": [
            {"cat": "groceries", "kind": C, "rate": 1.7, "min": 0,
             "merchants": [("Aldi", 45.0), ("Tesco", 52.0), ("Sainsbury's", 58.0), ("Co-op", 20.5), ("Morrisons", 64.0)]},
            {"cat": "eating_out", "kind": C, "rate": 1.5, "min": 0,
             "merchants": [("Greggs", 7.5), ("Pret A Manger", 10.0), ("Wetherspoons", 30.5), ("Nando's", 40.5), ("Just Eat", 35.0), ("Five Guys", 27.5)]},
            {"cat": "transport", "kind": C, "rate": 1.2, "min": 0,
             "merchants": [("TfL Travel", 13.5), ("Uber", 22.0), ("National Rail", 40.5), ("Shell", 64.0)]},
            {"cat": "health", "kind": C, "rate": 0.3, "min": 1,
             "merchants": [("Boots", 13.0), ("Lloyds Pharmacy", 17.5), ("Specsavers", 123.0)]},
            {"cat": "shopping", "kind": C, "rate": 0.25, "min": 1,
             "merchants": [("Argos", 187.0), ("Decathlon", 136.5), ("Halfords", 304.5), ("Amazon UK", 114.5), ("Screwfix", 81.0)]},
            {"cat": "cash", "kind": W, "rate": 0.28, "min": 1, "merchants": [("ATM", 58.0), ("ATM", 72.5)]},
        ],
    },
    "bruno": {
        "currency": "USD",
        "pay": {"mode": "biweekly", "amount": 2215.00, "label": "Payroll Northwind Inc"},
        "opening": ["Transfer from Chase", "Transfer from Bank of America", "Transfer from Ally"],
        "rent": ("Rent", 1650.00, 1),
        "bills": [("Con Edison", 96.40, 4), ("Verizon", 78.00, 6), ("Comcast Xfinity", 64.99, 8), ("Water Board", 41.00, 10)],
        "subs": [("Netflix", 15.49, 12), ("Apple iCloud", 2.99, 13), ("Planet Fitness", 24.99, 15), ("Spotify", 11.99, 17)],
        "save": (400.00, 3),
        "interest": ("Interest", 4.10, 26),
        "extra_gap": (1.8, 4.2),
        "extras": [
            ("Zelle from D Carter", 14.00, 60.00, 4, "peer"), ("Venmo cashout", 15.00, 76.00, 4, "peer"),
            ("Mobile check deposit", 70.00, 190.00, 2, "check"), ("Refund Best Buy", 12.00, 56.00, 1, "refund"),
            ("Refund Amazon", 8.00, 40.00, 2, "refund"), ("Cash deposit", 20.00, 100.00, 2, "deposit"),
        ],
        "spend": [
            {"cat": "groceries", "kind": C, "rate": 1.9, "min": 0,
             "merchants": [("Whole Foods", 118.5), ("Trader Joe's", 83.0), ("Kroger", 97.5), ("Safeway", 105.5), ("Costco", 227.0)]},
            {"cat": "eating_out", "kind": C, "rate": 1.7, "min": 0,
             "merchants": [("Starbucks", 12.0), ("Chipotle", 21.0), ("Shake Shack", 27.0), ("Dominos", 38.5), ("Sweetgreen", 24.0), ("DoorDash", 49.5)]},
            {"cat": "transport", "kind": C, "rate": 1.3, "min": 0,
             "merchants": [("Uber", 29.5), ("Shell", 61.0), ("MTA MetroCard", 53.0), ("Lyft", 25.5)]},
            {"cat": "health", "kind": C, "rate": 0.3, "min": 1,
             "merchants": [("Walgreens", 25.5), ("CVS Pharmacy", 22.5), ("Dental Care NYC", 144.0), ("Urgent Care Copay", 64.0)]},
            {"cat": "shopping", "kind": C, "rate": 0.25, "min": 1,
             "merchants": [("Best Buy", 734.5), ("Home Depot", 510.0), ("Target", 205.0), ("Nike", 179.0)]},
            {"cat": "cash", "kind": W, "rate": 0.28, "min": 1, "merchants": [("ATM", 96.0), ("ATM", 128.0)]},
        ],
    },
    "carla": {
        "currency": "BRL",
        "pay": {"mode": "advance", "amount": 4300.00, "label": "Salario Empresa Alfa", "advance": 2900.00, "advance_label": "Adiantamento Empresa Alfa"},
        "opening": ["Transferencia do Itau", "Transferencia do Nubank", "Transferencia do Bradesco"],
        "rent": ("Aluguel", 1800.00, 0),
        "bills": [("Enel Energia", 187.45, 4), ("Sabesp", 74.20, 6), ("Vivo Fibra", 119.90, 8), ("Condominio", 420.00, 10), ("Claro Celular", 69.90, 12)],
        "subs": [("Netflix", 39.90, 13), ("Spotify", 21.90, 15), ("Smart Fit", 109.90, 17), ("Globoplay", 24.90, 19)],
        "save": (700.00, 2),
        "interest": ("Rendimento", 12.40, 26),
        "extra_gap": (1.8, 4.2),
        "extras": [
            ("Pix recebido Joao Mendes", 25.00, 150.00, 4, "peer"), ("Pix recebido Marina Costa", 20.00, 120.00, 4, "peer"),
            ("Pix Freelance Design", 180.00, 520.00, 2, "freelance"), ("Estorno Mercado Livre", 18.00, 110.00, 2, "refund"),
            ("Cashback Nubank", 3.00, 24.00, 2, "refund"), ("Estorno Magazine Luiza", 25.00, 100.00, 1, "refund"),
        ],
        "spend": [
            {"cat": "groceries", "kind": C, "rate": 1.9, "min": 0,
             "merchants": [("Pao de Acucar", 185.0), ("Zaffari", 169.0), ("Carrefour", 145.0), ("Assai", 231.0), ("Dia Supermercado", 68.0)]},
            {"cat": "eating_out", "kind": C, "rate": 1.7, "min": 0,
             "merchants": [("iFood", 59.0), ("Outback", 141.0), ("Padaria Central", 20.0), ("McDonalds", 40.0), ("Starbucks", 26.0)]},
            {"cat": "transport", "kind": C, "rate": 1.3, "min": 0,
             "merchants": [("Uber", 31.0), ("99 Taxi", 24.0), ("Posto Ipiranga", 165.0), ("Sem Parar", 61.0)]},
            {"cat": "health", "kind": C, "rate": 0.3, "min": 1,
             "merchants": [("Drogasil", 46.0), ("Droga Raia", 42.0), ("Dentista Sorriso", 308.0), ("Clinica Dr Paulo", 275.0)]},
            {"cat": "shopping", "kind": C, "rate": 0.25, "min": 1,
             "merchants": [("Magazine Luiza", 979.0), ("Renner", 429.0), ("Americanas", 274.0), ("Kabum", 1309.0)]},
            {"cat": "cash", "kind": W, "rate": 0.28, "min": 1, "merchants": [("Saque", 110.0), ("Saque", 220.0)]},
        ],
    },
}

USERS = [
    {"email": "ana@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": "ana"},
    {"email": "diego@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": "diego"},
    {"email": "bruno@us.demo.test", "tenant": "us", "currency": "USD", "profile": "bruno"},
    {"email": "carla@br.demo.test", "tenant": "br", "currency": "BRL", "profile": "carla"},
    {"email": "smoke@uk.demo.test", "tenant": "uk", "currency": "GBP", "profile": None},
]

NET_SHARE = (0.11, 0.17)
FLOOR_SHARE = (0.205, 0.22)
END_SHARE = (0.28, 0.34)
DEBIT_GAP_DAYS = 3.0


def monthly_income(profile):
    pay = profile["pay"]
    if pay["mode"] == "biweekly":
        return pay["amount"] * 26 / 12
    if pay["mode"] == "advance":
        return pay["amount"] + pay["advance"]
    return pay["amount"]


def month_back(day, months):
    index = day.year * 12 + day.month - 1 - months
    year, month = divmod(index, 12)
    month += 1
    return datetime.date(year, month, min(day.day, calendar.monthrange(year, month)[1]))


def payday(day):
    return day - datetime.timedelta(days=max(0, day.weekday() - 4))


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


def peer_moment(end, age):
    day = (end - datetime.timedelta(days=age)).date()
    return datetime.datetime.combine(day, datetime.time(10 + int(age * 10) % 10, int(age * 100) % 60, 0), tzinfo=UTC)


class Timeline:
    def __init__(self, user, start, end, rng, partners):
        self.user, self.start, self.end, self.rng, self.partners = user, start, end, rng, partners
        self.profile = PROFILES[user["profile"]]
        self.income_month = monthly_income(self.profile)
        self.window = (end - start).total_seconds() / 86400
        self.first_day = start.replace(hour=0, minute=0, second=0, microsecond=0).date()
        self.earliest = start + datetime.timedelta(hours=2)
        self.anchor = (end - datetime.timedelta(days=rng.uniform(8.3, 9.2))).date()
        self.cycles = int(self.window // 28) + 3
        self.events, self.seen, self.incoming = [], set(), []
        self.rent_days, self.pay_days = [], []

    def moment(self, day, early=False):
        hour = self.rng.randint(5, 6) if early else self.rng.randint(8, 21)
        return datetime.datetime.combine(day, datetime.time(hour, self.rng.randint(0, 59), self.rng.randint(0, 59)), tzinfo=UTC)

    def add(self, when, kind, account, label, amount, cat, role, scale=False):
        if not self.earliest <= when <= self.end:
            return None
        key = (kind, account, label, when.date())
        if kind != C and key in self.seen:
            return None
        self.seen.add(key)
        event = {"t": when, "type": "move", "user": self.user, "kind": kind, "account": account, "label": label, "amount": round(amount, 2), "cat": cat, "role": role, "scale": scale}
        self.events.append(event)
        return event

    def move_out(self, when, target, src, dst, amount, label, cat):
        if self.earliest <= when <= self.end:
            self.events.append({"t": when, "type": "xfer", "user": self.user, "to": target, "src": src, "dst": dst, "amount": round(amount, 2), "label": label, "cat": cat, "role": "internal", "scale": False})

    def save(self, day, amount):
        self.move_out(self.moment(day), self.user, 0, 1, amount, "Savings", "savings")

    def fixed(self, base, offset, kind, label, amount, cat, jitter=True):
        noise = self.rng.uniform(0.94, 1.08) if jitter else 1.0
        self.add(self.moment(base + datetime.timedelta(days=offset)), kind, 0, label, amount * noise, cat, "out")

    def pay(self):
        pay = self.profile["pay"]
        if pay["mode"] == "biweekly":
            self.pay_days = [payday(self.anchor - datetime.timedelta(days=14 * index)) for index in range(-1, int(self.window // 14) + 5)]
            for day in self.pay_days:
                self.add(self.moment(day, True), D, 0, pay["label"], pay["amount"], "salary", "income")
            firsts = {}
            for day in sorted(self.pay_days):
                firsts.setdefault((day.year, day.month), day)
            self.rent_days = list(firsts.values())
            return
        for index in range(-1, self.cycles):
            base = month_back(self.anchor, index)
            self.add(self.moment(payday(base), True), D, 0, pay["label"], pay["amount"], "salary", "income")
            if pay["mode"] == "advance":
                self.add(self.moment(payday(base - datetime.timedelta(days=15)), True), D, 0, pay["advance_label"], pay["advance"], "advance", "income")

    def recurring(self):
        profile, rent_label, rent_amount = self.profile, self.profile["rent"][0], self.profile["rent"][1]
        for index in range(self.cycles):
            base = payday(month_back(self.anchor, index))
            if not self.rent_days:
                self.fixed(base, profile["rent"][2], W, rent_label, rent_amount, "rent", False)
            for label, amount, offset in profile["bills"]:
                self.fixed(base, offset, C, label, amount, "bills")
            for label, amount, offset in profile["subs"]:
                self.fixed(base, offset, C, label, amount, "subscriptions", False)
            if not self.rent_days:
                self.save(base + datetime.timedelta(days=profile["save"][1]), profile["save"][0])
            label, amount, offset = profile["interest"]
            self.add(self.moment(base + datetime.timedelta(days=offset), True), D, 1, label, amount * self.rng.uniform(0.9, 1.1), "interest", "income")
        for day in self.rent_days:
            self.add(self.moment(day), W, 0, rent_label, rent_amount, "rent", "out")
        if self.rent_days and not any(e["cat"] == "rent" for e in self.events):
            first = min(e["t"] for e in self.events if e["cat"] == "salary").date()
            self.rent_days = [first]
            self.add(self.moment(first), W, 0, rent_label, rent_amount, "rent", "out")
        for day in self.pay_days if self.rent_days else []:
            if day not in self.rent_days:
                self.save(day + datetime.timedelta(days=1), profile["save"][0])

    def peers(self):
        name = self.user["profile"]
        for age, source, target, amount, label in PEERS:
            when = peer_moment(self.end, age)
            if when <= self.earliest:
                continue
            if source == name:
                self.move_out(when, self.partners[target], 0, 0, amount, label, "peer")
            elif target == name:
                self.incoming.append((when, amount))

    def purchase(self, spec, day):
        label, mean = self.rng.choice(spec["merchants"])
        return self.add(self.moment(day), spec["kind"], 0, label, mean * self.rng.uniform(0.6, 1.5), spec["cat"], "out", True)

    def spending(self):
        for spec in self.profile["spend"]:
            spacing = 7 / spec["rate"]
            cursor = self.rng.uniform(0, spacing)
            while cursor < self.window + 1:
                self.purchase(spec, self.first_day + datetime.timedelta(days=int(cursor)))
                cursor += spacing * self.rng.uniform(0.55, 1.45)
            wanted = int(spec["min"] * self.window / 30 + 0.5)
            have = sum(1 for e in self.events if e["cat"] == spec["cat"])
            while have < wanted:
                if self.purchase(spec, self.first_day + datetime.timedelta(days=self.rng.randrange(1, max(2, int(self.window))))):
                    have += 1
        groceries = next(s for s in self.profile["spend"] if s["cat"] == "groceries")
        debits = [e["t"] for e in self.events if e["type"] == "xfer" or (e["account"] == 0 and e["kind"] != D)]
        times = sorted([self.start] + debits + [self.end])
        for before, after in zip(times, times[1:]):
            if (after - before).total_seconds() / 86400 > DEBIT_GAP_DAYS:
                self.purchase(groceries, (before + (after - before) / 2).date())

    def extras(self):
        credits = sorted([when for when, _ in self.incoming] + [e["t"] for e in self.events if e["type"] == "move" and e["account"] == 0 and e["role"] == "income"] + [self.earliest])
        low_gap, high_gap = self.profile["extra_gap"]
        pool = [item for item in self.profile["extras"] for _ in range(item[3])]
        pays = [e["t"] for e in self.events if e["role"] == "income" and e["cat"] in ("salary", "advance")]
        near_pay = lambda due: any(paid - datetime.timedelta(days=2.5) <= due <= paid + datetime.timedelta(days=1) for paid in pays)
        last = self.start
        while True:
            due = last + datetime.timedelta(days=self.rng.uniform(low_gap, high_gap))
            if credits and credits[0] <= due:
                last = credits.pop(0)
                continue
            if due > self.end:
                break
            label, low, high, _, cat = self.rng.choice(pool)
            if not near_pay(due):
                self.add(self.moment(due.date()), D, 0, label, self.rng.uniform(low, high), cat, "income")
            last = due

    def opening_needed(self, floor_share, end_share):
        flow = list(self.incoming)
        for event in self.events:
            if event["type"] == "move" and event["account"] == 0:
                flow.append((event["t"], event["amount"] if event["kind"] == D else -event["amount"]))
            elif event["type"] == "xfer" and event["src"] == 0:
                flow.append((event["t"], -event["amount"]))
        flow.sort()
        threshold = self.start + datetime.timedelta(days=10)
        running, lowest_all, lowest_late = 0.0, 0.0, None
        for when, delta in flow:
            if when >= threshold and lowest_late is None:
                lowest_late = running
            running += delta
            lowest_all = min(lowest_all, running)
            if when >= threshold:
                lowest_late = min(lowest_late, running)
        if lowest_late is None:
            lowest_late = running
        income = self.income_month
        return max(floor_share * income - lowest_late, 0.08 * income - lowest_all, end_share * income - running)

    def build(self):
        self.pay()
        self.recurring()
        self.peers()
        self.spending()
        self.extras()
        for event in self.events:
            event["base"] = event["amount"]
        net_share = self.rng.uniform(*NET_SHARE)
        floor_share = self.rng.uniform(*FLOOR_SHARE)
        end_share = self.rng.uniform(*END_SHARE)
        scale_events(self.events, self.incoming, self.profile, net_share)
        opening = math.ceil(self.opening_needed(floor_share, end_share) / 10) * 10.0
        when = self.start + datetime.timedelta(minutes=self.rng.randint(20, 90))
        self.events.append({"t": when, "type": "move", "user": self.user, "kind": D, "account": 0, "label": self.rng.choice(self.profile["opening"]), "amount": opening, "cat": "opening", "role": "opening", "scale": False})
        return sorted(self.events, key=lambda e: e["t"])


def build_timeline(user, start, end, rng, partners):
    return Timeline(user, start, end, rng, partners).build()


def scale_events(events, incoming, profile, net_share):
    income = sum(e["amount"] for e in events if e["role"] == "income")
    fixed_out = sum(e["amount"] for e in events if e["role"] == "out" and not e["scale"])
    flexible = [e for e in events if e["scale"]]
    wanted_net = net_share * income
    savings = [e for e in events if e["cat"] == "savings"]
    anchors = sorted(e["t"] for e in events if e["cat"] == "salary") if profile["pay"]["mode"] != "biweekly" else []
    if not anchors:
        for event in savings:
            event["amount"] = max(5.0, round(wanted_net / len(savings) / 5) * 5.0)
    segment = lambda when: bisect.bisect_right(anchors, when)
    parts = len(anchors) + 1
    nominal = [0.0] * parts
    net = [0.0] * parts
    for event in flexible:
        nominal[segment(event["t"])] += event["base"]
    for event in events:
        if event["scale"] or event["role"] == "opening":
            continue
        index = segment(event["t"])
        if event["type"] == "xfer":
            net[index] -= event["amount"] if event["src"] == 0 else 0.0
        elif event["account"] == 0:
            net[index] += event["amount"] if event["kind"] == D else -event["amount"]
    for when, amount in incoming:
        net[segment(when)] += amount
    factors = [1.0] * parts
    for index in range(1, parts - 1):
        factors[index] = min(2.5, max(0.35, net[index] / nominal[index])) if nominal[index] else 1.0
    inner = factors[1:-1]
    typical = sum(inner) / len(inner) if inner else 1.0
    if parts == 1:
        factors[0] = min(3.0, max(0.3, (income - fixed_out - wanted_net) / nominal[0])) if nominal[0] else 1.0
    else:
        interior = sum(factors[index] * nominal[index] for index in range(1, parts - 1))
        factors[0] = typical
        factors[-1] = min(1.8, max(0.5, (income - fixed_out - interior - factors[0] * nominal[0] - wanted_net) / nominal[-1])) if nominal[-1] else typical
        remaining = income - fixed_out - interior - factors[-1] * nominal[-1] - wanted_net
        factors[0] = min(2.5, max(0.4, remaining / nominal[0])) if nominal[0] else typical
    for event in flexible:
        event["amount"] = max(1.0, round(event["base"] * factors[segment(event["t"])], 2))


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


def main():
    if len(PASSWORD) < 12 or (not os.environ.get("SEED_VERIFY") and len(SIGNING_KEY) < 32):
        sys.exit("DEMO_PASSWORD (12+ characters) and AUTH_SIGNING_KEY (32+) are needed")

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
        steps.append((u, f"{u['email']} main to savings", u["accounts"][0], u["accounts"][1], LIVE[u["currency"]]["save"]))
    steps.append((ana, "ana to diego (same tenant)", ana["accounts"][0], diego["accounts"][0], LIVE["GBP"]["between"]))
    steps.append((diego, "diego to ana (same tenant)", diego["accounts"][0], ana["accounts"][0], LIVE["GBP"]["between"] / 2))
    steps.append((ana, "ana savings to main, more than the balance (insufficient funds)", ana["accounts"][1], ana["accounts"][0], LIVE["GBP"]["insufficient"]))
    steps.append((bruno, "bruno main to ana, a different tenant", bruno["accounts"][0], ana["accounts"][0], LIVE["USD"]["cross"]))
    steps.append((ana, "ana main to bruno, a different tenant", ana["accounts"][0], bruno["accounts"][0], LIVE["GBP"]["cross"]))
    for user, label, source, destination, amount in steps:
        print(f"  transfer {label}: {transfer(user, source, destination, amount)}")

    print("Balances")
    for u in USERS:
        print("  " + u["email"] + "  " + "  ".join(f"{a[:8]}={balance(u, a)}" for a in u["accounts"]))
    print("Done.")


if __name__ == "__main__":
    main()
