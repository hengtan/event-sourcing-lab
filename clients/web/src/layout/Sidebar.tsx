import { brand } from "../brand";
import { LanguageSwitch } from "../components/LanguageSwitch";
import { t } from "../lib/i18n";
import { jaegerUrl } from "../lib/lab";
import { Button, Mark, Switch } from "../ui";
import { account, commerce, engineering, money, operations, TracesIcon, type NavItem } from "./nav";

interface Props {
  current: string;
  staff: boolean;
  details: boolean;
  engineeringOn: boolean;
  onEngineering: (on: boolean) => void;
  email: string;
  onSignOut: () => void;
  onNavigate?: () => void;
}

function Group({ label, items, current, onNavigate, extra }: { label: string; items: NavItem[]; current: string; onNavigate?: () => void; extra?: React.ReactNode }) {
  return (
    <div className="nav-group">
      <span className="nav-label" aria-hidden="true">{label}</span>
      {items.map((i) => (
        <a key={i.page} href={i.href} className="nav-link" aria-current={current === i.page ? "page" : undefined} onClick={onNavigate}>
          <i.icon size={16} aria-hidden="true" />
          {t(i.label)}
        </a>
      ))}
      {extra}
    </div>
  );
}

export function Sidebar({ current, staff, details, engineeringOn, onEngineering, email, onSignOut, onNavigate }: Props) {
  return (
    <>
      <div className="brand"><span className="brand-mark"><Mark size={18} /></span><span>{brand.name}</span></div>
      <nav className="nav" aria-label={t("nav.main")}>
        <Group label={t("nav.money")} items={money} current={current} onNavigate={onNavigate} />
        <Group label={t("nav.commerce")} items={commerce} current={current} onNavigate={onNavigate} />
        <Group label={t("nav.account")} items={account} current={current} onNavigate={onNavigate} />
        {staff && <Group label={t("nav.operations")} items={operations} current={current} onNavigate={onNavigate} />}
        {details && (
          <Group
            label={t("nav.engineering")}
            items={engineering}
            current={current}
            onNavigate={onNavigate}
            extra={<a className="nav-link" href={jaegerUrl} target="_blank" rel="noopener noreferrer"><TracesIcon size={16} aria-hidden="true" />{t("nav.traces")}</a>}
          />
        )}
        <div className="nav-prefs">
          <LanguageSwitch />
          {!staff && <Switch label={t("nav.engineeringToggle")} checked={engineeringOn} onChange={(e) => onEngineering(e.target.checked)} />}
        </div>
      </nav>
      <div className="me">
        <span className="avatar" aria-hidden="true">{email.slice(0, 2).toUpperCase()}</span>
        <span className="me-email">{email}</span>
        <Button variant="quiet" size="sm" onClick={onSignOut} aria-label={t("nav.signOutOf", { email })}>{t("nav.signOut")}</Button>
      </div>
    </>
  );
}
