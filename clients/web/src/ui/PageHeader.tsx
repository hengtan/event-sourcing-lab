import type { ReactNode } from "react";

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

export function PageGrid({ children, aside }: { children: ReactNode; aside?: ReactNode }) {
  return (
    <div className={aside ? "page-grid" : "page-grid page-grid-single"}>
      <div className="page-main">{children}</div>
      {aside && <aside className="page-aside">{aside}</aside>}
    </div>
  );
}
