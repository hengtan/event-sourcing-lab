import { Mark } from "../../components/Icon";
import { t } from "../../lib/i18n";
import { formatMoney } from "../../lib/money";
import type { Snapshot } from "./model";

interface Props {
  snapshot: Snapshot;
  synced: boolean;
  shown?: { balance: number; eventsApplied: number };
}

function Amount({ text }: { text: string }) {
  const match = /^(.*?)([.,]\d{2})$/.exec(text);
  if (!match) return <>{text}</>;
  return (
    <>
      {match[1]}
      <span className="cents">{match[2]}</span>
    </>
  );
}

export function BalanceHero({ snapshot, synced, shown }: Props) {
  const past = shown !== undefined;
  return (
    <header className="wallet" data-past={past}>
      <div className="wallet-top">
        <span className="wallet-brand"><Mark />{t("picker.current")}</span>
        <div className="chips">
          {past ? (
            <span className="chip">{t("account.eventsApplied", { count: shown.eventsApplied })}</span>
          ) : (
            <span className={`chip ${synced ? "ok" : "warn"}`}>
              <span className="dot" />
              {synced ? t("account.synced") : t("account.syncing")}
            </span>
          )}
        </div>
      </div>
      <p className="eyebrow">{past ? t("account.balanceThen") : t("account.balanceLabel")}</p>
      <p className="balance-big" aria-live="polite" data-testid="balance">
        <Amount text={formatMoney(past ? shown.balance : snapshot.balance, snapshot.currency)} />
      </p>
      <div className="wallet-foot">
        <span className="mono" aria-hidden="true">•••• {snapshot.accountId.slice(-4)}</span>
        <span>{t("account.version", { version: snapshot.version })}</span>
      </div>
    </header>
  );
}
