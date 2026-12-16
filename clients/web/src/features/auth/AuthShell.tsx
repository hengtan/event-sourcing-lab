import { ArrowLeft, BookText, Inbox, Workflow } from "lucide-react";
import type { ReactNode } from "react";
import { brand } from "../../brand";
import { LanguageSwitch } from "../../components/LanguageSwitch";
import { t } from "../../lib/i18n";
import { docsUrl } from "../../lib/links";
import { Mark } from "../../ui";

export function AuthShell({ children }: { children: ReactNode }) {
  const points = [
    { icon: BookText, text: t("signin.point1") },
    { icon: Workflow, text: t("signin.point2") },
    { icon: Inbox, text: t("signin.point3") },
  ];
  const docs = docsUrl();
  const mark = <><span className="brand-mark"><Mark size={24} /></span><span>{brand.name}</span></>;
  return (
    <div className="auth">
      <div className="auth-brand">
        <div className="auth-top">
          <div className="brand">{docs ? <a className="brand-link" href={docs} aria-label={t("brand.docs", { brand: brand.name })}>{mark}</a> : mark}</div>
          {docs && <a className="auth-back" href={docs} data-testid="docs-link"><ArrowLeft size={16} aria-hidden="true" />{t("signin.backToDocs")}</a>}
        </div>
        <div className="auth-pitch">
          <h2>{t("signin.pitchTitle")}</h2>
          <p>{t("signin.pitchBody")}</p>
        </div>
        <ul className="auth-points">
          {points.map((p) => (
            <li key={p.text}><p.icon size={16} aria-hidden="true" />{p.text}</li>
          ))}
        </ul>
      </div>
      <div className="auth-form">
        <div className="auth-form-inner">
          <LanguageSwitch className="auth-lang" />
          {children}
        </div>
      </div>
    </div>
  );
}
