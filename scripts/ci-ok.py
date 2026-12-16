#!/usr/bin/env python3
"""Decides the aggregate check of a workflow: green only when every job it waits for succeeded.

The job that runs this uses `if: always()` and passes `toJSON(needs)` in NEEDS, so it reports on every run, including one where an earlier
job failed, was cancelled or never started. Any result other than success fails it, skipped included: a job that did not run proved
nothing, and a required check that went green over a skipped job would let an untested change merge. NEEDS that is missing, unreadable or
empty fails as well, so the check cannot pass without having judged at least one job.
"""
import json
import os
import sys


def verdict(raw):
    """Each job with its result, and the jobs that keep the run from being green. No rows means there was nothing to judge."""
    try:
        needs = json.loads(raw)
    except (TypeError, ValueError):
        return [], []
    if not isinstance(needs, dict):
        return [], []
    rows = []
    for job in sorted(needs):
        data = needs[job]
        result = data.get("result") if isinstance(data, dict) else None
        rows.append((job, result if isinstance(result, str) and result else "no result"))
    return rows, [job for job, result in rows if result != "success"]


def main():
    name = os.environ.get("GITHUB_JOB") or "ci-ok"
    rows, bad = verdict(os.environ.get("NEEDS"))
    for job, result in rows:
        print(f"  {job:24} {result}")
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary and rows:
        with open(summary, "a", encoding="utf-8") as out:
            out.write("| Job | Result |\n|---|---|\n" + "".join(f"| `{job}` | {result} |\n" for job, result in rows))
    if not rows:
        print(f"{name}: NEEDS holds no job results, so nothing was judged. Pass toJSON(needs) from a job that needs every other job.", file=sys.stderr)
        return 1
    if bad:
        print(f"{name}: not green: {', '.join(bad)}", file=sys.stderr)
        return 1
    print(f"{name}: all {len(rows)} jobs succeeded")
    return 0


if __name__ == "__main__":
    sys.exit(main())
