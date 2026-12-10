import { locales, setLocale, t, useLocale } from "../lib/i18n";

export function LanguageSwitch() {
  const current = useLocale();
  return (
    <div className="seg lang" role="group" aria-label={t("nav.language")}>
      {locales.map((l) => (
        <button key={l.value} type="button" aria-pressed={current === l.value} onClick={() => setLocale(l.value)}>{l.label}</button>
      ))}
    </div>
  );
}
