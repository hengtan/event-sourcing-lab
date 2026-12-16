import { BookOpen, LogOut } from "lucide-react";
import { brand } from "../brand";
import { t } from "../lib/i18n";
import { jaegerUrl } from "../lib/lab";
import { screenOf } from "../screens";
import { Mark, Switch, UserMenu } from "../ui";
import { account, commerce, engineering, money, operations, tenantAdmin, TracesIcon, type NavItem } from "./nav";
import { docsUrl } from "../lib/links";
import { Button } from "../ui/Button";

interface Props {
  current: string;
  staff: boolean;
  admin?: boolean;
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
        <a key={i.page} href={i.href} className="nav-link" aria-current={current === i.page ? "page" : undefined} onClick={onNavigate} onPointerEnter={() => void screenOf(i).preload()} onFocus={() => void screenOf(i).preload()}>
          <i.icon size={16} aria-hidden="true" />
          {t(i.label)}
        </a>
      ))}
      {extra}
    </div>
  );
}

export function Sidebar({ current, staff, admin = false, details, engineeringOn, onEngineering, email, onSignOut, onNavigate }: Props) {
  const docs = docsUrl();
  return (
    <>
      <div className="brand">
        <a className="brand-link" href="#/" aria-label={t("brand.home", { brand: brand.name })} onClick={onNavigate}>
          <span className="brand-mark"><Mark size={24} /></span><span>{brand.name}</span>
        </a>
      </div>
      <nav className="nav" aria-label={t("nav.main")}>
        <Group label={t("nav.money")} items={money} current={current} onNavigate={onNavigate} />
        {commerce.length > 0 && <Group label={t("nav.commerce")} items={commerce} current={current} onNavigate={onNavigate} />}
        <Group label={t("nav.account")} items={account} current={current} onNavigate={onNavigate} />
        {staff && <Group label={t("nav.operations")} items={operations} current={current} onNavigate={onNavigate} />}
        {admin && <Group label={t("nav.tenantAdmin")} items={tenantAdmin} current={current} onNavigate={onNavigate} />}
        {details && (
          <Group
            label={t("nav.engineering")}
            items={engineering}
            current={current}
            onNavigate={onNavigate}
            extra={<a className="nav-link" href={jaegerUrl} target="_blank" rel="noopener noreferrer"><TracesIcon size={16} aria-hidden="true" />{t("nav.traces")}</a>}
          />
        )}
      </nav>
      <div className="side-foot">
        {docs && <a className="nav-link" href={docs} data-testid="docs-link"><BookOpen size={16} aria-hidden="true" />{t("nav.docs")}</a>}
        {!staff && <Switch label={t("nav.engineeringToggle")} checked={engineeringOn} onChange={(e) => onEngineering(e.target.checked)} />}
        <UserMenu email={email} onSignOut={onSignOut} />
        <Button className="side-exit" size="sm" icon={LogOut} aria-label={t("nav.signOutOf", { email })} onClick={onSignOut} data-testid="sign-out">{t("nav.signOut")}</Button>
      </div>
    </>
  );
}
