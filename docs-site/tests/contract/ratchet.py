import json
import re
import sys

service, report, baseline_file = sys.argv[1:4]
text = open(report, encoding="utf-8").read()
found = set()
section = re.search(r"^Failures:\n(.*?)\n\n", text, re.S | re.M)
if section:
    for line in section.group(1).splitlines():
        match = re.match(r"\s*\S+\s+(.*?): \d+$", line)
        if match:
            found.add(match.group(1))
if "Traceback (most recent call last)" in text:
    print("   the Schemathesis run crashed, the report cannot be trusted")
    sys.exit(1)
entry = json.load(open(baseline_file)).get(service, {"stable": [], "intermittent": []})
known = set(entry["stable"])
found -= set(entry["intermittent"])
new = sorted(found - known)
fixed = sorted(known - found)
if new:
    print(f"   NEW finding class, not in known-findings.json: {', '.join(new)}")
if fixed:
    print(f"   no longer reproduces, remove from known-findings.json: {', '.join(fixed)}")
print(f"   {len(found)} finding classes, {len(known)} known" + ("" if not (new or fixed) else ""))
sys.exit(1 if new or fixed else 0)
