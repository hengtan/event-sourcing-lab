import { ArrowLeftRight } from "lucide-react";
import { t } from "../../lib/i18n";
import { Amount, Badge, Button } from "../../ui";
import type { Snapshot } from "./model";
import { maskOf } from "./useAccounts";

interface Props {
  snapshot: Snapshot;
  synced: boolean;
  title: string;
  shown?: { balance: number; eventsApplied: number };
}

export function BalanceHero({ snapshot, synced, title, shown }: Props) {
  const past = shown !== undefined;
  return (
    <header className="hero" data-past={past}>
      <div className="hero-top">
        <h1 className="hero-label">{title}</h1>
        {past ? (
          <Badge tone="accent">{t("account.eventsApplied", { count: shown.eventsApplied })}</Badge>
        ) : (
          <Badge tone={synced ? "ok" : "warn"} dot>{synced ? t("account.synced") : t("account.syncing")}</Badge>
        )}
      </div>
      <Amount value={past ? shown.balance : snapshot.balance} currency={snapshot.currency} size="display" tick testId="balance" />
      <p className="hero-meta">
        {past && <span>{t("account.balanceThen")}</span>}
        <span className="mono" aria-hidden="true">{maskOf(snapshot.accountId)}</span>
        <span>{snapshot.currency}</span>
        <span>{t("account.version", { version: snapshot.version })}</span>
      </p>
      <div className="hero-actions">
        <Button icon={ArrowLeftRight} onClick={() => (window.location.hash = `/transfers?from=${snapshot.accountId}`)}>{t("picker.transfer")}</Button>
      </div>
    </header>
  );
}
