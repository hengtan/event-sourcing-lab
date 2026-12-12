(function () {
  var base = document.currentScript.getAttribute("data-base") || "/docs/";
  var l = "en";
  try {
    var s = localStorage.getItem("ls_docs_lang");
    if (s === "pt" || s === "en") l = s;
    else if (/^pt/i.test(navigator.language || "")) l = "pt";
  } catch (e) {}
  location.replace(base + l + "/" + location.search + location.hash);
})();
