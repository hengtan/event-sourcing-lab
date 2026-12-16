(function () {
  "use strict";
  var root = document.documentElement;
  var base = root.getAttribute("data-base") || "/";
  var loc = root.getAttribute("data-loc") || "en";
  var $ = function (s, r) { return (r || document).querySelector(s); };
  var $$ = function (s, r) { return Array.prototype.slice.call((r || document).querySelectorAll(s)); };
  var mac = /Mac|iPhone|iPad/.test(navigator.platform || navigator.userAgent || "");
  $$("[data-kbd]").forEach(function (k) { k.textContent = mac ? "⌘ K" : "Ctrl K"; });

  var themeBtn = $("[data-theme-toggle]");
  if (themeBtn) themeBtn.addEventListener("click", function () {
    var next = root.getAttribute("data-theme") === "dark" ? "light" : "dark";
    root.setAttribute("data-theme", next);
    try { localStorage.setItem("ls_docs_theme", next); } catch (e) {}
  });
  $$("[data-lang]").forEach(function (a) {
    a.addEventListener("click", function () { try { localStorage.setItem("ls_docs_lang", a.getAttribute("data-lang")); } catch (e) {} });
  });
  try { localStorage.setItem("ls_docs_lang", loc); } catch (e) {}

  var scrim = $("[data-scrim]");
  var burger = $("[data-drawer]");
  function drawer(open) {
    document.body.classList.toggle("drawer-open", open);
    if (scrim) scrim.hidden = !open;
    if (burger) burger.setAttribute("aria-expanded", String(open));
  }
  if (burger) burger.addEventListener("click", function () { drawer(!document.body.classList.contains("drawer-open")); });
  if (scrim) scrim.addEventListener("click", function () { drawer(false); });
  $$("#sidebar a").forEach(function (a) { a.addEventListener("click", function () { drawer(false); }); });

  document.addEventListener("click", function (e) {
    var b = e.target.closest && e.target.closest("[data-copy]");
    if (b) {
      var code = b.parentNode.querySelector("code");
      var text = code ? code.textContent : "";
      var done = function () { b.classList.add("is-done"); setTimeout(function () { b.classList.remove("is-done"); }, 1400); };
      if (navigator.clipboard) navigator.clipboard.writeText(text).then(done, function () {});
    }
    var fl = e.target.closest && e.target.closest("[data-fig-link]");
    if (fl) {
      var fg = fl.closest(".figure");
      var url = location.origin + location.pathname + "#" + fg.id;
      if (navigator.clipboard) navigator.clipboard.writeText(url).then(function () { fl.classList.add("is-done"); setTimeout(function () { fl.classList.remove("is-done"); }, 1400); }, function () {});
    }
    var cp = e.target.closest && e.target.closest("[data-copy-page]");
    if (cp) copyPage(cp);
    var fo = e.target.closest && e.target.closest("[data-fig-open]");
    if (fo) openFigure(fo.closest(".figure"));
    var sc = e.target.closest && e.target.closest("[data-scroll]");
    if (sc) { var row = $("[data-row]"); row.scrollBy({ left: Number(sc.getAttribute("data-scroll")) * Math.min(row.clientWidth * 0.8, 640), behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth" }); }
    var y = e.target.closest && e.target.closest("[data-helpful] [data-yes], [data-helpful] [data-no]");
    if (y) { var h = y.closest("[data-helpful]"); $$("button", h).forEach(function (x) { x.hidden = true; }); $(".helpful-thanks", h).hidden = false; }
  });

  var more = $("[data-page-more]");
  if (more) {
    document.addEventListener("click", function (e) { if (more.open && !more.contains(e.target)) more.open = false; });
    more.addEventListener("keydown", function (e) { if (e.key === "Escape" && more.open) { more.open = false; $("summary", more).focus(); } });
  }

  function copyPage(btn) {
    var label = $("[data-copy-label]", btn);
    var status = $("[data-copy-status]", btn.parentNode);
    var idle = label.getAttribute("data-idle") || label.textContent;
    label.setAttribute("data-idle", idle);
    var show = function (state, text) {
      btn.classList.remove("is-done", "is-failed");
      btn.classList.add(state);
      label.textContent = text;
      if (status) status.textContent = text;
      clearTimeout(btn._t);
      btn._t = setTimeout(function () { btn.classList.remove(state); label.textContent = idle; if (status) status.textContent = ""; }, state === "is-done" ? 1600 : 4000);
    };
    var markdown = function () {
      return fetch(btn.getAttribute("data-copy-page")).then(function (r) {
        if (!r.ok) throw new Error(String(r.status));
        return r.text();
      });
    };
    var copied;
    try {
      if (!navigator.clipboard || !window.fetch) throw new Error("clipboard");
      copied = window.ClipboardItem && navigator.clipboard.write
        ? navigator.clipboard.write([new ClipboardItem({ "text/plain": markdown().then(function (md) { return new Blob([md], { type: "text/plain" }); }) })])
        : markdown().then(function (md) { return navigator.clipboard.writeText(md); });
    } catch (err) {
      copied = Promise.reject(err);
    }
    copied.then(function () { show("is-done", btn.getAttribute("data-done")); }, function () { show("is-failed", btn.getAttribute("data-failed")); });
  }

  function openFigure(fig) {
    var d = document.createElement("dialog");
    d.className = "fig-dialog";
    var title = $(".figure-cap", fig).textContent;
    d.setAttribute("aria-label", title);
    d.innerHTML = '<div class="fd-bar"><span></span><button class="icon-btn" type="button" aria-label="Close">×</button></div><div class="fd-body"></div>';
    $(".fd-bar span", d).textContent = title;
    $(".fd-body", d).appendChild($(".fig", fig).cloneNode(true));
    $(".fd-body .fig", d).style.minWidth = "1100px";
    document.body.appendChild(d);
    d.querySelector("button").addEventListener("click", function () { d.close(); });
    d.addEventListener("close", function () { d.remove(); });
    d.addEventListener("click", function (ev) { if (ev.target === d) d.close(); });
    d.showModal();
  }

  var tabs = $("[data-tabs]");
  if (tabs) {
    var ts = $$("[role=tab]", tabs);
    var sel = function (t) {
      ts.forEach(function (x) { var on = x === t; x.setAttribute("aria-selected", String(on)); x.tabIndex = on ? 0 : -1; $("#" + x.getAttribute("aria-controls")).hidden = !on; });
    };
    ts.forEach(function (t, i) {
      t.addEventListener("click", function () { sel(t); });
      t.addEventListener("keydown", function (e) {
        if (e.key === "ArrowRight" || e.key === "ArrowLeft") { var n = ts[(i + (e.key === "ArrowRight" ? 1 : ts.length - 1)) % ts.length]; sel(n); n.focus(); e.preventDefault(); }
      });
    });
    if (location.hash === "#planned") sel(ts[1]);
  }

  var meter = $("[data-meter]");
  var tocLinks = $$(".toc li a");
  var targets = tocLinks.map(function (a) { return document.getElementById(a.getAttribute("href").slice(1)); }).filter(Boolean);
  var ticking = false;
  function onScroll() {
    ticking = false;
    var doc = $("main article") || $("main");
    if (meter && doc) {
      var r = doc.getBoundingClientRect();
      var total = r.height - window.innerHeight * 0.6;
      var pct = total <= 0 ? 100 : Math.max(0, Math.min(100, Math.round((-r.top + 80) / total * 100)));
      $("[data-read]", meter).textContent = pct;
      $("[data-bar]", meter).style.width = pct + "%";
    }
    if (targets.length) {
      var cur = targets[0];
      targets.forEach(function (t) { if (t.getBoundingClientRect().top < 160) cur = t; });
      tocLinks.forEach(function (a) { a.classList.toggle("is-active", a.getAttribute("href") === "#" + cur.id); });
    }
  }
  window.addEventListener("scroll", function () { if (!ticking) { ticking = true; requestAnimationFrame(onScroll); } }, { passive: true });
  onScroll();

  var stepNum = $("main[data-step]");
  function go(delta) {
    var cur = $(".rail-steps a.is-cur");
    if (!cur) return;
    var links = $$(".rail-steps a");
    var i = links.indexOf(cur) + delta;
    if (i >= 0 && i < links.length) location.href = links[i].getAttribute("href");
  }
  document.addEventListener("keydown", function (e) {
    var tag = (e.target.tagName || "").toLowerCase();
    var typing = tag === "input" || tag === "textarea" || tag === "select" || e.target.isContentEditable;
    if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === "k") { e.preventDefault(); openSearch(); return; }
    if (e.key === "/" && !typing) { e.preventDefault(); openSearch(); return; }
    if (typing || e.altKey || e.ctrlKey || e.metaKey || $("dialog[open]")) return;
    if (!stepNum) return;
    if (e.key === "ArrowRight" || e.key.toLowerCase() === "j") { go(1); e.preventDefault(); }
    else if (e.key === "ArrowLeft" || e.key.toLowerCase() === "k") { go(-1); e.preventDefault(); }
  });

  var dlg = $("#search");
  var input = $("#search-input");
  var list = $("#search-list");
  var index = null;
  var ui = { guides: "", operations: "", decisions: "", failures: "", recommended: "", empty: "" };
  var UI = {
    en: { guides: "Guides", operations: "Operations", decisions: "Decisions", failures: "Failures", recommended: "Recommended", empty: "No results. Try a service name, an endpoint or a term like saga." },
    pt: { guides: "Guias", operations: "Operações", decisions: "Decisões", failures: "Falhas", recommended: "Recomendados", empty: "Nada encontrado. Tente o nome de um serviço, um endpoint ou um termo como saga." }
  }[loc];
  var REC = {
    en: [["Start the tour", "tour/1-what-this-is/"], ["API reference", "reference/"], ["Scope and limits", "tour/9-scope-and-limits/"]],
    pt: [["Comece o tour", "tour/1-what-this-is/"], ["Referência da API", "reference/"], ["Escopo e limites", "tour/9-scope-and-limits/"]]
  }[loc];
  var items = [];
  var active = 0;
  function norm(s) { return s.toLowerCase().normalize("NFD").replace(/[̀-ͯ]/g, ""); }
  function render(q) {
    var res = [];
    var html = "";
    if (!q) {
      html += '<div class="s-group">' + UI.recommended + "</div>";
      REC.forEach(function (r) { res.push({ t: r[0], u: loc + "/" + r[1], x: "" }); });
    } else if (index) {
      var terms = norm(q).split(/\s+/).filter(Boolean);
      var scored = [];
      index.forEach(function (e) {
        var hay = norm(e.t + " " + e.x);
        var title = norm(e.t);
        var s = 0;
        for (var i = 0; i < terms.length; i++) { if (hay.indexOf(terms[i]) === -1) { s = -1; break; } s += title.indexOf(terms[i]) !== -1 ? 3 : 1; }
        if (s > 0) scored.push({ e: e, s: s });
      });
      scored.sort(function (a, b) { return b.s - a.s; });
      var groups = ["guides", "decisions", "failures", "operations"];
      groups.forEach(function (g) {
        var part = scored.filter(function (x) { return x.e.g === g; }).slice(0, 6);
        if (!part.length) return;
        html += '<div class="s-group">' + UI[g] + "</div>";
        part.forEach(function (x) { res.push(x.e); });
      });
      if (!res.length) { list.innerHTML = '<p class="s-empty">' + UI.empty + "</p>"; items = []; return; }
    }
    items = res;
    active = 0;
    var out = "";
    var lastG = null;
    var n = 0;
    if (!q) {
      out = '<div class="s-group">' + UI.recommended + "</div>";
      res.forEach(function (r, i) { out += row(r, i); });
    } else {
      ["guides", "decisions", "failures", "operations"].forEach(function (g) {
        var part = res.filter(function (r) { return r.g === g; });
        if (!part.length) return;
        out += '<div class="s-group">' + UI[g] + "</div>";
        part.forEach(function (r) { out += row(r, res.indexOf(r)); });
      });
    }
    list.innerHTML = out;
    mark();
  }
  function esc(s) { return String(s).replace(/[&<>"]/g, function (c) { return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]; }); }
  function row(r, i) { return '<a class="s-item" role="option" id="s-' + i + '" data-i="' + i + '" href="' + base + r.u + '"><span>' + esc(r.t) + "</span>" + (r.x ? "<small>" + esc(r.x) + "</small>" : "") + "</a>"; }
  function mark() {
    $$(".s-item", list).forEach(function (el, i) { el.setAttribute("aria-selected", String(i === active)); });
    var el = $$(".s-item", list)[active];
    if (el) { el.scrollIntoView({ block: "nearest" }); input.setAttribute("aria-activedescendant", el.id); }
  }
  function openSearch() {
    if (!dlg) return;
    if (!dlg.open) dlg.showModal();
    input.value = "";
    render("");
    input.focus();
    if (!index) fetch(base + "assets/search-" + loc + ".json").then(function (r) { return r.json(); }).then(function (j) { index = j; if (input.value) render(input.value); }).catch(function () {});
  }
  $$("[data-search]").forEach(function (b) { b.addEventListener("click", openSearch); });
  if (dlg) {
    input.addEventListener("input", function () { render(input.value.trim()); });
    input.addEventListener("keydown", function (e) {
      if (e.key === "Escape") { dlg.close(); e.preventDefault(); }
      else if (e.key === "ArrowDown") { active = Math.min(items.length - 1, active + 1); mark(); e.preventDefault(); }
      else if (e.key === "ArrowUp") { active = Math.max(0, active - 1); mark(); e.preventDefault(); }
      else if (e.key === "Enter") { var el = $$(".s-item", list)[active]; if (el) { location.href = el.getAttribute("href"); } e.preventDefault(); }
    });
    dlg.addEventListener("click", function (e) { if (e.target === dlg) dlg.close(); });
    list.addEventListener("mousemove", function (e) { var a = e.target.closest(".s-item"); if (a) { active = Number(a.getAttribute("data-i")); mark(); } });
  }
})();
