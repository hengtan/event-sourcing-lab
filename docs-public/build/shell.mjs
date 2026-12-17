import { esc, repoUrl, demoUrl } from "./lib/util.mjs";
import { icon } from "./lib/icons.mjs";
import { AREAS, AREA_SECTIONS, LOCALES, PHASES, ui } from "./lib/ui.mjs";

const svg = (path, cls = "ic") => `<svg class="${cls}" viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false">${path}</svg>`;
export const I = {
  search: svg('<circle cx="11" cy="11" r="6.5"/><path d="m20 20-3.6-3.6"/>'),
  sun: svg('<circle cx="12" cy="12" r="4"/><path d="M12 3v2M12 19v2M3 12h2M19 12h2M5.6 5.6 7 7M17 17l1.4 1.4M5.6 18.4 7 17M17 7l1.4-1.4"/>'),
  moon: svg('<path d="M20 14.5A8 8 0 0 1 9.5 4 8 8 0 1 0 20 14.5Z"/>'),
  menu: svg('<path d="M4 7h16M4 12h16M4 17h16"/>'),
  close: svg('<path d="m6 6 12 12M18 6 6 18"/>'),
  chevron: svg('<path d="m6 9 6 6 6-6"/>'),
  right: svg('<path d="m9 6 6 6-6 6"/>'),
  left: svg('<path d="m15 6-6 6 6 6"/>'),
  ext: svg('<path d="M14 5h5v5M19 5l-8 8M18 14v4a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h4"/>'),
  expand: svg('<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>'),
  link: svg('<path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3A4 4 0 0 0 11 18.7l1-1"/>'),
  panel: svg('<rect x="3" y="4" width="18" height="16" rx="3"/><path d="M9 4v16"/>'),
  lock: svg('<rect x="5" y="11" width="14" height="9" rx="2.5"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>'),
  globe: svg('<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c3 3 3 15 0 18M12 3c-3 3-3 15 0 18"/>'),
};

export const COPY_ICON = `<span class="copy-ic" aria-hidden="true">${svg('<rect x="9" y="9" width="11" height="11" rx="2.5"/><path d="M5 15V6.5A2.5 2.5 0 0 1 7.5 4H15"/>', "ic ic-copy")}${svg('<path d="m5 12.5 4.5 4.5L19 7.5"/>', "ic ic-done")}</span>`;

export const mark = `<svg class="mark" viewBox="0 0 28 28" width="24" height="24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true" focusable="false"><path d="M3 14h22" stroke-linecap="round"/><circle cx="6" cy="14" r="2.6" fill="var(--bg)"/><circle cx="12" cy="14" r="2.6" fill="var(--bg)"/><circle cx="18" cy="14" r="2.6" fill="var(--bg)"/><circle cx="24" cy="14" r="2.8" fill="currentColor" stroke="none"/></svg>`;

