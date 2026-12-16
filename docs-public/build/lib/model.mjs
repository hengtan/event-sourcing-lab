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
  {
    const { intro, sections } = splitSections(c.decisions.body, 2);
    c.decisions.intro = intro;
    c.decisions.items = sections.map((s) => {
      const m = /^(.*?)\s+\{#([\w-]+)\}$/.exec(s.heading);
      if (!m) throw new Error(`${c.decisions.file}: decision heading needs {#slug}: ${s.heading}`);
      return { slug: m[2], title: m[1], body: s.body };
    });
  }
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

export const stepPath = (s) => `tour/${s.n}-${s.slug}/`;
