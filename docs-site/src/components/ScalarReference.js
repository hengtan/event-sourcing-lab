import React, { useEffect, useRef, useState } from "react";
import { useColorMode } from "@docusaurus/theme-common";
import useBaseUrl from "@docusaurus/useBaseUrl";
import useDocusaurusContext from "@docusaurus/useDocusaurusContext";

function loadScript(src) {
  return new Promise((resolve, reject) => {
    if (window.Scalar) return resolve();
    const existing = document.querySelector("script[data-scalar]");
    if (existing) {
      existing.addEventListener("load", resolve);
      existing.addEventListener("error", reject);
      return;
    }
    const script = document.createElement("script");
    script.src = src;
    script.dataset.scalar = "true";
    script.onload = resolve;
    script.onerror = reject;
    document.head.appendChild(script);
  });
}

export default function ScalarReference() {
  const { i18n } = useDocusaurusContext();
  const { colorMode } = useColorMode();
  const script = useBaseUrl("vendor/scalar/standalone.js");
  const index = useBaseUrl("openapi/index.json");
  const host = useRef(null);
  const app = useRef(null);
  const [failed, setFailed] = useState(false);
  const locale = i18n.currentLocale;

  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        const [list] = await Promise.all([fetch(index).then((r) => r.json()), loadScript(script)]);
        if (cancelled || !host.current) return;
        const base = index.replace(/openapi\/index\.json$/, "");
        const sources = list[locale].map((s) => ({ title: s.title, slug: s.slug, url: `${base}${s.url}` }));
        app.current?.destroy?.();
        host.current.innerHTML = "";
        app.current = window.Scalar.createApiReference(host.current, {
          sources,
          theme: "none",
          withDefaultFonts: false,
          hideDarkModeToggle: true,
          forceDarkModeState: colorMode,
          layout: "modern",
          persistAuth: false,
          telemetry: false,
          showDeveloperTools: "never",
          agent: { disabled: true },
          mcp: { disabled: true },
          proxyUrl: "",
        });
      } catch (e) {
        setFailed(true);
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [locale, colorMode, script, index]);

  if (failed) return <p role="alert">{locale === "en" ? "The API reference could not be loaded." : "Não foi possível carregar a referência da API."}</p>;
  return <div ref={host} className="lab-scalar" data-testid="scalar-host" />;
}
