import { Mark } from "../../components/Icon";
import { formatMoney } from "../../lib/money";
import type { Snapshot } from "./model";

interface Props {
  snapshot: Snapshot;
  synced: boolean;
  shown?: { balance: number; eventsApplied: number };
}

export function BalanceHero({ snapshot, synced, shown }: Props) {
  const past = shown !== undefined;
  return (
    <header className="wallet" data-past={past}>
      <div className="wallet-top">
        <span className="wallet-brand"><Mark />Conta corrente</span>
        <div className="chips">
          {past ? (
            <span className="chip">{shown.eventsApplied} eventos aplicados</span>
          ) : (
            <span className={`chip ${synced ? "ok" : "warn"}`}>
              <span className="dot" />
              {synced ? "Sincronizado" : "Sincronizando"}
            </span>
          )}
        </div>
      </div>
      <p className="eyebrow">{past ? "Saldo naquele momento" : "Saldo"}</p>
      <p className="balance-big" aria-live="polite" data-testid="balance">
        {formatMoney(past ? shown.balance : snapshot.balance)}
      </p>
      <div className="wallet-foot">
        <span className="mono" aria-hidden="true">•••• {snapshot.accountId.slice(-4)}</span>
        <span>versão {snapshot.version}</span>
      </div>
    </header>
  );
}
