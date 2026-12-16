import { test } from "node:test";
import assert from "node:assert/strict";
import { calques, factChanges } from "../build/lib/english.mjs";
import { ENGLISH_SCOPE, checkFacts, lint } from "../build/english.mjs";
import { execFileSync } from "node:child_process";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const page = (body, front = "title: A page\nlead: What you get\nsources:\n  - docs/LEDGER.md\nlinks:\n  - Decision: SLO | decision:slo") => `---\n${front}\n---\n${body}`;

test("each calque is caught in prose, with the line it sits on", () => {
  const md = page([
    "The ledger answers 409 when the key is busy.",
    "Past the limit, the answer is 429.",
    "The tables refuse UPDATE and DELETE.",
    "A business refusal starts the compensation.",
    "Reconciliation turns each divergence into an item.",
    "The fencing token only grows.",
    "The demo has the quota switched off.",
  ].join("\n"));
  assert.deepEqual(calques(md).map((c) => [c.line, c.text]), [
    [9, "answers 409"],
    [10, "answer is 429"],
    [11, "refuse"],
    [12, "refusal"],
    [13, "divergence"],
    [14, "only grows"],
    [15, "switched off"],
  ]);
});

test("titles, leads and link labels in the frontmatter count as prose", () => {
  const md = page("Body.", "title: Tenant data answers 404\nlead: A refused call\nsources:\n  - docs/EXPLICAR-DIVERGENCIA.md\nlinks:\n  - Why it refuses | decision:refuse");
  assert.deepEqual(calques(md).map((c) => [c.line, c.text]), [[2, "answers 404"], [3, "refused"], [7, "refuses"]]);
});

test("code, test names, link targets, heading ids and paths are left alone", () => {
  const md = page([
    "Call `explain_divergence` and read `An_unbalanced_journal_is_refused`.",
    "The log line reads `bank refused the payout` and the status reads `answers 409`.",
    "See [the tool](docs/en/EXPLAIN-DIVERGENCE.md) and <code>The_reader_refuses_to_write</code>.",
    "## Rejected calls {#refused-calls}",
    "```",
    "the API answers 409 and refuses",
    "```",
    "It returns 409 and rejects the write, and the response is 429.",
  ].join("\n"));
  assert.deepEqual(calques(md), []);
});

test("line numbers stay right after a fenced block", () => {
  const md = page(["```", "a", "b", "```", "The bank refuses it."].join("\n"));
  assert.deepEqual(calques(md).map((c) => c.line), [13]);
});

test("a prose rewrite that keeps every fact reports nothing", () => {
  const before = page("## Limits {#limits}\n\nThe ledger answers 409 `idempotency.in_progress` for 30 seconds, see [ledger](areas/ledger).");
  const after = page("## Limits {#limits}\n\nThe ledger returns 409 `idempotency.in_progress` for 30 seconds, see [ledger](areas/ledger).", "title: A better title\nlead: A clearer lead\nsources:\n  - docs/LEDGER.md\nlinks:\n  - Decision on SLOs | decision:slo");
  assert.deepEqual(factChanges(before, after), []);
});

test("a rewrite that changes a number, a code span, a link, an id or a source is reported", () => {
  const before = page("## Limits {#limits}\n\nIt returns 409 `a.code` for 30 seconds, see [ledger](areas/ledger).\n\n```\nmake test\n```");
  const after = page("## Limits {#limit}\n\nIt returns 409 `a.cod` for 60 seconds, see [ledger](areas/ledgers).\n\n```\nmake tests\n```", "title: A page\nlead: What you get\nsources:\n  - docs/LEDGE.md\nlinks:\n  - Decision: SLO | decision:slos");
  assert.deepEqual(factChanges(before, after).sort(), [
    'code: gained 1 x "`a.cod`"',
    'code: lost 1 x "`a.code`"',
    'fences: gained 1 x "```\\nmake tests\\n```"',
    'fences: lost 1 x "```\\nmake test\\n```"',
    'frontmatter: gained 1 x "links: decision:slos"',
    'frontmatter: gained 1 x "sources: docs/LEDGE.md"',
    'frontmatter: lost 1 x "links: decision:slo"',
    'frontmatter: lost 1 x "sources: docs/LEDGER.md"',
    'ids: gained 1 x "limit"',
    'ids: lost 1 x "limits"',
    'links: gained 1 x "areas/ledgers"',
    'links: lost 1 x "areas/ledger"',
    'numbers: gained 1 x "60"',
    'numbers: lost 1 x "30"',
  ]);
});

test("a change to the diagram, the icon or another non-prose key of the frontmatter is reported", () => {
  const front = (diagram, icon) => `title: A page\nicon: ${icon}\ndiagram: ${diagram}\nsources:\n  - docs/LEDGER.md`;
  assert.deepEqual(factChanges(page("Body.", front("tenant-and-bank-port", "bank")), page("Body.", front("tenant-bank-port", "vault"))).sort(), [
    'frontmatter: gained 1 x "diagram: tenant-bank-port"',
    'frontmatter: gained 1 x "icon: vault"',
    'frontmatter: lost 1 x "diagram: tenant-and-bank-port"',
    'frontmatter: lost 1 x "icon: bank"',
  ]);
});

test("facts compares with the merge base, so a base that moved after the branch is not a loss", (t) => {
  const repo = mkdtempSync(join(tmpdir(), "english-facts-"));
  t.after(() => rmSync(repo, { recursive: true, force: true }));
  const git = (...args) => execFileSync("git", ["-c", "user.name=lab", "-c", "user.email=lab@example.invalid", "-c", "commit.gpgsign=false", ...args], { cwd: repo, stdio: "pipe" });
  const write = (file, text) => { mkdirSync(join(repo, file, ".."), { recursive: true }); writeFileSync(join(repo, file), text); };
  const area = "docs-public/content/en/areas/ledger.md";
  git("init", "-q", "-b", "main");
  write("README.md", "The ledger answers 409.\n");
  write(area, page("The ledger answers 409 `ledger.unbalanced`."));
  git("add", "-A");
  git("commit", "-q", "-m", "base");
  git("checkout", "-q", "-b", "rewrite");
  write(area, page("The ledger returns 409 `ledger.unbalanced`."));
  git("commit", "-q", "-am", "rewrite");
  git("checkout", "-q", "main");
  write("README.md", "The ledger answers 409, and 42501 on a write for another tenant, see [Ledger](docs/en/LEDGER.md).\n");
  write(area, page("The ledger answers 409 `ledger.unbalanced`.\n\nIt connects as `ledger_app`."));
  git("commit", "-q", "-am", "main moves on");
  git("checkout", "-q", "rewrite");

  const clean = checkFacts("main", undefined, repo);
  assert.deepEqual(clean.files, [area]);
  assert.deepEqual(clean.changes, []);
  assert.equal(clean.commit, execFileSync("git", ["rev-parse", "main~1"], { cwd: repo, encoding: "utf8" }).trim());

  write(area, page("The ledger returns 422 `ledger.unbalanced`."));
  assert.deepEqual(checkFacts("main", undefined, repo).changes.sort(), [
    `${area}: numbers: gained 1 x "422"`,
    `${area}: numbers: lost 1 x "409"`,
  ]);
  assert.throws(() => checkFacts("no-such-branch", undefined, repo), /no common ancestor/);
});

test("the README and every public English page are free of the calques AGENTS.md lists", () => {
  assert.ok(ENGLISH_SCOPE().includes("README.md"));
  assert.ok(ENGLISH_SCOPE().some((f) => f.endsWith("content/en/tour/1-what-this-is.md")));
  assert.deepEqual(lint(), []);
});
