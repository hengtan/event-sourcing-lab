import { ArrowLeftRight, History, RotateCcw } from "lucide-react";
import { t } from "../../lib/i18n";
import { fromCents, localeFor } from "../../lib/money";
import { Amount, Badge, Button } from "../../ui";
import type { Snapshot } from "./model";
import { maskOf } from "./useAccounts";

interface Props {
  snapshot: Snapshot;
  synced: boolean;
  live?: boolean;
  title: string;
  shown?: { balance: number; eventsApplied: number; at: string };
  onBack: () => void;
  degraded?: boolean;
}

export const dateTime = (at: string, currency?: string): string =>
  new Date(at).toLocaleString(localeFor(currency), { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" }).replace(/\./g, "");

export function BalanceHero({ snapshot, synced, live = false, title, shown, onBack, degraded = false }: Props) {
  const past = shown !== undefined;
  const delta = past ? fromCents(Math.round(snapshot.balance * 100) - Math.round(shown.balance * 100)) : 0;
  return (
    <header className="hero grid" data-past={past}>
      <div className="col-main hero-main">
        <div className="hero-top">
          <h1 className="hero-label">{past ? t("account.balanceAt", { date: dateTime(shown.at, snapshot.currency) }) : title}</h1>
          {past ? (
            <Badge tone="accent" icon={History}>{t("account.eventsApplied", { count: shown.eventsApplied })}</Badge>
          ) : degraded ? (
            <Badge tone="warn" dot data-testid="statement-down">{t("cash.statementDown")}</Badge>
          ) : (
            <Badge tone={synced ? "ok" : "warn"} dot data-live={live && synced ? "true" : undefined}>
              {synced ? t("account.synced") : t("account.syncing")}
              {live && synced && <span className="sr">, {t("account.live")}</span>}
            </Badge>
          )}
        </div>
        <Amount value={past ? shown.balance : snapshot.balance} currency={snapshot.currency} size="display" tick testId="balance" />
        <p className="hero-meta">
          {past && (
            <span className="hero-then">
              {t("account.todayWas")} <Amount value={snapshot.balance} currency={snapshot.currency} size="sm" />
              {delta !== 0 && <>, <Amount value={delta} currency={snapshot.currency} size="sm" signed /> {t("account.sinceThen")}</>}
            </span>
          )}
          <span className="mono" aria-hidden="true">{maskOf(snapshot.accountId)}</span>
          <span>{snapshot.currency}</span>
          <span>{t("account.version", { version: snapshot.version })}</span>
        </p>
      </div>
      <div className="col-aside hero-side">
        {past ? (
          <Button variant="secondary" icon={RotateCcw} onClick={onBack}>{t("travel.backToToday")}</Button>
        ) : (
          <Button variant="secondary" icon={ArrowLeftRight} onClick={() => (window.location.hash = `/transfers?from=${snapshot.accountId}`)}>{t("picker.transfer")}</Button>
        )}
      </div>
    </header>
  );
}
