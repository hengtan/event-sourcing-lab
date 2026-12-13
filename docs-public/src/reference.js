(function () {
  "use strict";
  var root = document.documentElement;
  var base = root.getAttribute("data-base") || "/";
  var main = document.querySelector("[data-ref]");
  if (!main) return;
  var loc = main.getAttribute("data-loc");
  var tryit = main.getAttribute("data-tryit") === "same-origin";
  var host = document.getElementById("scalar");
  var i18n = {};
  try { i18n = JSON.parse(document.getElementById("ref-i18n").textContent); } catch (e) {}
  var links = [].slice.call(main.querySelectorAll("[data-service]"));
  var known = links.map(function (a) { return a.getAttribute("data-service"); });
  var svc = new URLSearchParams(location.search).get("s");
  if (known.indexOf(svc) < 0) svc = main.getAttribute("data-default-service") || "accounts";

  var list = main.querySelector("[data-svc-list]");
  var select = main.querySelector("[data-service-select]");
  var live = main.querySelector("[data-svc-live]");
  var baseTitle = document.title;
  var inst = null;
  var reloadTimer = 0;

  var edges = function () {
    if (!list) return;
    var max = list.scrollWidth - list.clientWidth;
    list.setAttribute("data-more-l", String(list.scrollLeft > 2));
    list.setAttribute("data-more-r", String(list.scrollLeft < max - 2));
  };
  var centerCurrent = function () {
    var cur = list && list.querySelector("[aria-current]");
    if (cur) list.scrollLeft = Math.max(0, cur.offsetLeft - (list.clientWidth - cur.offsetWidth) / 2);
    edges();
  };
  var paint = function () {
    links.forEach(function (a) {
      var on = a.getAttribute("data-service") === svc;
      if (on) a.setAttribute("aria-current", "true"); else a.removeAttribute("aria-current");
      a.tabIndex = on ? 0 : -1;
    });
    if (select) select.value = svc;
    if (i18n.titles && i18n.titles[svc]) document.title = i18n.titles[svc] + ", " + baseTitle;
    centerCurrent();
  };
  paint();
  if (list) {
    list.addEventListener("scroll", edges, { passive: true });
    window.addEventListener("resize", centerCurrent);
    if (window.ResizeObserver) new ResizeObserver(edges).observe(list);
    if (document.fonts && document.fonts.ready) document.fonts.ready.then(centerCurrent);
    list.addEventListener("keydown", function (e) {
      var i = links.indexOf(document.activeElement);
      if (i < 0) return;
      var to = e.key === "ArrowRight" ? i + 1 : e.key === "ArrowLeft" ? i - 1 : e.key === "Home" ? 0 : e.key === "End" ? links.length - 1 : -1;
      if (to < 0) return;
      e.preventDefault();
      links[Math.max(0, Math.min(links.length - 1, to))].focus();
    });
    list.addEventListener("focusout", function (e) {
      if (!list.contains(e.relatedTarget)) links.forEach(function (a) { a.tabIndex = a.getAttribute("data-service") === svc ? 0 : -1; });
    });
    list.addEventListener("focusin", function (e) {
      if (links.indexOf(e.target) < 0) return;
      links.forEach(function (a) { a.tabIndex = a === e.target ? 0 : -1; });
      if (e.target.scrollIntoView) e.target.scrollIntoView({ inline: "center", block: "nearest" });
    });
    list.addEventListener("click", function (e) {
      var a = e.target.closest && e.target.closest("[data-service]");
      if (!a || e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
      e.preventDefault();
      switchService(a.getAttribute("data-service"), true);
    });
  }
  if (select) {
    var typing = false;
    var commit = function () { clearTimeout(reloadTimer); typing = false; switchService(select.value, true); };
    select.addEventListener("keydown", function (e) {
      if (e.key === "Enter") { if (select.value !== svc) { e.preventDefault(); commit(); } }
      else if (/^(Arrow|Home|End|Page)/.test(e.key)) typing = true;
    });
    select.addEventListener("pointerdown", function () { typing = false; });
    select.addEventListener("blur", function () { if (typing && select.value !== svc) commit(); typing = false; });
    select.addEventListener("change", function () {
      clearTimeout(reloadTimer);
      if (!typing) { commit(); return; }
      reloadTimer = setTimeout(commit, 1000);
    });
  }
  window.addEventListener("popstate", function () {
    var s = new URLSearchParams(location.search).get("s");
    switchService(known.indexOf(s) < 0 ? main.getAttribute("data-default-service") || "accounts" : s, false);
  });

  function switchService(next, push) {
    if (next === svc || known.indexOf(next) < 0) return;
    svc = next;
    paint();
    var back = startOffset();
    if (back !== null) host.style.minHeight = host.offsetHeight + "px";
    if (inst) { try { inst.destroy(); } catch (e) {} inst = null; }
    host.textContent = "";
    if (back !== null) window.scrollTo({ top: back, behavior: "instant" });
    if (push) history.pushState(null, "", location.pathname + "?s=" + encodeURIComponent(svc));
    else if (location.hash) history.replaceState(null, "", location.pathname + location.search);
    init();
    announce();
  }

  function startOffset() {
    var bar = main.querySelector("[data-ref-bar]");
    var sticky = parseFloat(getComputedStyle(root).getPropertyValue("--sticky")) || 100;
    var off = sticky + (bar && getComputedStyle(bar).position === "sticky" ? bar.offsetHeight : 0);
    var top = Math.max(0, host.getBoundingClientRect().top + window.scrollY - off);
    return window.scrollY > top ? top : null;
  }

  function announce() {
    var say = function () {
      host.style.minHeight = "";
      if (live && i18n.svcLoaded && i18n.titles) live.textContent = i18n.svcLoaded.replace("{name}", i18n.titles[svc] || svc);
    };
    if (live) live.textContent = "";
    var done = false;
    var finish = function () { if (done) return; done = true; obs.disconnect(); requestAnimationFrame(say); };
    var obs = new MutationObserver(function () { if (host.querySelector(".scalar-app")) finish(); });
    obs.observe(host, { childList: true, subtree: true });
    setTimeout(finish, 2500);
  }

  var nativeFetch = window.fetch.bind(window);
  window.fetch = function (input, init) {
    try {
      var url = new URL(typeof input === "string" ? input : input.url, location.href);
      if (tryit && url.origin === location.origin && !/\/assets\//.test(url.pathname)) {
        init = init || {};
        var h = new Headers(init.headers || (typeof input !== "string" ? input.headers : undefined) || {});
        h.set("X-Lab-Csrf", "1");
        init.headers = h;
        init.credentials = "include";
      }
    } catch (e) {}
    return nativeFetch(input, init);
  };

  function message(status) {
    if (status === 401) return i18n.err401;
    if (status === 403) return i18n.err403;
    if (status === 429) return i18n.err429;
    if (status >= 500) return i18n.err5xx;
    return i18n.errNet;
  }

  var panel = main.querySelector("[data-tryit=on]");
  if (panel) {
    var form = panel.querySelector("[data-signin]");
    var err = panel.querySelector("[data-err]");
    var outEl = panel.querySelector("[data-out]");
    var inEl = panel.querySelector("[data-in]");
    var userEl = panel.querySelector("[data-user]");
    var authBtn = panel.querySelector("[data-authorize]");
    var outBtn = panel.querySelector("[data-signout]");
    var focusIn = function () { return panel.contains(document.activeElement); };
    var setState = function (profile) {
      var on = !!profile;
      var had = focusIn();
      outEl.hidden = on;
      inEl.hidden = !on;
      outBtn.hidden = !on;
      authBtn.hidden = on;
      panel.classList.toggle("is-in", on);
      if (on) {
        var email = profile.email || "";
        userEl.textContent = email;
        inEl.title = email;
        form.hidden = true;
        authBtn.setAttribute("aria-expanded", "false");
      } else {
        inEl.removeAttribute("title");
      }
      if (had) (on ? outBtn : authBtn).focus();
    };
    var call = function (method, body) {
      var opts = { method: method, credentials: "include", headers: { "X-Lab-Csrf": "1" } };
      if (body) { opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }
      return nativeFetch("/bff/session", opts);
    };
    call("GET").then(function (r) { return r.ok ? r.json() : null; }).then(setState).catch(function () { setState(null); });
    var closeForm = function (refocus) {
      if (form.hidden) return;
      form.hidden = true;
      authBtn.setAttribute("aria-expanded", "false");
      if (refocus) authBtn.focus();
    };
    authBtn.addEventListener("click", function () {
      form.hidden = !form.hidden;
      authBtn.setAttribute("aria-expanded", String(!form.hidden));
      if (!form.hidden) form.elements.email.focus();
    });
    panel.addEventListener("focusout", function (e) { if (!form.hidden && e.relatedTarget && !panel.contains(e.relatedTarget)) closeForm(false); });
    document.addEventListener("keydown", function (e) { if (e.key === "Escape" && !form.hidden && !document.querySelector("dialog[open]")) closeForm(true); });
    document.addEventListener("click", function (e) { if (!form.hidden && !panel.contains(e.target)) closeForm(false); });
    form.addEventListener("submit", function (e) {
      e.preventDefault();
      err.textContent = "";
      var f = form.elements;
      var body = { email: f.email.value, password: f.password.value };
      if (f.totp.value) body.totpCode = f.totp.value;
      call("POST", body).then(function (r) {
        if (!r.ok) { err.textContent = message(r.status); return null; }
        return r.json();
      }).then(function (p) { f.password.value = ""; f.totp.value = ""; if (p) { f.email.value = ""; setState(p); } }).catch(function () { err.textContent = i18n.errNet; });
    });
    outBtn.addEventListener("click", function () { call("DELETE").then(function () { setState(null); }); });
  }

  function init() {
    if (!window.Scalar) return;
    var cfg = {
      url: base + "assets/openapi/" + loc + "/" + svc + ".json",
      layout: "modern",
      theme: "none",
      withDefaultFonts: false,
      hideDarkModeToggle: true,
      forceDarkModeState: root.getAttribute("data-theme") === "dark" ? "dark" : "light",
      persistAuth: false,
      hideDownloadButton: true,
      defaultOpenAllTags: true,
      showSidebar: true,
      searchHotKey: "o",
      hideClientButton: true,
      showDeveloperTools: "never",
      telemetry: false,
      agent: { disabled: true }
    };
    if (!tryit) cfg.hideTestRequestButton = true;
    inst = window.Scalar.createApiReference("#scalar", cfg);
    relabelSearch();
  }

  var leadBtn = main.querySelector("[data-lead-toggle]");
  var leadEl = main.querySelector("[data-lead]");
  if (leadBtn && leadEl) leadBtn.addEventListener("click", function () {
    var open = leadEl.classList.toggle("is-open");
    leadBtn.setAttribute("aria-expanded", String(open));
    leadBtn.textContent = leadBtn.getAttribute(open ? "data-less" : "data-more");
  });

  var relabelOn = false;
  function relabelSearch() {
    var label = i18n.searchOps;
    if (!label || relabelOn) return;
    relabelOn = true;
    var apply = function () {
      [].forEach.call(host.querySelectorAll(".scalar-sidebar-search-shortcut"), function (kbd) {
        var btn = kbd.closest("button");
        if (!btn) return;
        var text = btn.querySelector("span.flex-1");
        if (text && text.textContent !== label) text.textContent = label;
        if (btn.getAttribute("aria-label") === label) btn.removeAttribute("aria-label");
      });
      [].forEach.call(host.querySelectorAll("h1"), function (h) {
        if (h.getAttribute("role") !== "heading") { h.setAttribute("role", "heading"); h.setAttribute("aria-level", "2"); }
      });
      var head = host.querySelector(".scalar-app header");
      if (head && head.getAttribute("role") !== "none") head.setAttribute("role", "none");
      var slot = head && head.querySelector("span.flex-1");
      if (slot && i18n.opsLabel) {
        if (slot.textContent !== i18n.opsLabel) slot.textContent = i18n.opsLabel;
        if (slot.getAttribute("aria-hidden") !== "true") slot.setAttribute("aria-hidden", "true");
        if (!head.hasAttribute("data-ops")) {
          head.setAttribute("data-ops", "");
          head.addEventListener("click", function (e) { var b = head.querySelector("button"); if (b && (e.target === head || e.target === slot)) b.click(); });
        }
      }
      [].forEach.call(host.querySelectorAll("[class*=search] input, input[type=search]"), function (inp) {
        if (/^search/i.test(inp.placeholder) && inp.placeholder !== label) inp.placeholder = label;
      });
    };
    new MutationObserver(apply).observe(host, { childList: true, subtree: true });
    apply();
  }
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", init); else init();
})();
