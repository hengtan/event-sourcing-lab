import { ChevronRight, Menu } from "lucide-react";
import { Fragment, type ReactNode } from "react";
import { t } from "../lib/i18n";
import { IconButton } from "../ui";

export interface Crumb {
  label: string;
  href?: string;
}

export function Topbar({ crumbs, onMenu, children }: { crumbs: readonly Crumb[]; onMenu?: () => void; children: ReactNode }) {
  return (
    <header className="topbar">
      <div className="wrap">
      {onMenu && <IconButton icon={Menu} label={t("nav.menu")} onClick={onMenu} />}
      <nav className="crumbs" aria-label={t("nav.breadcrumb")}>
        <ol>
          {crumbs.map((c, i) => (
            <Fragment key={`${c.label}-${i}`}>
              {i > 0 && <li aria-hidden="true" className="crumb-sep"><ChevronRight size={16} /></li>}
              <li>
                {c.href ? <a href={c.href}>{c.label}</a> : <span aria-current={i === crumbs.length - 1 ? "page" : undefined}>{c.label}</span>}
              </li>
            </Fragment>
          ))}
        </ol>
      </nav>
      <div className="topbar-tools">{children}</div>
      </div>
    </header>
  );
}
