import { locales, setLocale, t, useLocale } from "../lib/i18n";
import { Segmented } from "../ui";

export function LanguageSwitch({ className }: { className?: string }) {
  const current = useLocale();
  return <Segmented className={className} label={t("nav.language")} options={locales} value={current} onChange={setLocale} />;
}
