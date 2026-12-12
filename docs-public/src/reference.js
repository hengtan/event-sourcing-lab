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
  var svc = new URLSearchParams(location.search).get("s") || "accounts";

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
    var setState = function (profile) {
      var on = !!profile;
      outEl.hidden = on;
      inEl.hidden = !on;
      outBtn.hidden = !on;
      authBtn.hidden = on;
      if (on) { userEl.textContent = profile.email || ""; form.hidden = true; authBtn.setAttribute("aria-expanded", "false"); }
    };
    var call = function (method, body) {
      var opts = { method: method, credentials: "include", headers: { "X-Lab-Csrf": "1" } };
      if (body) { opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }
      return nativeFetch("/bff/session", opts);
    };
    call("GET").then(function (r) { return r.ok ? r.json() : null; }).then(setState).catch(function () { setState(null); });
    authBtn.addEventListener("click", function () {
      form.hidden = !form.hidden;
      authBtn.setAttribute("aria-expanded", String(!form.hidden));
      if (!form.hidden) form.elements.email.focus();
    });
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
      hideClientButton: true,
      showDeveloperTools: "never",
      telemetry: false,
      agent: { disabled: true }
    };
    if (!tryit) cfg.hideTestRequestButton = true;
    window.Scalar.createApiReference("#scalar", cfg);
  }
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", init); else init();
})();
