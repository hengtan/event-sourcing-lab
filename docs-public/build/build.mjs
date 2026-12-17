import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { PUBLIC, REPO, esc, sha, repoUrl, demoUrl, repoLink } from "./lib/util.mjs";
import { AREAS, AREA_SECTIONS, LOCALES, PHASES, ui } from "./lib/ui.mjs";
import { loadContent } from "./lib/model.mjs";
import { renderBlocks, inline, splitSections, plainText, codeBlock, cellsOf } from "./lib/md.mjs";
import { loadFigure, figureCss, sharedFigureStyle, standaloneSvg } from "./lib/figures.mjs";
import { icon, spriteFor } from "./lib/icons.mjs";
import { SERVICES, specFor, rowsFor, exampleFor, titleOf, versionOf } from "./lib/api.mjs";
import { makeShell, I, COPY_ICON } from "./shell.mjs";
import { toMarkdown, unescape } from "./lib/mdcopy.mjs";
import { CAPTURE_DIR, CAPTURE_THEMES } from "./captures.mjs";

const BASE = (process.env.DOCS_PUBLIC_BASE ?? "/docs/").replace(/\/?$/, "/");
const TRYIT = process.env.DOCS_PUBLIC_TRYIT ?? "same-origin";
const DEMO_HINT = process.env.DOCS_PUBLIC_DEMO_HINT ?? "";
const OUT = process.env.DOCS_PUBLIC_OUT ?? join(PUBLIC, "dist");
const SRC = join(PUBLIC, "src");

const ASSETS = ["site.css", "app.js", "theme.js", "reference.js", "root.js", "favicon.svg"];
const v = Object.fromEntries(ASSETS.map((f) => [f, sha(readFileSync(join(SRC, f))).slice(0, 8)]));
const shell = makeShell({ base: BASE, tryit: TRYIT, demoHint: DEMO_HINT, v });
const { href } = shell;
const content = loadContent();

const files = new Map();
const put = (path, data) => files.set(path, data);

const STATUS = { 200: "200 OK", 201: "201 Created", 202: "202 Accepted", 204: "204 No Content" };
const opHash = (r) => `tag/${r.tag.toLowerCase().replace(/\s+/g, "-")}/${r.method}${r.path}`;
const methodChip = (m) => `<span class="chip-m m-${m.toLowerCase()}">${m}</span>`;
const fmtDate = (d, loc) => new Intl.DateTimeFormat(loc === "pt" ? "pt-BR" : "en-US", { dateStyle: "medium", timeZone: "UTC" }).format(new Date(`${d}T00:00:00Z`));
const words = (s) => s.split(/\s+/).filter(Boolean).length;

const RUN_ORDER = ["transfer-compensated", "account", "transfer-completed"];

function pngSize(file) {
  const head = readFileSync(file).subarray(0, 24);
  if (head.toString("latin1", 12, 16) !== "IHDR") throw new Error(`${file} is not a PNG`);
  return { width: head.readUInt32BE(16), height: head.readUInt32BE(20) };
}

function gallery(loc, t, links) {
  const card = (id) => {
    const [title, caption] = t.runShots[id];
    const imgs = CAPTURE_THEMES.map((th) => {
      const file = join(REPO, CAPTURE_DIR, loc, `${id}-${th}.png`);
      if (!existsSync(file)) throw new Error(`capture ${id} (${loc}, ${th}) has no PNG at ${file}; run make screenshots`);
      const { width, height } = pngSize(file);
      const src = `${BASE}assets/img/console/${loc}/${id}-${th}.png`;
      return `<a class="run-zoom only-${th}" href="${src}" aria-label="${esc(`${t.openFull}: ${title}`)}"><img src="${src}" width="${width}" height="${height}" alt="${esc(`${title}. ${caption}`)}" loading="lazy" decoding="async"></a>`;
    }).join("");
    return `<figure class="run-card" data-capture="${id}"><div class="run-frame">${imgs}</div><figcaption><strong>${esc(title)}</strong> ${esc(caption)}</figcaption></figure>`;
  };
  const link = (to, label, external) => `<a class="run-link" href="${esc(to)}"${external ? ' rel="noopener" target="_blank"' : ""}><span>${esc(label)}</span>${external ? I.ext : I.right}</a>`;
  return `<section class="run" aria-labelledby="run-h"><div class="run-in run-grid"><div class="run-head"><h2 id="run-h">${esc(t.runTitle)}</h2><p class="run-lead">${esc(t.runLead)}</p><p class="run-links">${link(demoUrl, t.runDemo, true)}${link(links.fails, t.runFails, false)}</p></div>${RUN_ORDER.map(card).join("")}</div></section>`;
}

function makeResolver(loc, c) {
  return (target) => {
    const m = /^(area|decision|step|repo):(.+)$/.exec(target);
    if (m) {
      const [, kind, val] = m;
      if (kind === "area") {
        const [id, sec] = val.split("/");
        const sections = { errors: "errors", guide: "guide", events: "events", limits: "limits" };
        return { href: href(loc, `architecture/${id}/${sec ? `${sections[sec]}/` : ""}`) };
      }
      if (kind === "decision") return { href: `${href(loc, "decisions/")}#${val}` };
      if (kind === "step") {
        const s = c.steps.find((x) => x.n === Number(val));
        return { href: href(loc, `tour/${s.n}-${s.slug}/`) };
      }
      return { href: repoLink(val), external: true };
    }
    const pages = { requirements: "requirements/", failures: "failures/", walkthrough: "walkthrough/", delivery: "delivery/", architecture: "architecture/", decisions: "decisions/", updates: "updates/", reference: "reference/", policy: "change-policy/", tour: "tour/" };
    if (pages[target]) return { href: href(loc, pages[target]) };
    if (target === "demo") return { href: demoUrl, external: true };
    return { href: target, external: /^https?:/.test(target) };
  };
}

