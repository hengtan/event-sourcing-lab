#!/usr/bin/env python3
import argparse
import datetime
import importlib.util
import json
import os
import random
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
UTC = datetime.timezone.utc


def load_seed():
    spec = importlib.util.spec_from_file_location("seed_demo", os.path.join(HERE, "seed-demo.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


SEED = load_seed()
NAMES = ["ana", "diego", "bruno", "carla"]
PAYROLL = ("salary", "advance")
REQUIRED = {"groceries", "eating_out", "transport", "bills", "subscriptions", "rent"}
REQUIRED_LONG = REQUIRED | {"shopping", "health", "cash"}


def iso(moment):
    return moment.astimezone(UTC).strftime("%Y-%m-%dT%H:%M:%SZ")


def ledger(end, days):
    users = {name: dict(next(u for u in SEED.USERS if u["profile"] == name)) for name in NAMES}
    start = end - datetime.timedelta(days=days)
    events = []
    for user in users.values():
        events += SEED.build_timeline(user, start, end, random.Random(user["email"]), users)
    events.sort(key=lambda e: e["t"])
    lines = {name: [] for name in NAMES}
    for event in events:
        owner = event["user"]["profile"]
        if event["type"] == "move":
            sign = 1 if event["kind"] == SEED.D else -1
            lines[owner].append({"t": event["t"], "kind": event["kind"], "cat": event["cat"], "label": event["label"], "amount": sign * event["amount"], "conta": event["account"], "internal": False})
        else:
            peer = event["to"]["profile"]
            internal_cat = event["cat"]
            lines[owner].append({"t": event["t"], "kind": "transfers", "cat": internal_cat, "label": event["label"], "amount": -event["amount"], "conta": event["src"], "internal": True})
            lines[peer].append({"t": event["t"], "kind": "transfers", "cat": internal_cat, "label": event["label"], "amount": event["amount"], "conta": event["dst"], "internal": True})
    for name in NAMES:
        running = {0: 0.0, 1: 0.0}
        lines[name].sort(key=lambda l: l["t"])
        for line in lines[name]:
            running[line["conta"]] = round(running[line["conta"]] + line["amount"], 2)
            line["saldo_apos"] = running[line["conta"]]
    return start, lines


def window_rows(main, edges):
    rows = []
    for low, high in edges:
        inside = [l for l in main if low < l["t"] <= high]
        before = [l for l in main if l["t"] <= low]
        opening = before[-1]["saldo_apos"] if before else 0.0
        balances = [opening] + [l["saldo_apos"] for l in inside]
        credits = [l["amount"] for l in inside if l["amount"] > 0]
        debits = [-l["amount"] for l in inside if l["amount"] < 0]
        rows.append({
            "inicio": iso(low), "fim": iso(high),
            "entradas": round(sum(credits), 2), "saidas": round(sum(debits), 2), "liquido": round(sum(credits) - sum(debits), 2),
            "entradas_externas": round(sum(l["amount"] for l in inside if l["amount"] > 0 and not l["internal"]), 2),
            "saidas_externas": round(-sum(l["amount"] for l in inside if l["amount"] < 0 and not l["internal"]), 2),
            "saldo_minimo": round(min(balances), 2), "saldo_final": round(balances[-1], 2),
        })
    return rows


def trailing_edges(end, floor):
    edges = []
    for index in range(8):
        high = end - datetime.timedelta(days=7 * index)
        low = high - datetime.timedelta(days=7)
        if low <= floor:
            break
        edges.append((low, high))
    return list(reversed(edges))


def calendar_edges(end, floor):
    monday = end.replace(hour=0, minute=0, second=0, microsecond=0) - datetime.timedelta(days=end.weekday())
    edges = []
    for index in range(8):
        high = monday - datetime.timedelta(days=7 * index)
        low = high - datetime.timedelta(days=7)
        if low <= floor:
            break
        edges.append((low, high))
    return list(reversed(edges))


def weekly_checks(rows, label):
    problems = []
    count = len(rows)
    if count < 3:
        return [f"{label}: only {count} whole weeks to check"]
    need = 2 if count >= 6 else (1 if count >= 4 else 0)
    out_weeks = sum(1 for r in rows if r["saidas_externas"] > 0)
    in_weeks = sum(1 for r in rows if r["entradas_externas"] > 0)
    surplus = sum(1 for r in rows if r["liquido"] > 0)
    deficit = sum(1 for r in rows if r["liquido"] < 0)
    if out_weeks < count:
        problems.append(f"{label}: outflow in {out_weeks} of {count} weeks")
    if in_weeks < count - 1:
        problems.append(f"{label}: inflow in {in_weeks} of {count} weeks")
    if surplus < need or deficit < need:
        problems.append(f"{label}: {surplus} surplus and {deficit} deficit weeks, {need} of each needed")
    return problems


def checks(name, days, end, start, mine):
    profile = SEED.PROFILES[name]
    income = SEED.monthly_income(profile)
    problems = []
    main = [l for l in mine if l["conta"] == 0]
    savings = [l for l in mine if l["conta"] == 1]
    opening = next((l for l in main if l["cat"] == "opening"), None)
    if not opening:
        return [f"{name} {days}d: no opening deposit"]
    floor = opening["t"]
    problems += [f"{name} {days}d {p}" for p in weekly_checks(window_rows(main, trailing_edges(end, floor)), "trailing weeks")]
    problems += [f"{name} {days}d {p}" for p in weekly_checks(window_rows(main, calendar_edges(end, floor)), "calendar weeks")]

    credits = [l for l in main if l["amount"] > 0]
    total_in = sum(l["amount"] for l in credits)
    biggest = max(credits, key=lambda l: l["amount"])
    payroll = [l for l in credits if l["cat"] in PAYROLL]
    if biggest["amount"] > 0.55 * total_in and len(payroll) >= 2:
        problems.append(f"{name} {days}d: {biggest['label']} is {biggest['amount'] / total_in:.0%} of all credits")

    late = [l for l in main if l["t"] >= start + datetime.timedelta(days=10)]
    low, high = min(l["saldo_apos"] for l in late), max(l["saldo_apos"] for l in late)
    final = main[-1]["saldo_apos"]
    if min(l["saldo_apos"] for l in main) < 0:
        problems.append(f"{name} {days}d: negative balance")
    if low < 0.20 * income or high > 1.30 * income:
        problems.append(f"{name} {days}d: balance after day 10 ranges {low / income:.0%} to {high / income:.0%} of income")
    if not 0.25 * income <= final <= 1.10 * income:
        problems.append(f"{name} {days}d: final balance {final / income:.0%} of income")
    if not savings or savings[-1]["saldo_apos"] <= 0 or any(b["saldo_apos"] < a["saldo_apos"] for a, b in zip(savings, savings[1:])):
        problems.append(f"{name} {days}d: savings do not grow")

    external_in = sum(l["amount"] for l in mine if l["amount"] > 0 and not l["internal"] and l["cat"] != "opening")
    external_out = -sum(l["amount"] for l in mine if l["amount"] < 0 and not l["internal"])
    net = (external_in - external_out) / external_in
    if not 0.08 <= net <= 0.20:
        problems.append(f"{name} {days}d: net {net:.1%} of inflows")

    last_pay = [l for l in main if l["cat"] in PAYROLL][-1]
    age = (end - last_pay["t"]).total_seconds() / 86400
    if not 8 <= age <= 12:
        problems.append(f"{name} {days}d: last pay is {age:.1f} days old")
    recent = [l for l in credits if (end - l["t"]).total_seconds() < 72 * 3600 and l["amount"] >= 0.2 * income]
    if recent:
        problems.append(f"{name} {days}d: a credit of {recent[0]['amount']} inside the last 72 hours")

    scale = days / 60
    low_count, high_count = (70, 110) if days == 60 else (round(70 * scale * 0.9), round(110 * scale * 1.1))
    if not low_count <= len(mine) <= high_count:
        problems.append(f"{name} {days}d: {len(mine)} movements, expected {low_count} to {high_count}")
    categories = {l["cat"] for l in mine if l["amount"] < 0}
    missing = (REQUIRED_LONG if days >= 60 else REQUIRED) - categories
    if missing:
        problems.append(f"{name} {days}d: missing expense categories {sorted(missing)}")
    merchants = {l["label"] for l in mine if not l["internal"]}
    if len(merchants) < 18:
        problems.append(f"{name} {days}d: only {len(merchants)} distinct names")
    if any(l["t"] > end or l["t"] <= start for l in mine):
        problems.append(f"{name} {days}d: a movement falls outside the window")
    return problems


def print_table(name, days, end, lines):
    main = [l for l in lines if l["conta"] == 0]
    floor = next(l for l in main if l["cat"] == "opening")["t"]
    rows = window_rows(main, trailing_edges(end, floor))
    currency = SEED.PROFILES[name]["currency"]
    print(f"\n{name} {currency}  {days} days  ending {iso(end)}  (last 8 whole weeks, 7 day buckets back from the end)")
    print(f"  {'week':<11}{'entradas':>11}{'saidas':>11}{'liquido':>11}{'saldo min':>11}{'saldo fim':>11}")
    for row in rows:
        print(f"  {row['inicio'][:10]:<11}{row['entradas']:>11.2f}{row['saidas']:>11.2f}{row['liquido']:>+11.2f}{row['saldo_minimo']:>11.2f}{row['saldo_final']:>11.2f}")
    return rows


def export(directory, end, days):
    os.makedirs(directory, exist_ok=True)
    start, lines = ledger(end, days)
    for name in NAMES:
        mine = lines[name]
        floor = next(l for l in mine if l["conta"] == 0 and l["cat"] == "opening")["t"]
        payload = {
            "moeda": SEED.PROFILES[name]["currency"], "dias": days, "inicio": iso(start), "fim": iso(end),
            "lancamentos": [{"t": iso(l["t"]), "kind": l["kind"], "categoria": l["cat"], "label": l["label"], "amount": l["amount"], "conta": l["conta"], "saldo_apos": l["saldo_apos"]} for l in mine],
            "semanal": window_rows([l for l in mine if l["conta"] == 0], trailing_edges(end, floor)),
        }
        path = os.path.join(directory, f"novo-seed-{name}.json")
        with open(path, "w") as handle:
            json.dump(payload, handle, indent=2)
        print(f"wrote {path} ({len(mine)} movements)")


def sweep_ends(count):
    base = datetime.datetime(2026, 12, 12, 9, 0, tzinfo=UTC)
    step = datetime.timedelta(days=1, hours=7, minutes=13)
    return [base + step * index for index in range(count)]


def main():
    parser = argparse.ArgumentParser(description="Offline proof of the demo seed timeline. No network, no services.")
    parser.add_argument("--end", help="window end as ISO UTC, default one hour ago")
    parser.add_argument("--days", default="30,60,90", help="comma separated window lengths")
    parser.add_argument("--sweep", type=int, default=400, help="how many different window ends to prove (weekday, hour and month length all move)")
    parser.add_argument("--export", metavar="DIR", help="write novo-seed-<user>.json for --end and the first value of --days, then stop")
    parser.add_argument("--quiet", action="store_true", help="skip the weekly tables")
    args = parser.parse_args()
    end = datetime.datetime.fromisoformat(args.end.replace("Z", "+00:00")) if args.end else datetime.datetime.now(UTC) - datetime.timedelta(hours=1)
    days_list = [int(d) for d in args.days.split(",")]

    if args.export:
        export(args.export, end, days_list[0])
        return

    problems, summary, finals = [], [], {}
    for days in days_list:
        start, lines = ledger(end, days)
        for name in NAMES:
            main_lines = [l for l in lines[name] if l["conta"] == 0]
            floor = next(l for l in main_lines if l["cat"] == "opening")["t"]
            rows = window_rows(main_lines, trailing_edges(end, floor))
            if not args.quiet:
                print_table(name, days, end, lines[name])
            summary.append((name, days, rows))
            problems += checks(name, days, end, start, lines[name])
    for sweep_end in sweep_ends(args.sweep):
        for days in days_list:
            start, lines = ledger(sweep_end, days)
            for name in NAMES:
                problems += [f"{p} (end {iso(sweep_end)})" for p in checks(name, days, sweep_end, start, lines[name])]
                if days == 60:
                    mine = lines[name]
                    finals.setdefault(name, []).append((next(l for l in reversed(mine) if l["conta"] == 0)["saldo_apos"], next(l for l in reversed(mine) if l["conta"] == 1)["saldo_apos"]))

    print("\nsummary at this end, 60 days: user, lowest weekly balance, final balance, surplus weeks, deficit weeks")
    for name, days, rows in summary:
        if days == 60:
            print(f"  {name:<6} min {min(r['saldo_minimo'] for r in rows):>9.2f}  final {rows[-1]['saldo_final']:>9.2f}  surplus {sum(1 for r in rows if r['liquido'] > 0)}  deficit {sum(1 for r in rows if r['liquido'] < 0)}")
    if finals:
        print(f"\nfinal balances over {args.sweep} window ends, 60 days: checking min to max, savings min to max")
        for name, pairs in finals.items():
            print(f"  {name:<6} checking {min(p[0] for p in pairs):>9.2f} to {max(p[0] for p in pairs):>9.2f}  savings {min(p[1] for p in pairs):>9.2f} to {max(p[1] for p in pairs):>9.2f}")
    if problems:
        groups = {}
        for line in problems:
            groups.setdefault(re.sub(r"[0-9.]+%?", "N", line.split(" (end ")[0]), []).append(line)
        print(f"\nFAILED: {len(problems)} violations over {args.sweep + 1} window ends, {len(groups)} kinds", file=sys.stderr)
        for kind, found in sorted(groups.items()):
            print(f"  {len(found):>4}x  {found[0]}", file=sys.stderr)
        sys.exit(1)
    print(f"\nOK: every target held for {', '.join(NAMES)} at {args.days} days over {args.sweep + 1} different window ends")
    print("Not applicable by construction: the 55% cap on one credit when the window holds a single payroll credit (monthly salary at 30 days), and weekly alternation when fewer than 4 whole weeks exist.")


if __name__ == "__main__":
    main()
