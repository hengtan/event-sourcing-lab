import { formatMoney } from "../../lib/money";
import type { Snapshot } from "./model";

interface Props {
  snapshot: Snapshot;
  synced: boolean;
  shown?: { balance: number; eventsApplied: number };
}

export function BalanceHero({ snapshot, synced, shown }: Props) {
  return (
    <header>
      <p className="eyebrow">{shown ? "Saldo naquele momento" : "Saldo"}</p>
      <p className="balance" aria-live="polite" data-testid="balance">
        {formatMoney(shown ? shown.balance : snapshot.balance)}
      </p>
      <div className="chips">
        <span className="chip">versão {snapshot.version}</span>
        {shown ? (
          <span className="chip">{shown.eventsApplied} eventos aplicados</span>
        ) : (
          <span className={`chip ${synced ? "ok" : "warn"}`}>
            <span className="dot" />
            {synced ? "Sincronizado" : "Sincronizando"}
          </span>
        )}
      </div>
    </header>
  );
}
