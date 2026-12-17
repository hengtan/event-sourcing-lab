import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { AREAS, AREA_SECTIONS, LOCALES, PHASES } from "./ui.mjs";
import { PUBLIC, parseFrontmatter } from "./util.mjs";
import { splitSections } from "./md.mjs";

const read = (...p) => readFileSync(join(PUBLIC, "content", ...p), "utf8");

const list = (v) => (Array.isArray(v) ? v : v ? [v] : []);

function fileInfo(locale, rel, extra = {}) {
  const raw = read(locale, rel);
  const { data, body } = parseFrontmatter(raw, `${locale}/${rel}`);
  return { file: `${locale}/${rel}`, fm: data, body, sources: list(data.sources), ...extra };
}

export function loadContent() {
  const out = {};
  for (const locale of LOCALES) out[locale] = loadLocale(locale);
  return out;
}

function loadLocale(locale) {
  const c = { locale, units: [] };
  const unit = (id, info) => {
    const u = { id, ...info };
    c.units.push(u);
    return u;
  };
  c.home = unit("home", fileInfo(locale, "home.md"));
  c.requirements = unit("requirements", fileInfo(locale, "requirements.md"));
  c.overview = unit("overview", fileInfo(locale, "overview.md"));
  c.architecture = unit("architecture", fileInfo(locale, "architecture.md"));
  c.reference = unit("reference", fileInfo(locale, "reference.md"));
  c.policy = unit("change-policy", fileInfo(locale, "change-policy.md"));
  c.updates = unit("updates", fileInfo(locale, "updates.md"));
  c.decisions = unit("decisions", fileInfo(locale, "decisions.md"));
  c.failures = unit("failures", fileInfo(locale, "failures.md"));
  c.walkthrough = unit("walkthrough", fileInfo(locale, "walkthrough.md"));
  c.delivery = unit("delivery", fileInfo(locale, "delivery.md"));
  c.steps = readdirSync(join(PUBLIC, "content", locale, "tour")).filter((f) => f.endsWith(".md")).sort((a, b) => parseInt(a) - parseInt(b)).map((f) => {
    const n = parseInt(f);
    const slug = f.replace(/^\d+-/, "").replace(/\.md$/, "");
    const u = unit(`tour-${n}`, fileInfo(locale, `tour/${f}`));
    return Object.assign(u, { n, slug, phase: PHASES.find((p) => p.steps.includes(n))?.id });
  });
  c.areas = AREAS.map((a) => {
    const u = unit(`area-${a.id}`, fileInfo(locale, `areas/${a.id}.md`));
    const { sections } = splitSections(u.body, 2);
    if (sections.length !== AREA_SECTIONS.length) throw new Error(`${u.file}: expected ${AREA_SECTIONS.length} sections, found ${sections.length}`);
    return Object.assign(u, { area: a, sections: sections.map((s, i) => ({ id: AREA_SECTIONS[i], heading: s.heading, body: s.body })) });
  });
  Object.assign(c.decisions, decisionLog(c.decisions.body, c.decisions.file));
  {
    const { intro, sections } = splitSections(c.updates.body, 2);
    c.updates.intro = intro;
    c.updates.entries = sections.map((s) => {
      const [date, area, ...rest] = s.heading.split("|").map((x) => x.trim());
      return { date, area, title: rest.join(" | "), body: s.body };
    });
  }
  return c;
}

const DECISION_LINE = /^@(ruled-out|supersedes|superseded-by)(?: (.*))?$/;

export function decisionLog(body, file = "decisions.md") {
  const { intro, sections } = splitSections(body, 2);
  const items = sections.map((s) => {
    const m = /^(.*?)\s+\{#([\w-]+)\}$/.exec(s.heading);
    if (!m) throw new Error(`${file}: decision heading needs {#slug}: ${s.heading}`);
    const d = { slug: m[2], title: m[1], ruledOut: null, supersedes: null, supersededBy: null };
    const prose = [];
    for (const line of s.body.split("\n")) {
      const k = DECISION_LINE.exec(line);
      if (!k) { prose.push(line); continue; }
      const field = { "ruled-out": "ruledOut", supersedes: "supersedes", "superseded-by": "supersededBy" }[k[1]];
      const value = (k[2] ?? "").trim();
      if (!value) throw new Error(`${file}: #${d.slug} has an empty @${k[1]}`);
      if (d[field] !== null) throw new Error(`${file}: #${d.slug} has more than one @${k[1]}`);
      d[field] = value;
    }
    d.body = prose.join("\n");
    return d;
  });
  const at = new Map(items.map((d, i) => [d.slug, i]));
  if (at.size !== items.length) throw new Error(`${file}: two decisions share a slug`);
  items.forEach((d, i) => {
    if (d.supersededBy !== null) {
      const j = at.get(d.supersededBy);
      if (j === undefined) throw new Error(`${file}: #${d.slug} is superseded by #${d.supersededBy}, which does not exist`);
      if (j <= i) throw new Error(`${file}: #${d.slug} is superseded by #${d.supersededBy}, which has to come after it`);
      if (items[j].supersedes !== d.slug) throw new Error(`${file}: #${d.supersededBy} has to say @supersedes ${d.slug}`);
    }
    if (d.supersedes !== null) {
      const j = at.get(d.supersedes);
      if (j === undefined || items[j].supersededBy !== d.slug) throw new Error(`${file}: #${d.slug} supersedes #${d.supersedes}, which has to say @superseded-by ${d.slug}`);
      if (d.ruledOut === null) throw new Error(`${file}: #${d.slug} replaces #${d.supersedes}, so it has to say what it ruled out`);
    }
  });
  return { intro, items };
}

export const stepPath = (s) => `tour/${s.n}-${s.slug}/`;
