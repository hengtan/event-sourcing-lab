import { WifiOff } from "lucide-react";
import { t } from "../lib/i18n";
import { localeFor } from "../lib/money";
import { useLastFresh, useOnline } from "../lib/online";

export function OfflineBanner() {
  const online = useOnline();
  const fresh = useLastFresh();
  if (online) return null;
  const time = new Date(fresh).toLocaleTimeString(localeFor(), { hour: "2-digit", minute: "2-digit" });
  return (
    <div className="offline" role="status">
      <div className="wrap">
        <WifiOff size={16} aria-hidden="true" />
        <span>{t("state.offline", { time })}</span>
      </div>
    </div>
  );
}
