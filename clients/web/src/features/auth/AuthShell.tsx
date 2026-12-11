import { BookText, Inbox, Workflow } from "lucide-react";
import type { ReactNode } from "react";
import { brand } from "../../brand";
import { LanguageSwitch } from "../../components/LanguageSwitch";
import { t } from "../../lib/i18n";
import { Mark } from "../../ui";

export function AuthShell({ children }: { children: ReactNode }) {
  const points = [
    { icon: BookText, text: t("signin.point1") },
    { icon: Workflow, text: t("signin.point2") },
    { icon: Inbox, text: t("signin.point3") },
  ];
  return (
    <div className="auth">
      <div className="auth-brand">
        <div className="brand"><span className="brand-mark"><Mark size={24} /></span><span>{brand.name}</span></div>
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
