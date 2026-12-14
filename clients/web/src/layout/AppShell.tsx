import { useEffect, useState, type ReactNode, type RefObject } from "react";
import { t } from "../lib/i18n";
import { Dialog, OfflineBanner, TooltipProvider, Toaster } from "../ui";
import { useMediaQuery } from "../ui/useMediaQuery";
import { Sidebar } from "./Sidebar";
import { Topbar, type Crumb } from "./Topbar";

interface Props {
  current: string;
  crumbs: readonly Crumb[];
  staff: boolean;
  admin?: boolean;
  details: boolean;
  engineeringOn: boolean;
  onEngineering: (on: boolean) => void;
  email: string;
  onSignOut: () => void;
  search: ReactNode;
  main: RefObject<HTMLElement | null>;
  skip: ReactNode;
  children: ReactNode;
}

export function AppShell({ current, crumbs, search, main, skip, children, ...side }: Props) {
  const small = useMediaQuery("(max-width: 900px)");
  const [menu, setMenu] = useState(false);

  useEffect(() => {
    setMenu(false);
  }, [current, crumbs.length]);

  return (
    <TooltipProvider>
      {skip}
      <div className="shell">
        {!small && <aside className="side" aria-label={t("nav.sidebar")}><Sidebar current={current} {...side} /></aside>}
        <div className="content">
          <OfflineBanner />
          <Topbar crumbs={crumbs} onMenu={small ? () => setMenu(true) : undefined}>{search}</Topbar>
          <main ref={main} className="main" tabIndex={-1} style={{ outline: "none" }}>
            <div className="wrap page">{children}</div>
          </main>
        </div>
      </div>
      {small && (
        <Dialog open={menu} onOpenChange={setMenu} title={t("nav.menu")} variant="sheet">
          <div className="side side-sheet"><Sidebar current={current} {...side} onNavigate={() => setMenu(false)} /></div>
        </Dialog>
      )}
      <Toaster />
    </TooltipProvider>
  );
}
