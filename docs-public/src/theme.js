(function () {
  var d = document.documentElement;
  var t = null;
  try { t = localStorage.getItem("ls_docs_theme"); } catch (e) {}
  if (t !== "light" && t !== "dark") t = d.getAttribute("data-page") === "home" ? "dark" : "light";
  d.setAttribute("data-theme", t);
})();