export function makeShell({ base, tryit, demoHint, v = {} }) {
  const q = (n) => (v[n] ? `?v=${v[n]}` : "");
  const href = (loc, p = "") => `${base}${loc}/${p}`;
  const other = (loc) => (loc === "en" ? "pt" : "en");

  function topbar(loc, page) {
    const t = ui[loc];
    const docsMenu = [
      ["requirements/", t.tabs.requirements],
      ["failures/", t.failures],
      ["walkthrough/", t.walkthrough],
      ["delivery/", t.delivery],
      ["tour/", t.tabs.overview],
      ["architecture/", t.tabs.architecture],
      ["decisions/", t.tabs.decisions],
      [`tour/9-scope-and-limits/`, t.tabs.limits],
      ["updates/", t.tabs.updates],
    ].map(([p, l]) => `<a href="${href(loc, p)}">${esc(l)}</a>`).join("");
    return `<header class="top" role="banner"><div class="top-in">
<button class="icon-btn burger" type="button" data-drawer aria-label="${esc(t.menu)}" aria-expanded="false">${I.menu}</button>
<a class="brand" href="${href(loc)}">${mark}<span class="brand-name">${esc(t.name)}</span><span class="brand-tag">${esc(t.tag)}</span></a>
<button class="search-btn" type="button" data-search aria-haspopup="dialog">${I.search}<span class="search-label">${esc(t.search)}</span><kbd class="kbd" data-kbd aria-hidden="true">Ctrl K</kbd></button>
<nav class="top-nav" aria-label="${esc(t.primaryNav)}">
<details class="menu"><summary>${esc(t.docs)}${I.chevron}</summary><div class="menu-pop">${docsMenu}</div></details>
<a href="${href(loc, "reference/")}"${page.section === "reference" ? ' aria-current="page"' : ""}>${esc(t.apiReference)}</a>
<a href="${repoUrl}" rel="noopener" target="_blank">${esc(t.source)}${I.ext}</a>
<a class="btn btn-solid top-demo" href="${demoUrl}" rel="noopener" target="_blank"><span class="demo-long">${esc(t.demo)}</span><span class="demo-short" aria-hidden="true">${esc(t.demoShort)}</span></a>
</nav>
<button class="icon-btn" type="button" data-theme-toggle aria-label="${esc(t.theme)}"><span class="only-light">${I.moon}</span><span class="only-dark">${I.sun}</span></button>
<a class="lang" href="${href(other(loc), page.path)}" hreflang="${other(loc) === "pt" ? "pt-BR" : "en"}" lang="${other(loc) === "pt" ? "pt-BR" : "en"}" data-lang="${other(loc)}" aria-label="${esc(t.languageShort)}: ${esc(t.languageLabel)}">${esc(t.languageShort)}</a>
</div></header>`;
  }

  function tabbar(loc, page) {
    const t = ui[loc];
    const tabs = [
      ["requirements", "requirements/"],
      ["overview", "tour/"],
      ["architecture", "architecture/"],
      ["decisions", "decisions/"],
      ["reference", "reference/"],
      ["limits", "tour/9-scope-and-limits/"],
    ];
    const cur = page.section;
    const li = tabs.map(([id, p]) => `<a href="${href(loc, p)}"${cur === id ? ' aria-current="page"' : ""}>${esc(t.tabs[id])}</a>`).join("");
    return `<nav class="tabs" aria-label="${esc(t.sectionNav)}"><div class="tabs-in"><div class="tabs-l">${li}</div><a class="tabs-r" href="${href(loc, "updates/")}"${cur === "updates" ? ' aria-current="page"' : ""}>${esc(t.tabs.updates)}</a></div></nav>`;
  }

  const sbLink = (h, label, cur, extra = "") => `<a class="sb-link${cur ? " is-cur" : ""}" href="${h}"${cur ? ' aria-current="page"' : ""}${extra}>${esc(label)}</a>`;

  function sidebar(loc, page, c) {
    const t = ui[loc];
    let body = "";
    if (["requirements", "overview", "limits", "tour"].includes(page.section)) {
      body += `<div class="sb-group"><p class="sb-label">${esc(t.gettingStarted)}</p>${sbLink(href(loc, "requirements/"), t.tabs.requirements, page.id === "requirements")}${sbLink(href(loc, "failures/"), t.failures, page.id === "failures")}${sbLink(href(loc, "walkthrough/"), t.walkthrough, page.id === "walkthrough")}${sbLink(href(loc, "delivery/"), t.delivery, page.id === "delivery")}${sbLink(href(loc, "tour/"), t.overview, page.id === "overview")}</div>`;
      for (const ph of PHASES) {
        const items = ph.steps.map((n) => {
          const s = c.steps.find((x) => x.n === n);
          return sbLink(href(loc, `tour/${n}-${s.slug}/`), `${n}. ${s.fm.short}`, page.id === `tour-${n}`);
        }).join("");
        body += `<div class="sb-group"><p class="sb-label">${esc(t.phase)} ${ph.id}: ${esc(t.phases[ph.id])}</p>${items}</div>`;
      }
    } else if (page.section === "architecture") {
      body += `<div class="sb-group"><p class="sb-label">${esc(t.tabs.architecture)}</p>${sbLink(href(loc, "architecture/"), t.overview, page.id === "architecture")}</div>`;
      const mods = c.areas.map((a) => {
        const open = page.area === a.area.id;
        const subs = AREA_SECTIONS.map((sid, i) => {
          const p = i === 0 ? `architecture/${a.area.id}/` : `architecture/${a.area.id}/${sid}/`;
          return `<a class="sb-sub${page.id === `area-${a.area.id}-${sid}` ? " is-cur" : ""}" href="${href(loc, p)}"${page.id === `area-${a.area.id}-${sid}` ? ' aria-current="page"' : ""}>${esc(t.areaSections[sid])}</a>`;
        }).join("");
        return `<details class="sb-mod"${open ? " open" : ""}><summary>${icon(a.area.icon, "ic sb-ic")}<span>${esc(a.fm.title)}</span>${I.chevron}</summary><div class="sb-subs">${subs}</div></details>`;
      }).join("");
      body += `<div class="sb-group"><p class="sb-label">${esc(t.modules)}</p>${mods}</div>`;
    } else if (page.section === "decisions") {
      body += `<div class="sb-group"><p class="sb-label">${esc(t.decisionsGroup)}</p>${sbLink(href(loc, "decisions/"), t.decisionsIndex, true)}${c.decisions.items.map((d) => `<a class="sb-link sb-anchor" href="${href(loc, "decisions/")}#${d.slug}">${esc(d.title)}</a>`).join("")}</div>`;
    } else if (page.section === "updates") {
      body += `<div class="sb-group">${sbLink(href(loc, "change-policy/"), t.changePolicy, page.id === "change-policy")}</div>`;
      const areas = [{ id: "platform", name: t.platform }, ...c.areas.map((a) => ({ id: a.area.id, name: a.fm.title }))];
      body += `<div class="sb-group"><p class="sb-label">${esc(t.updatesByArea)}</p>${sbLink(href(loc, "updates/"), t.allAreas, page.id === "updates")}${areas.map((a) => sbLink(href(loc, `updates/${a.id}/`), a.name, page.id === `updates-${a.id}`)).join("")}</div>`;
    } else if (page.section === "reference") {
      body += `<div class="sb-group"><p class="sb-label">${esc(t.tabs.reference)}</p>${page.services.map((s) => sbLink(`${href(loc, "reference/")}?s=${s.id}`, s.title, s.id === page.service, ` data-service="${s.id}"`)).join("")}</div>`;
    }
    return `<aside class="sidebar" id="sidebar" aria-label="${esc(t.sidebarNav)}"><div class="sb-scroll">${body}</div><div class="sb-foot"><a class="sb-link" href="${repoUrl}" rel="noopener" target="_blank">${I.ext}<span>${esc(t.sourceOnGithub)}</span></a><a class="sb-link" href="${demoUrl}" rel="noopener" target="_blank">${I.ext}<span>${esc(t.demo)}</span></a></div></aside>`;
  }

  function footer(loc) {
    const t = ui[loc];
    return `<footer class="foot"><div class="foot-in"><p>${esc(t.footer)} <a href="https://mocktstudio.com" rel="noopener" target="_blank">MocktStudio</a></p><p class="muted">${esc(t.footerNote)}</p></div></footer>`;
  }

  function searchDialog(loc) {
    const t = ui[loc];
    return `<dialog class="search" id="search" aria-label="${esc(t.search)}"><form method="dialog" class="search-in"><div class="search-bar">${I.search}<input id="search-input" type="search" autocomplete="off" spellcheck="false" placeholder="${esc(t.searchPlaceholder)}" aria-label="${esc(t.search)}" role="combobox" aria-expanded="true" aria-controls="search-list"><button class="icon-btn" value="close" aria-label="${esc(t.searchClose)}">${I.close}</button></div><div id="search-list" class="search-list" role="listbox" aria-label="${esc(t.search)}"></div><p class="search-foot">${esc(t.searchHint)}</p></form></dialog>`;
  }

  function document({ loc, page, main, aside = "", extraHead = "", extraBody = "", classes = "", c }) {
    const t = ui[loc];
    const home = page.kind === "home";
    const docsLayout = !home;
    const title = home ? `${t.name}` : `${page.title} | ${t.name}`;
    const alt = other(loc);
    return `<!doctype html>
<html lang="${loc === "pt" ? "pt-BR" : "en"}" data-page="${home ? "home" : "docs"}" data-base="${base}" data-loc="${loc}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${esc(title)}</title>
<meta name="description" content="${esc(page.description || page.lead || "")}">
<meta name="color-scheme" content="light dark">
<link rel="alternate" hreflang="${alt === "pt" ? "pt-BR" : "en"}" href="${href(alt, page.path)}">
<link rel="icon" href="${base}assets/favicon.svg" type="image/svg+xml">
<link rel="preload" href="${base}assets/fonts/geist.woff2" as="font" type="font/woff2" crossorigin>
<link rel="stylesheet" href="${base}assets/site.css${q("site.css")}">
<script src="${base}assets/theme.js${q("theme.js")}"></script>
${extraHead}
</head>
<body class="${classes}">
<a class="skip" href="#main">${esc(t.skip)}</a>
${topbar(loc, page)}
${docsLayout ? tabbar(loc, page) : ""}
${docsLayout ? `<div class="shell${page.wide ? " shell-wide" : ""}${page.noSidebar ? " shell-solo" : ""}">${page.noSidebar ? "" : sidebar(loc, page, c)}<div class="shell-main">${main}</div>${aside}</div>` : main}
${footer(loc)}
${searchDialog(loc)}
<div class="scrim" data-scrim hidden></div>
<script src="${base}assets/app.js${q("app.js")}" defer></script>
${extraBody}
</body>
</html>`;
  }

  return { href, other, topbar, tabbar, sidebar, footer, document };
}
