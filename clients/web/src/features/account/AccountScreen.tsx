import { useEffect, useState } from "react";
import { messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import { traceUrl, type AccountsApi } from "../../lib/lab";
import { BalanceHero } from "./BalanceHero";
import { CommandForm } from "./CommandForm";
import { EventTimeline } from "./EventTimeline";
import { TimeTravelSlider } from "./TimeTravelSlider";
import { useAccount } from "./useAccount";

interface Props {
  api: AccountsApi;
  id: string;
  wait?: (ms: number) => Promise<void>;
}

interface Shown {
  balance: number;
  eventsApplied: number;
}

export function AccountScreen({ api, id, wait }: Props) {
  const { snapshot, lines, synced, busy, error, correlationId, replayed, run } = useAccount(api, id, wait);
  const last = Math.max(lines.length - 1, 0);
  const [position, setPosition] = useState<number>();
  const [shown, setShown] = useState<Shown>();
  const [travelError, setTravelError] = useState<string>();
  const at = position === undefined || position >= last ? last : position;
  const travelling = position !== undefined && position < last;

  useEffect(() => {
    setPosition(undefined);
    setShown(undefined);
  }, [id, lines.length]);

  useEffect(() => {
    const line = lines[at];
    if (!travelling || !line) {
      setShown(undefined);
      return;
    }
    let cancelled = false;
    void api.accounts
      .GET("/accounts/{id}/balance-at", { params: { path: { id }, query: { at: line.at }, header: {} } })
      .then((result) => {
        if (cancelled) return;
        if (result.data) {
          setShown({ balance: result.data.balance, eventsApplied: result.data.eventsApplied });
          setTravelError(undefined);
        } else {
          setTravelError(messageFor(result.error));
        }
      });
    return () => {
      cancelled = true;
    };
  }, [api, id, lines, at, travelling]);

  return (
    <>
      <p className="eyebrow">{t("account.eyebrow")}</p>
      <h1>{snapshot || error ? t("account.title") : t("common.loading")}</h1>
      <p className="lede id-line"><span className="mono">{id}</span></p>

      <div className="cols">
        <section className="area-wallet" aria-label={t("account.balanceLabel")}>
          {snapshot ? <BalanceHero snapshot={snapshot} synced={synced} shown={travelling ? shown : undefined} /> : error ? null : <p className="note">{t("account.fetching")}</p>}
          {error && <p className="error" role="alert">{error}</p>}
          {replayed && <p className="note" role="status">{t("account.replayed")}</p>}
        </section>

        {snapshot && (
          <>
            <aside className="area-aside" aria-label={t("account.newOperation")}>
              <div className="card">
                <h2>{t("account.newOperation")}</h2>
                <CommandForm busy={busy} onSubmit={run} />
                {correlationId && (
                  <p className="note">
                    <a className="link" href={traceUrl(correlationId)} target="_blank" rel="noreferrer">{t("account.trace")}</a>
                  </p>
                )}
              </div>
            </aside>

            <section className="card area-timeline" aria-label={t("account.timeline")}>
              <h2>{t("account.timeline")}</h2>
              <TimeTravelSlider lines={lines} position={at} onChange={setPosition} />
              {travelError && <p className="error" role="alert">{travelError}</p>}
              <EventTimeline lines={lines} applied={travelling ? shown?.eventsApplied : undefined} currency={snapshot.currency} />
            </section>
          </>
        )}
      </div>
    </>
  );
}
