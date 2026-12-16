import type { ReactNode } from "react";
import { cn } from "./cn";

export function PageHeader({ title, description, actions }: { title: string; description?: ReactNode; actions?: ReactNode }) {
  return (
    <header className="page-head">
      <div className="page-head-text">
        <h1 className="page-title">{title}</h1>
        {description && <p className="page-desc">{description}</p>}
      </div>
      {actions && <div className="page-actions">{actions}</div>}
    </header>
  );
}

export function PageGrid({ children, aside, className }: { children: ReactNode; aside?: ReactNode; className?: string }) {
  return (
    <div className={cn("grid", className)}>
      <div className="col-main stack stack-5">{children}</div>
      {aside && <div className="col-aside stack stack-5">{aside}</div>}
    </div>
  );
}

export function Section({ title, actions, first, children, label, lead }: { title?: string; actions?: ReactNode; first?: boolean; children: ReactNode; label?: string; lead?: ReactNode }) {
  return (
    <section className={cn("sec", first && "sec-first")} aria-label={label ?? title}>
      {(title || actions) && (
        <div className="sec-head">
          {title ? <h2 className="sec-title">{title}</h2> : <span />}
          {actions}
        </div>
      )}
      {lead && <p className="sec-lead">{lead}</p>}
      {children}
    </section>
  );
}