function expandDirectives(src, loc, area, { markdown = false } = {}) {
  const t = ui[loc];
  return src.replace(/^@example (\w+) (\w+)$/gm, (_, svc, op) => {
    const ex = exampleFor(svc, op, loc);
    const headers = [`Content-Type: application/json`, `X-Lab-Csrf: 1`];
    if (ex.needsKey) headers.push("Idempotency-Key: <new UUID>");
    const [code, body] = Object.entries(ex.responses)[0];
    return [
      `**${t.schema}: ${ex.summary}**`,
      "```http",
      `${ex.method} ${ex.base}${ex.path}`,
      ...headers,
      "",
      JSON.stringify(ex.request, null, 2),
      "```",
      `**${t.response} (${STATUS[code] ?? code}):**`,
      "```json",
      JSON.stringify(body, null, 2),
      "```",
    ].join("\n");
  }).replace(/^@operations$/gm, () => {
    const rows = (area?.services ?? []).flatMap((s) => rowsFor(s, loc).map((r) => ({ ...r, service: s })));
    if (!rows.length) return "";
    if (markdown) return rows.map((r) => `- [\`${r.method} ${r.path}\`](${href(loc, "reference/")}?s=${r.service}#${opHash(r)}): ${r.summary}`).join("\n");
    return `<nav class="ops" aria-label="${esc(t.operationsOf)}">${rows.map((r) => `<a class="op" href="${href(loc, "reference/")}?s=${r.service}#${opHash(r)}">${methodChip(r.method)}<code>${esc(r.path)}</code><span class="op-sum">${esc(r.summary)}</span>${r.auth ? `<span class="op-lock" title="${esc(t.signedOutNote)}">${I.lock}</span>` : ""}</a>`).join("")}</nav>`;
  });
}

function fig(loc, id, { eager = false } = {}) {
  const f = loadFigure(id, loc);
  return `<figure class="figure" id="fig-${id}"><div class="figure-bar"><span class="figure-cap">${f.title}</span><span class="figure-act"><button type="button" class="icon-btn sm" data-fig-link aria-label="${esc(ui[loc].copyLink)}" title="${esc(ui[loc].copyLink)}">${I.link}</button><button type="button" class="icon-btn sm" data-fig-open aria-label="${esc(ui[loc].openFull)}" title="${esc(ui[loc].openFull)}">${I.expand}</button></span></div><div class="fig-scroll" tabindex="0" role="group" aria-label="${esc(ui[loc].diagram)}: ${f.title}"><div class="fig" style="--fw:${f.width}">${f.svg}</div></div><p class="figure-hint">${esc(ui[loc].figureHint)}</p></figure>`;
}

const prevNext = (loc, prev, next) => {
  const t = ui[loc];
  const card = (p, dir) => (p ? `<a class="pager-${dir}" href="${p.href}" rel="${dir === "prev" ? "prev" : "next"}"><span class="pager-k">${dir === "prev" ? I.left : ""}${esc(dir === "prev" ? t.previous : t.next)}${dir === "next" ? I.right : ""}</span><span class="pager-t">${esc(p.title)}</span></a>` : "<span></span>");
  return `<nav class="pager" aria-label="${esc(t.previous)} / ${esc(t.next)}">${card(prev, "prev")}${card(next, "next")}</nav>`;
};

const helpful = (loc) => `<div class="helpful" data-helpful><p>${esc(ui[loc].helpful)}</p><div><button type="button" class="btn btn-quiet" data-yes>${esc(ui[loc].yes)}</button><button type="button" class="btn btn-quiet" data-no>${esc(ui[loc].no)}</button></div><p class="helpful-thanks muted" role="status" hidden>${esc(ui[loc].thanks)}</p></div>`;

const tocAside = (loc, toc) => {
  const t = ui[loc];
  return `<aside class="toc" aria-label="${esc(t.onThisPage)}"><div class="toc-in">${toc.length ? `<p class="toc-label">${esc(t.onThisPage)}</p><ul>${toc.map((e) => `<li class="l${e.level}"><a href="#${e.id}">${e.title}</a></li>`).join("")}</ul>` : ""}<div class="meter" data-meter><span>${esc(t.read)} <b data-read>0</b>%</span><i class="bar"><b data-bar></b></i></div></div></aside>`;
};

const linksOf = (fm, loc, c) => {
  const resolve = makeResolver(loc, c);
  return (Array.isArray(fm.links) ? fm.links : []).map((l) => {
    const [label, target] = l.split("|").map((x) => x.trim());
    const r = resolve(target);
    return `<a class="deeper-link" href="${esc(r.href)}">${esc(label)}${I.right}</a>`;
  });
};

const crumbs = (loc, items) => `<nav class="crumbs" aria-label="${esc(ui[loc].breadcrumb)}"><ol>${items.map(([label, h], i) => `<li>${h ? `<a href="${h}">${esc(label)}</a>` : `<span aria-current="page">${esc(label)}</span>`}</li>`).join("")}</ol></nav>`;

