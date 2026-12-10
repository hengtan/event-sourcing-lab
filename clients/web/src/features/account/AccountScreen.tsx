import { useEffect, useState } from "react";
import { messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import { localeFor } from "../../lib/money";
import { traceUrl, type AccountsApi } from "../../lib/lab";
import { Badge, Card, CardBody, CardHeader, Description, Notice, PageGrid, Skeleton, Tabs } from "../../ui";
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
  const [tab, setTab] = useState("transactions");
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

  const title = snapshot || error ? t("account.title") : t("common.loading");
  const opened = lines[0]?.at;

  const aside = snapshot && (
    <Card aria-label={t("account.newOperation")}>
      <CardHeader title={t("account.newOperation")} />
      <CardBody>
        <CommandForm busy={busy} currency={snapshot.currency} onSubmit={run} />
        {correlationId && (
          <a className="trace-link" href={traceUrl(correlationId)} target="_blank" rel="noreferrer">{t("account.trace")}</a>
        )}
      </CardBody>
    </Card>
  );

  return (
    <PageGrid aside={aside}>
      <section className="hero-wrap" aria-label={t("account.balanceLabel")}>
        {snapshot ? (
          <BalanceHero snapshot={snapshot} synced={synced} title={title} shown={travelling ? shown : undefined} />
        ) : (
          <header className="hero">
            <h1 className="hero-label">{title}</h1>
            {!error && <Skeleton width={280} height={50} />}
            {!error && <span className="sr" role="status">{t("account.fetching")}</span>}
          </header>
        )}
        {error && <Notice tone="error">{error}</Notice>}
        {replayed && <Notice tone="info">{t("account.replayed")}</Notice>}
      </section>

      {snapshot && (
        <Tabs
          label={t("account.views")}
          value={tab}
          onValueChange={setTab}
          items={[
            {
              value: "transactions",
              label: t("account.timeline"),
              content: (
                <section aria-label={t("account.timeline")}>
                  <TimeTravelSlider lines={lines} position={at} onChange={setPosition} />
                  {travelError && <Notice tone="error">{travelError}</Notice>}
                  <EventTimeline lines={lines} applied={travelling ? shown?.eventsApplied : undefined} currency={snapshot.currency} />
                </section>
              ),
            },
            {
              value: "details",
              label: t("account.detailsTab"),
              content: (
                <Card>
                  <CardBody>
                    <Description
                      label={t("account.detailsTab")}
                      items={[
                        { term: t("account.accountId"), value: snapshot.accountId, mono: true },
                        { term: t("account.currency"), value: snapshot.currency },
                        { term: t("account.status"), value: <Badge tone={synced ? "ok" : "warn"} dot>{synced ? t("account.synced") : t("account.syncing")}</Badge> },
                        { term: t("account.events"), value: lines.length },
                        ...(opened ? [{ term: t("account.openedAt"), value: new Date(opened).toLocaleDateString(localeFor(snapshot.currency), { day: "numeric", month: "long", year: "numeric" }) }] : []),
                        { term: t("account.versionLabel"), value: snapshot.version },
                      ]}
                    />
                  </CardBody>
                </Card>
              ),
            },
          ]}
        />
      )}
    </PageGrid>
  );
}
