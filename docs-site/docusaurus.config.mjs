import { readFileSync } from "node:fs";

const manifest = JSON.parse(readFileSync(new URL("./content/manifest.json", import.meta.url), "utf8"));
const baseUrl = process.env.DOCS_BASE_URL ?? "/docs/";
const url = process.env.DOCS_URL ?? "https://lab.mocktstudio.com";

export default {
  title: "Event Sourcing Lab",
  tagline: "Docs",
  favicon: "img/favicon.svg",
  url,
  baseUrl,
  trailingSlash: false,
  onBrokenLinks: "throw",
  onBrokenAnchors: "throw",
  onDuplicateRoutes: "throw",
  markdown: {
    format: "detect",
    mermaid: false,
    hooks: { onBrokenMarkdownLinks: "throw", onBrokenMarkdownImages: "throw" },
  },
  themes: [],
  i18n: {
    defaultLocale: "pt-BR",
    locales: manifest.locales,
    localeConfigs: {
      "pt-BR": { label: "Português", htmlLang: "pt-BR" },
      en: { label: "English", htmlLang: "en" },
    },
  },
  presets: [
    [
      "classic",
      {
        docs: {
          path: ".generated/docs",
          routeBasePath: "/",
          sidebarPath: "./sidebars.mjs",
          breadcrumbs: false,
        },
        blog: false,
        theme: { customCss: "./src/css/custom.css" },
      },
    ],
  ],
  themeConfig: {
    colorMode: { defaultMode: "light", respectPrefersColorScheme: true },
    announcementBar: { id: "study-edition", content: "Study edition (private). Edição de estudo (privada).", isCloseable: false },
    navbar: {
      title: "Event Sourcing Lab",
      logo: { alt: "Event Sourcing Lab", src: "img/logo.svg" },
      items: [
        { to: "/", label: "Guias", position: "left", activeBaseRegex: "^(?!.*/api$).*$" },
        { to: "/api", label: "Referência da API", position: "left" },
        { type: "localeDropdown", position: "right" },
        { href: manifest.repo, label: "GitHub", position: "right" },
      ],
    },
    footer: {
      style: "light",
      copyright: "Event Sourcing Lab. Feito com Docusaurus e Scalar.",
    },
    docs: { sidebar: { hideable: false } },
    mermaid: { theme: { light: "neutral", dark: "dark" } },
  },
};