const pages = []; // {loc, path, html, title, lead, kind, section, id, text}
const llms = Object.fromEntries(LOCALES.map((loc) => [loc, []]));
const mdFigures = new Set();
const mdHref = (loc, path) => `${BASE}${loc}/${path}index.md`;
const figureSvg = (id, loc, th = "light") => `${BASE}assets/diagrams/${id}${loc === "pt" ? ".pt" : ""}.${th}.svg`;
function build(loc) {
  const c = content[loc];
  const t = ui[loc];
  const resolve = makeResolver(loc, c);
  const ctx = { labels: t, resolve };
  const stepHref = (s) => href(loc, `tour/${s.n}-${s.slug}/`);
  const searchEntries = [];
  const addSearch = (title, url, group, text, extra = "") => searchEntries.push({ t: title, u: url, g: group, x: plainText(text).slice(0, 220), k: extra });

  const pageActions = (path) => `<div class="page-acts"><button type="button" class="btn btn-quiet page-copy" data-copy-page="${mdHref(loc, path)}" data-done="${esc(t.copied)}" data-failed="${esc(t.copyFailed)}" title="${esc(t.copyPageHint)}">${COPY_ICON}<span data-copy-label>${esc(t.copyPage)}</span></button><details class="page-more" data-page-more><summary aria-label="${esc(t.pageActions)}">${I.chevron}</summary><div class="menu-pop"><a href="${mdHref(loc, path)}">${esc(t.viewMarkdown)}</a><a href="${BASE}llms.txt">${esc(t.llmsIndex)}</a></div></details><span class="sr-only" role="status" aria-live="polite" data-copy-status></span></div>`;

  const emit = (page, main, aside = "", { md, ...extra } = {}) => {
    if (typeof md !== "string") throw new Error(`${loc}/${page.path}: every page needs its Markdown copy`);
    put(`${loc}/${page.path}index.md`, toMarkdown({ title: page.title, lead: page.lead ?? "", body: md, resolve, figure: (id) => { mdFigures.add(id); return `![${unescape(loadFigure(id, loc).title)}](${figureSvg(id, loc)})`; } }));
    llms[loc].push(`- [${page.title.replace(/\*\*/g, "")}](${mdHref(loc, page.path)}): ${page.lead ?? ""}`);
    main = main.replace(/<nav class="crumbs"[\s\S]*?<\/nav>/, (crumbsNav) => `<div class="doc-bar">${crumbsNav}${pageActions(page.path)}</div>`);
    extra.extraHead = `<link rel="alternate" type="text/markdown" href="${mdHref(loc, page.path)}">${extra.extraHead ? `\n${extra.extraHead}` : ""}`;
    const html = shell.document({ loc, page, main, aside, c, ...extra });
    const sprite = spriteFor(html);
    const out = html.replace('<a class="skip"', `${sprite}<a class="skip"`);
    pages.push({ loc, path: page.path, id: page.id, title: page.title, lead: page.lead });
    put(`${loc}/${page.path}index.html`, out);
  };

  const sourcesBlock = (u) => "";

  // HOME
  {
    const { sections } = splitSections(c.home.body, 2);
    const topics = c.areas.map((a) => `<a class="topic" href="${href(loc, `architecture/${a.area.id}/`)}">${icon(a.area.icon, "ic topic-ic")}<span class="topic-t">${esc(a.fm.title)}</span><span class="topic-d">${esc(a.fm.lead)}</span></a>`).join("");
    const main = `<main id="main" class="home">
<section class="hero"><div class="hero-in"><p class="eyebrow">${esc(t.name)}</p><h1>${inline(c.home.fm.title, ctx)}</h1><p class="hero-lead">${esc(c.home.fm.lead)}</p><div class="hero-cta"><a class="btn btn-solid btn-lg" href="${href(loc, "tour/1-what-this-is/")}">${esc(t.startTour)}</a><a class="btn btn-quiet btn-lg" href="${href(loc, "reference/")}">${esc(t.apiReference)}</a></div></div>
<div class="hero-shot"><picture class="shot"><img class="only-light" src="${BASE}assets/img/live-console-light.png" width="1440" height="900" alt="${esc(t.homeTitle)} console, light theme" decoding="async"><img class="only-dark" src="${BASE}assets/img/live-console-dark.png" width="1440" height="900" alt="${esc(t.homeTitle)} console, dark theme" decoding="async"></picture></div></section>
<section class="band" aria-label="${esc(t.discover)}">${sections.map((s) => `<div class="band-col"><h2>${esc(s.heading)}</h2><p>${inline(s.body.trim(), ctx)}</p></div>`).join("")}</section>
${gallery(loc, t, { fails: href(loc, "tour/4-a-transfer-that-fails/") })}
<section class="topics" aria-labelledby="topics-h"><div class="topics-in"><h2 id="topics-h">${esc(t.exploreTopics)}</h2><div class="topic-row">${topics}</div></div></section>
</main>`;
    emit({ id: "home", kind: "home", section: "home", path: "", title: c.home.fm.title.replace(/\*\*/g, ""), lead: c.home.fm.lead }, main, "", { md: c.home.body });
    addSearch(t.startTour, `${loc}/tour/1-what-this-is/`, "guides", c.home.fm.lead);
  }

  // REQUIREMENTS
  {
    const body = renderBlocks(c.requirements.body.replace(/^@figure ([\w-]+)$/gm, '<div data-figure="$1"></div>'), ctx);
    body.html = body.html.replace(/<div data-figure="([\w-]+)"><\/div>/g, (_, id) => fig(loc, id));
    const deeper = linksOf(c.requirements.fm, loc, c);
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.gettingStarted, null], [t.tabs.requirements, null]])}<h1>${esc(c.requirements.fm.title)}</h1><p class="lead">${esc(c.requirements.fm.lead)}</p><div class="prose">${body.html}</div>${deeper.length ? `<section id="deeper" class="deeper anchor-target"><h2>${esc(t.deeper)}</h2><div class="deeper-row">${deeper.join("")}</div></section>` : ""}${prevNext(loc, null, { href: href(loc, "tour/"), title: c.overview.fm.title })}${helpful(loc)}</article></main>`;
    emit({ id: "requirements", kind: "doc", section: "requirements", path: "requirements/", title: c.requirements.fm.title, lead: c.requirements.fm.lead }, main, tocAside(loc, body.toc), { md: c.requirements.body });
    addSearch(c.requirements.fm.title, `${loc}/requirements/`, "guides", `${c.requirements.fm.lead} ${c.requirements.body}`);
  }

  // FAILURES
  {
    const f = c.failures;
    const body = renderBlocks(f.body, ctx);
    const deeper = linksOf(f.fm, loc, c);
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.gettingStarted, null], [f.fm.title, null]])}<h1>${esc(f.fm.title)}</h1><p class="lead">${esc(f.fm.lead)}</p><div class="prose">${body.html}</div>${deeper.length ? `<section id="deeper" class="deeper anchor-target"><h2>${esc(t.deeper)}</h2><div class="deeper-row">${deeper.join("")}</div></section>` : ""}${helpful(loc)}</article></main>`;
    emit({ id: "failures", kind: "doc", section: "requirements", path: "failures/", title: f.fm.title, lead: f.fm.lead }, main, tocAside(loc, body.toc), { md: f.body });
    addSearch(f.fm.title, `${loc}/failures/`, "guides", f.fm.lead);
    for (const s of splitSections(f.body, 2).sections) {
      const id = /\{#([\w-]+)\}$/.exec(s.heading)?.[1];
      for (const line of s.body.split("\n").filter((l) => /^\|/.test(l)).slice(2)) {
        const [failure, response, test] = cellsOf(line);
        addSearch(plainText(failure), `${loc}/failures/${id ? `#${id}` : ""}`, "failures", `${response} ${test}`);
      }
    }
  }

  // WALKTHROUGH
  {
    const w = c.walkthrough;
    const body = renderBlocks(w.body, ctx);
    const deeper = linksOf(w.fm, loc, c);
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.gettingStarted, null], [w.fm.title, null]])}<h1>${esc(w.fm.title)}</h1><p class="lead">${esc(w.fm.lead)}</p><div class="prose">${body.html}</div>${deeper.length ? `<section id="deeper" class="deeper anchor-target"><h2>${esc(t.deeper)}</h2><div class="deeper-row">${deeper.join("")}</div></section>` : ""}${helpful(loc)}</article></main>`;
    emit({ id: "walkthrough", kind: "doc", section: "overview", path: "walkthrough/", title: w.fm.title, lead: w.fm.lead }, main, tocAside(loc, body.toc), { md: w.body });
    addSearch(w.fm.title, `${loc}/walkthrough/`, "guides", `${w.fm.lead} ${w.body}`);
  }

  // DELIVERY
  {
    const d = c.delivery;
    const body = renderBlocks(d.body.replace(/^@figure ([\w-]+)$/gm, '<div data-figure="$1"></div>'), ctx);
    body.html = body.html.replace(/<div data-figure="([\w-]+)"><\/div>/g, (_, id) => fig(loc, id));
    const deeper = linksOf(d.fm, loc, c);
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.gettingStarted, null], [d.fm.title, null]])}<h1>${esc(d.fm.title)}</h1><p class="lead">${esc(d.fm.lead)}</p><div class="prose">${body.html}</div>${deeper.length ? `<section id="deeper" class="deeper anchor-target"><h2>${esc(t.deeper)}</h2><div class="deeper-row">${deeper.join("")}</div></section>` : ""}${helpful(loc)}</article></main>`;
    emit({ id: "delivery", kind: "doc", section: "overview", path: "delivery/", title: d.fm.title, lead: d.fm.lead }, main, tocAside(loc, body.toc), { md: d.body });
    addSearch(d.fm.title, `${loc}/delivery/`, "guides", `${d.fm.lead} ${d.body}`);
  }

  // TOUR OVERVIEW
  {
    const phases = PHASES.map((ph) => `<section class="phase"><h2 class="phase-h"><span class="phase-n">${esc(t.phase)} ${ph.id}</span>${esc(t.phases[ph.id])}</h2><ol class="phase-steps">${ph.steps.map((n) => { const s = c.steps.find((x) => x.n === n); return `<li><a href="${stepHref(s)}">${icon(s.fm.icon, "ic")}<span class="ps-n">${n}</span><span class="ps-t">${esc(s.fm.short)}</span><span class="ps-d">${esc(s.fm.lead)}</span></a></li>`; }).join("")}</ol></section>`).join("");
    const body = renderBlocks(c.overview.body, ctx).html;
    const first = c.steps[0];
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.gettingStarted, null], [t.overview, null]])}<h1>${esc(c.overview.fm.title)}</h1><p class="lead">${esc(c.overview.fm.lead)}</p><div class="phasemap">${phases}</div><div class="prose">${body}</div><p><a class="btn btn-solid" href="${stepHref(first)}">${esc(t.startTour)}</a></p>${pager({ href: href(loc, "requirements/"), title: c.requirements.fm.title }, { href: stepHref(first), title: first.fm.title })}${helpful(loc)}</article></main>`;
    function pager(p, n) { return prevNext(loc, p, n); }
    const phasesMd = PHASES.map((ph) => `## ${t.phase} ${ph.id}: ${t.phases[ph.id]}\n\n${ph.steps.map((n) => { const s = c.steps.find((x) => x.n === n); return `${n}. [${s.fm.title}](${mdHref(loc, `tour/${s.n}-${s.slug}/`)}): ${s.fm.lead}`; }).join("\n")}`).join("\n\n");
    emit({ id: "overview", kind: "doc", section: "overview", path: "tour/", title: c.overview.fm.title, lead: c.overview.fm.lead }, main, tocAside(loc, []), { md: `${phasesMd}\n\n${c.overview.body}` });
    addSearch(c.overview.fm.title, `${loc}/tour/`, "guides", c.overview.fm.lead);
  }

  // TOUR STEPS
  for (const s of c.steps) {
    const total = c.steps.length;
    const prev = c.steps.find((x) => x.n === s.n - 1);
    const next = c.steps.find((x) => x.n === s.n + 1);
    const ph = PHASES.find((p) => p.id === s.phase);
    const diagrams = s.fm.diagram ? s.fm.diagram.split(",").map((x) => x.trim()) : [];
    const rail = `<div class="rail" role="navigation" aria-label="${esc(t.stepsNav)}"><p class="rail-label">${esc(t.step)} <b>${s.n}</b> ${esc(t.of)} ${total}</p><ol class="rail-steps">${c.steps.map((x) => `<li><a href="${stepHref(x)}" class="${x.n === s.n ? "is-cur" : x.n < s.n ? "is-done" : ""}"${x.n === s.n ? ' aria-current="step"' : ""} aria-label="${esc(`${t.step} ${x.n}: ${x.fm.title}`)}"><i></i></a></li>`).join("")}</ol><p class="rail-keys muted">${esc(t.keys)}</p></div>`;
    let hero = "";
    if (s.fm.image) hero = `<figure class="shot-frame"><picture class="shot"><img class="only-light" src="${BASE}assets/img/live-console-light.png" width="1440" height="900" alt="${esc(t.homeTitle)} console, light theme" decoding="async"><img class="only-dark" src="${BASE}assets/img/live-console-dark.png" width="1440" height="900" alt="${esc(t.homeTitle)} console, dark theme" decoding="async"></picture></figure>`;
    const figs = diagrams.map((d) => fig(loc, d)).join("");
    const body = renderBlocks(s.body, ctx);
    const deeper = linksOf(s.fm, loc, c);
    const buttons = s.n === 1 ? `<div class="step-cta"><a class="btn btn-solid" href="${demoUrl}" rel="noopener" target="_blank">${esc(t.demo)}${I.ext}</a><a class="btn btn-quiet" href="${href(loc, "reference/")}">${esc(t.apiReference)}</a><a class="btn btn-quiet" href="${repoUrl}" rel="noopener" target="_blank">${esc(t.source)}${I.ext}</a></div>` : "";
    const toc = [...(diagrams.length ? [{ level: 2, id: "diagram", title: t.diagram }] : []), { level: 2, id: "in-short", title: t.inShort }, ...(deeper.length ? [{ level: 2, id: "deeper", title: t.deeper }] : [])];
    const main = `<main id="main" class="doc" data-step="${s.n}"><article>${crumbs(loc, [[t.gettingStarted, href(loc, "tour/")], [`${t.phase} ${ph.id}: ${t.phases[ph.id]}`, null], [`${t.step} ${s.n}`, null]])}${rail}<h1>${esc(s.fm.title)}</h1><p class="lead">${esc(s.fm.lead)}</p>${buttons}<div id="diagram" class="anchor-target">${hero}${figs}</div><div id="in-short" class="prose anchor-target">${body.html}</div>${deeper.length ? `<section id="deeper" class="deeper anchor-target"><h2>${esc(t.deeper)}</h2><div class="deeper-row">${deeper.join("")}</div></section>` : ""}${prevNext(loc, prev && { href: stepHref(prev), title: `${prev.n}. ${prev.fm.title}` }, next && { href: stepHref(next), title: `${next.n}. ${next.fm.title}` })}${helpful(loc)}</article></main>`;
    emit({ id: `tour-${s.n}`, kind: "doc", section: s.n === 9 ? "limits" : "overview", path: `tour/${s.n}-${s.slug}/`, title: s.fm.title, lead: s.fm.lead, wide: true }, main, "", { md: `${diagrams.map((d) => `@figure ${d}`).join("\n\n")}\n\n${s.body}` });
    addSearch(`${s.n}. ${s.fm.title}`, `${loc}/tour/${s.n}-${s.slug}/`, "guides", `${s.fm.lead} ${s.body}`);
  }

  // ARCHITECTURE HUB
  {
    const body = splitSections(c.architecture.body, 2);
    const where = body.sections[0];
    const row = HUB_DIAGRAMS.map((id) => {
      const f = loadFigure(id, loc);
      const step = c.steps.find((x) => (x.fm.diagram ?? "").split(",").map((y) => y.trim()).includes(id));
      return `<li class="dcard"><a href="${stepHref(step)}"><span class="dcard-img"><img class="only-light" loading="lazy" decoding="async" src="${BASE}assets/diagrams/${id}${loc === "pt" ? ".pt" : ""}.light.svg" alt="" width="${f.width}" height="${f.height}"><img class="only-dark" loading="lazy" decoding="async" src="${BASE}assets/diagrams/${id}${loc === "pt" ? ".pt" : ""}.dark.svg" alt="" width="${f.width}" height="${f.height}"></span><span class="dcard-t">${f.title}</span><span class="dcard-s">${esc(t.step)} ${step.n}</span></a></li>`;
    }).join("");
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.tabs.architecture, null]])}<h1>${esc(c.architecture.fm.title)}</h1><p class="lead">${esc(c.architecture.fm.lead)}</p><div class="step-cta"><a class="btn btn-solid" href="${stepHref(c.steps[0])}">${esc(t.startTour)}</a><a class="btn btn-quiet" href="${href(loc, "reference/")}">${esc(t.apiReference)}</a></div><section class="wide-card"><div><h2>${esc(where.heading)}</h2>${renderBlocks(where.body, ctx).html}</div><a class="btn btn-quiet" href="${href(loc, "architecture/accounts/")}">${esc(c.areas[0].fm.title)}${I.right}</a></section><section class="dcards" aria-labelledby="dc-h"><div class="dcards-head"><h2 id="dc-h">${esc(t.hubDiagrams)}</h2><span><button type="button" class="icon-btn" data-scroll="-1" aria-label="${esc(t.prevCards)}">${I.left}</button><button type="button" class="icon-btn" data-scroll="1" aria-label="${esc(t.nextCards)}">${I.right}</button></span></div><ul class="dcard-row" data-row tabindex="0" aria-label="${esc(t.hubDiagrams)}">${row}</ul></section>${helpful(loc)}</article></main>`;
    emit({ id: "architecture", kind: "doc", section: "architecture", path: "architecture/", title: c.architecture.fm.title, lead: c.architecture.fm.lead }, main, tocAside(loc, []), { md: `${c.architecture.body}\n\n## ${t.modules}\n\n${c.areas.map((a) => `- [${a.fm.title}](${mdHref(loc, `architecture/${a.area.id}/`)}): ${a.fm.lead}`).join("\n")}` });
    addSearch(c.architecture.fm.title, `${loc}/architecture/`, "guides", c.architecture.fm.lead);
  }

  // AREAS
  const flat = [];
  for (const a of c.areas) for (const sec of a.sections) flat.push({ a, sec });
  flat.forEach(({ a, sec }, idx) => {
    const sid = sec.id;
    const p = sid === "fundamentals" ? `architecture/${a.area.id}/` : `architecture/${a.area.id}/${sid}/`;
    const md = expandDirectives(sec.body, loc, a.area);
    const body = renderBlocks(md, ctx);
    const pv = flat[idx - 1];
    const nx = flat[idx + 1];
    const link = (x) => x && { href: href(loc, x.sec.id === "fundamentals" ? `architecture/${x.a.area.id}/` : `architecture/${x.a.area.id}/${x.sec.id}/`), title: `${x.a.fm.title}: ${t.areaSections[x.sec.id]}` };
    const title = `${a.fm.title}: ${t.areaSections[sid]}`;
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.tabs.architecture, href(loc, "architecture/")], [a.fm.title, href(loc, `architecture/${a.area.id}/`)], [t.areaSections[sid], null]])}<h1>${esc(title)}</h1>${sid === "fundamentals" ? `<p class="lead">${esc(a.fm.lead)}</p>` : ""}<div class="prose">${body.html}</div>${prevNext(loc, link(pv), link(nx))}${helpful(loc)}</article></main>`;
    emit({ id: `area-${a.area.id}-${sid}`, kind: "doc", section: "architecture", area: a.area.id, path: p, title, lead: a.fm.lead }, main, tocAside(loc, body.toc), { md: expandDirectives(sec.body, loc, a.area, { markdown: true }) });
    addSearch(title, `${loc}/${p}`, "guides", `${a.fm.lead} ${sec.body}`);
  });

  // DECISIONS
  {
    const titleOfDecision = (slug) => c.decisions.items.find((x) => x.slug === slug).title;
    const items = c.decisions.items.map((d, i) => {
      const r = renderBlocks(d.body, ctx);
      const status = d.supersededBy
        ? `<p class="adr-status"><span class="chip adr-chip">${esc(t.superseded)}</span><span>${esc(t.supersededByShort)} <a href="#${d.supersededBy}">${esc(titleOfDecision(d.supersededBy))}</a></span></p>`
        : d.supersedes ? `<p class="adr-status"><span>${esc(t.supersedes)} <a href="#${d.supersedes}">${esc(titleOfDecision(d.supersedes))}</a></span></p>` : "";
      const ruled = d.ruledOut ? `<p class="adr-alt"><span class="adr-k">${esc(t.ruledOut)}</span><span>${inline(d.ruledOut, ctx)}</span></p>` : "";
      return `<article class="adr anchor-target${d.supersededBy ? " is-superseded" : ""}" id="${d.slug}"><p class="adr-n">${String(i + 1).padStart(2, "0")}</p><h2><a class="anchor" href="#${d.slug}" aria-label="${esc(d.title)}">#</a>${esc(d.title)}</h2>${status}<div class="prose">${r.html}</div>${ruled}</article>`;
    }).join("");
    const decisionsMd = c.decisions.items.map((d) => {
      const link = (slug) => `[${titleOfDecision(slug)}](${href(loc, "decisions/")}#${slug})`;
      const status = d.supersededBy ? `${t.supersededBy} ${link(d.supersededBy)}.\n\n` : d.supersedes ? `${t.supersedes} ${link(d.supersedes)}.\n\n` : "";
      return `## ${d.title}\n\n${status}${d.body.trim()}${d.ruledOut ? `\n\n${t.ruledOut}: ${d.ruledOut}` : ""}`;
    }).join("\n\n");
    const toc = c.decisions.items.map((d) => ({ level: 2, id: d.slug, title: esc(d.title) }));
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.tabs.decisions, null]])}<h1>${esc(c.decisions.fm.title)}</h1><p class="lead">${esc(c.decisions.fm.lead)}</p><div class="prose">${renderBlocks(c.decisions.intro, ctx).html}</div>${items}${helpful(loc)}</article></main>`;
    emit({ id: "decisions", kind: "doc", section: "decisions", path: "decisions/", title: c.decisions.fm.title, lead: c.decisions.fm.lead }, main, tocAside(loc, toc), { md: `${c.decisions.intro.trim()}\n\n${decisionsMd}` });
    for (const d of c.decisions.items) addSearch(d.title, `${loc}/decisions/#${d.slug}`, "decisions", `${d.body} ${d.ruledOut ?? ""}`);
  }

  // UPDATES + POLICY
  {
    const areaName = (id) => (id === "platform" ? t.platform : c.areas.find((a) => a.area.id === id)?.fm.title ?? id);
    const entryHtml = (e) => {
      const r = renderBlocks(e.body, ctx);
      const planned = e.date === "planned";
      return `<article class="upd" data-kind="${planned ? "planned" : "recent"}"><div class="upd-d">${planned ? "" : `<time datetime="${e.date}">${esc(fmtDate(e.date, loc))}</time>`}</div><div class="upd-b"><h3>${esc(e.title)}</h3><div class="prose">${r.html}</div><p class="upd-meta"><a class="chip" href="${href(loc, `updates/${e.area}/`)}">${esc(areaName(e.area))}</a></p></div></article>`;
    };
    const makeUpdates = (areaId) => {
      const list = c.updates.entries.filter((e) => !areaId || e.area === areaId);
      const recent = list.filter((e) => e.date !== "planned");
      const planned = list.filter((e) => e.date === "planned");
      const empty = `<p class="muted">${esc(t.noUpdates)}</p>`;
      const title = areaId ? `${c.updates.fm.title}: ${areaName(areaId)}` : c.updates.fm.title;
      const rail = `<aside class="rail-cards"><div class="rcard"><h2>${esc(t.questions)}</h2><a class="btn btn-quiet" href="${repoUrl}/issues" rel="noopener" target="_blank">GitHub${I.ext}</a></div><div class="rcard"><h2>${esc(t.readDocs)}</h2><a class="btn btn-quiet" href="${href(loc, "tour/")}">${esc(t.tabs.overview)}${I.right}</a></div></aside>`;
      const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.tabs.updates, areaId ? href(loc, "updates/") : null], ...(areaId ? [[areaName(areaId), null]] : [])])}<h1>${esc(title)}</h1><p class="lead">${esc(c.updates.fm.lead)}</p><div class="tablist" role="tablist" data-tabs><button role="tab" type="button" id="tab-recent" aria-controls="panel-recent" aria-selected="true">${esc(t.recent)}</button><button role="tab" type="button" id="tab-planned" aria-controls="panel-planned" aria-selected="false" tabindex="-1">${esc(t.planned)}</button></div><section role="tabpanel" id="panel-recent" aria-labelledby="tab-recent" class="panel">${recent.length ? recent.map(entryHtml).join("") : empty}</section><section role="tabpanel" id="panel-planned" aria-labelledby="tab-planned" class="panel" hidden><p class="muted">${esc(t.plannedNote)}</p>${planned.length ? planned.map(entryHtml).join("") : empty}</section>${helpful(loc)}</article></main>`;
      const p = areaId ? `updates/${areaId}/` : "updates/";
      const entryMd = (e) => `## ${e.title}\n\n${e.date === "planned" ? t.planned : e.date}, ${areaName(e.area)}\n\n${e.body.trim()}`;
      emit({ id: areaId ? `updates-${areaId}` : "updates", kind: "doc", section: "updates", path: p, title, lead: c.updates.fm.lead }, main, rail, { md: list.map(entryMd).join("\n\n") });
    };
    makeUpdates(null);
    for (const a of ["platform", ...c.areas.map((x) => x.area.id)]) makeUpdates(a);
    addSearch(c.updates.fm.title, `${loc}/updates/`, "guides", c.updates.fm.lead);
    const pol = renderBlocks(c.policy.body, ctx);
    const main = `<main id="main" class="doc"><article>${crumbs(loc, [[t.tabs.updates, href(loc, "updates/")], [c.policy.fm.title, null]])}<h1>${esc(c.policy.fm.title)}</h1><p class="lead">${esc(c.policy.fm.lead)}</p><div class="prose">${pol.html}</div>${helpful(loc)}</article></main>`;
    emit({ id: "change-policy", kind: "doc", section: "updates", path: "change-policy/", title: c.policy.fm.title, lead: c.policy.fm.lead }, main, tocAside(loc, []), { md: c.policy.body });
  }

  // REFERENCE
  {
    const services = SERVICES.map((id) => ({ id, title: titleOf(id, loc) }));
    const shortName = (x) => x.title.replace(/\s+API$/i, "").replace(/^API\s+(?:de|do|da)\s+/i, "").replace(/^API\s+/i, "") || x.title;
    const current = "accounts";
    const svcLinks = services.map((x) => `<a class="svc-i" href="${href(loc, "reference/")}?s=${x.id}" data-service="${x.id}"${x.id === current ? ' aria-current="true"' : ""}>${esc(shortName(x))}</a>`).join("");
    const svcSelect = `<label class="svc-select"><span class="sr-only">${esc(t.serviceNav)}</span><select data-service-select>${services.map((x) => `<option value="${x.id}"${x.id === current ? " selected" : ""}>${esc(shortName(x))}</option>`).join("")}</select></label>`;
    const auth = TRYIT === "off"
      ? `<div class="tryit tryit-off" data-tryit="off"><a class="btn btn-quiet" href="${demoUrl}${BASE}${loc}/reference/">${esc(t.openOnDemo)}${I.ext}</a></div>`
      : `<section class="tryit" data-tryit="on" aria-label="${esc(t.authorize)}"><div class="tryit-head"><p class="tryit-state" data-state role="status"><i class="dot" aria-hidden="true"></i><span data-out>${esc(t.notSignedIn)}</span><span data-in hidden>${esc(t.signedInAs)} <b class="em" data-user></b></span></p><span class="tryit-act"><button type="button" class="btn btn-quiet" data-authorize aria-expanded="false" aria-controls="signin">${I.lock}<span data-auth-label>${esc(t.authorize)}</span></button><button type="button" class="btn btn-quiet" data-signout hidden>${esc(t.signOut)}</button></span></div><form id="signin" class="signin" data-signin hidden autocomplete="off" aria-label="${esc(t.signIn)}"><p class="signin-help">${esc(t.signInHelp)} ${esc(t.needsSession)}</p>${DEMO_HINT ? `<p class="demo-hint">${esc(t.demoHint)}: ${esc(DEMO_HINT)}</p>` : ""}<div class="signin-grid"><label class="f-email">${esc(t.email)}<input name="email" type="email" required autocomplete="off" inputmode="email"></label><label>${esc(t.password)}<input name="password" type="password" required autocomplete="off"></label><label>${esc(t.totp)}<input name="totp" inputmode="numeric" autocomplete="off" maxlength="8" placeholder="${esc(t.totpHint)}"></label></div><div class="signin-row"><button class="btn btn-solid" type="submit">${esc(t.signIn)}</button><p class="signin-err" data-err role="alert"></p></div><p class="muted tryit-note">${esc(t.demoNote)}</p></form></section>`;
    const bar = `<div class="ref-bar" data-ref-bar role="region" aria-label="${esc(t.refToolbar)}"><div class="ref-bar-in"><nav class="svc" aria-label="${esc(t.serviceNav)}"><div class="svc-list" data-svc-list>${svcLinks}</div></nav>${svcSelect}${auth}</div></div>`;
    const main = `<div id="main" tabindex="-1" class="ref" data-ref data-loc="${loc}" data-tryit="${TRYIT}" data-default-service="${current}"><section class="ref-head" aria-label="${esc(c.reference.fm.title)}"><h1>${esc(c.reference.fm.title)}</h1><p class="lead" id="ref-lead" data-lead>${esc(c.reference.fm.lead)} ${esc(c.reference.body.trim())}</p><button type="button" class="lead-toggle" data-lead-toggle aria-expanded="false" aria-controls="ref-lead" data-more="${esc(t.showMore)}" data-less="${esc(t.showLess)}">${esc(t.showMore)}</button></section>${bar}<p class="sr-only" role="status" aria-live="polite" data-svc-live></p><div id="scalar" class="scalar-host" data-versions="${esc(JSON.stringify(Object.fromEntries(SERVICES.map((s) => [s, versionOf(s)]))))}"></div></div>`;
    const i18n = { loading: "Loading", searchOps: t.searchOperations, opsLabel: t.operations, svcLoaded: t.serviceLoaded, refTitle: c.reference.fm.title, titles: Object.fromEntries(services.map((x) => [x.id, x.title])), err401: t.err401, err403: t.err403, err429: t.err429, err5xx: t.err5xx, errNet: t.errNet };
    emit({ id: "reference", kind: "doc", section: "reference", path: "reference/", title: c.reference.fm.title, lead: c.reference.fm.lead, services, service: "accounts", wide: true, noSidebar: true }, main, "", {
      extraHead: `<script id="ref-i18n" type="application/json">${JSON.stringify(i18n).replace(/</g, "\\u003c")}</script>`,
      extraBody: `<script src="${BASE}assets/scalar.js" defer></script><script src="${BASE}assets/reference.js${v["reference.js"] ? `?v=${v["reference.js"]}` : ""}" defer></script>`,
      classes: "page-ref",
      md: `${c.reference.body.trim()}\n\n${services.map((x) => `## ${x.title}\n\n[OpenAPI](${BASE}assets/openapi/${loc}/${x.id}.json)\n\n${rowsFor(x.id, loc).map((r) => `- \`${r.method} ${r.path}\`: ${r.summary}`).join("\n")}`).join("\n\n")}`,
    });
    for (const s of SERVICES) for (const r of rowsFor(s, loc)) addSearch(`${r.method} ${r.path}`, `${loc}/reference/?s=${s}#${opHash(r)}`, "operations", `${r.summary} ${titleOf(s, loc)}`);
  }

  put(`assets/search-${loc}.json`, JSON.stringify(searchEntries));
}

