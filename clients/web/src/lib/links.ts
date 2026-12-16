import { safeLinkUrl } from "./security/urls";

/**
 * Where the documentation lives for this build. Only the published console
 * sits next to it, so a build that does not name the address shows no link.
 */
export const docsUrl = (): string | undefined => safeLinkUrl(import.meta.env.VITE_LAB_DOCS_URL, "") || undefined;

/**
 * The page that lists the demo users, in the reader's language when the build
 * names one for it. Set only on the public demo, where sign-up is closed; the
 * list itself never ships in the bundle.
 */
export function demoGuideUrl(locale: string): string | undefined {
  const env = import.meta.env;
  const general = safeLinkUrl(env.VITE_LAB_DEMO_GUIDE_URL, "");
  if (!general) return undefined;
  return locale === "pt-BR" ? safeLinkUrl(env.VITE_LAB_DEMO_GUIDE_URL_PT, general) : general;
}