const HUB_DIAGRAMS = ["system-overview", "account-write-path", "checkout-outbox", "transfer-saga", "tenant-and-bank-port", "reliability-guardrails", "browser-cookie-session", "agent-guardrails"];

for (const loc of LOCALES) build(loc);

put("llms.txt", `# ${ui.en.name}\n\n> ${content.en.home.fm.lead}\n\n${LOCALES.map((loc) => `## ${loc === "pt" ? "Português" : "English"}\n\n${llms[loc].join("\n")}`).join("\n\n")}\n\n## OpenAPI\n\n${LOCALES.flatMap((loc) => SERVICES.map((s) => `- [${titleOf(s, loc)} (${loc === "pt" ? "Português" : "English"})](${BASE}assets/openapi/${loc}/${s}.json)`)).join("\n")}\n`);

// OpenAPI per locale and service
for (const loc of LOCALES) {
  for (const s of SERVICES) {
    const { spec } = specFor(s, loc);
    const out = JSON.parse(JSON.stringify(spec));
    const t = ui[loc];
    delete out.components?.securitySchemes;
    for (const p of Object.values(out.paths ?? {})) for (const op of Object.values(p)) {
      if (!op || typeof op !== "object") continue;
      if (op.security) { delete op.security; op.description = `${op.description ? `${op.description}\n\n` : ""}${loc === "pt" ? "Exige sessão (use Autorizar)." : "Requires a session (use Authorize)."}`; }
    }
    delete out.security;
    put(`assets/openapi/${loc}/${s}.json`, JSON.stringify(out));
  }
}

// diagrams for thumbnails and full size
for (const loc of LOCALES) for (const id of new Set([...HUB_DIAGRAMS, ...mdFigures])) for (const th of ["light", "dark"]) put(`assets/diagrams/${id}${loc === "pt" ? ".pt" : ""}.${th}.svg`, standaloneSvg(id, loc, th));

// root + 404
put("index.html", `<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Event Sourcing Lab</title><link rel="canonical" href="${BASE}en/"><noscript><meta http-equiv="refresh" content="0; url=${BASE}en/"></noscript><script src="${BASE}assets/theme.js"></script><script src="${BASE}assets/root.js?v=${v["root.js"]}" data-base="${BASE}"></script></head><body><p><a href="${BASE}en/">English</a> | <a href="${BASE}pt/">Português</a></p></body></html>`);
put("404.html", `<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>${esc(ui.en.notFound)} | Event Sourcing Lab</title><link rel="stylesheet" href="${BASE}assets/site.css?v=${v["site.css"]}"><script src="${BASE}assets/theme.js"></script></head><body class="nf"><main id="main" class="nf-in"><h1>${esc(ui.en.notFound)}</h1><p class="lead">${esc(ui.en.notFoundText)}</p><p><a class="btn btn-solid" href="${BASE}en/">${esc(ui.en.goHome)}</a> <a class="btn btn-quiet" href="${BASE}pt/">${esc(ui.pt.goHome)}</a></p></main></body></html>`);

// css: figure vars + shared figure style appended to site.css
const siteCss = `${readFileSync(join(SRC, "site.css"), "utf8")}\n/* figures */\n${figureCss()}\n${sharedFigureStyle()}\n`;
put("assets/site.css", siteCss);
for (const f of ["app.js", "theme.js", "reference.js", "root.js", "favicon.svg"]) put(`assets/${f}`, readFileSync(join(SRC, f)));

rmSync(OUT, { recursive: true, force: true });
for (const [p, data] of [...files.entries()].sort(([a], [b]) => a.localeCompare(b))) {
  const abs = join(OUT, p);
  mkdirSync(join(abs, ".."), { recursive: true });
  writeFileSync(abs, data);
}
const copyDir = (from, to) => { mkdirSync(join(OUT, to), { recursive: true }); cpSync(from, join(OUT, to), { recursive: true }); };
mkdirSync(join(OUT, "assets/fonts"), { recursive: true });
cpSync(join(PUBLIC, "node_modules/@fontsource-variable/geist/files/geist-latin-wght-normal.woff2"), join(OUT, "assets/fonts/geist.woff2"));
cpSync(join(PUBLIC, "node_modules/@fontsource-variable/geist-mono/files/geist-mono-latin-wght-normal.woff2"), join(OUT, "assets/fonts/geist-mono.woff2"));
mkdirSync(join(OUT, "assets/img"), { recursive: true });
for (const th of ["light", "dark"]) cpSync(join(REPO, `docs/imagens/live-console-${th}.png`), join(OUT, `assets/img/live-console-${th}.png`));
for (const loc of LOCALES) copyDir(join(REPO, CAPTURE_DIR, loc), `assets/img/console/${loc}`);
if (existsSync(join(PUBLIC, "node_modules/@scalar/api-reference/dist/browser/standalone.js"))) cpSync(join(PUBLIC, "node_modules/@scalar/api-reference/dist/browser/standalone.js"), join(OUT, "assets/scalar.js"));
console.log(`docs-public: ${files.size} files, ${pages.length} pages, base ${BASE}, try-it ${TRYIT}`);
