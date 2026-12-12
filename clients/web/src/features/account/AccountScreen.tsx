import { useEffect, useMemo, useState } from "react";
import { messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import { localeFor } from "../../lib/money";
import { traceUrl, type AccountsApi, type LabStreams } from "../../lib/lab";
import { buildHistory } from "../../lib/history";
import { RANGES, type Range } from "../../lib/series";
import { Amount, Badge, Button, Card, CardBody, CardHeader, Description, ErrorState, Notice, PageHeader, Section, Segmented, Skeleton, StatStrip, Tabs } from "../../ui";
import { BalanceChart } from "./BalanceChart";
import { BalanceHero } from "./BalanceHero";
import { ChartLegend, ChartSummary } from "./ChartSummary";
import { CommandForm } from "./CommandForm";
import { EventTimeline, filterOptions } from "./EventTimeline";
import { LineDrawer } from "./LineDrawer";
import { TimeTravelSlider } from "./TimeTravelSlider";
import { matchJournal, useJournal } from "./journal";
import type { Filter } from "./statement";
import { withBalance } from "./statement";
import { useAccount } from "./useAccount";
import { useDetailsShown } from "../../lib/claims";

interface Props {
  api: AccountsApi;
  id: string;
  wait?: (ms: number) => Promise<void>;
  streams?: LabStreams;
}

interface Shown {
  balance: number;
  eventsApplied: number;
  at: string;
}

function ago(time: number, now: number): string {
  const hours = Math.round((now - time) / 3_600_000);
  const format = new Intl.RelativeTimeFormat(localeFor(), { numeric: "auto" });
  return hours < 48 ? format.format(-hours, "hour") : format.format(-Math.round(hours / 24), "day");
}

export function AccountScreen({ api, id, wait, streams }: Props) {
  const { snapshot, lines, synced, live, busy, error, missing, correlationId, replayed, run, refresh } = useAccount(api, id, wait, streams);
  const last = Math.max(lines.length - 1, 0);
  const [position, setPosition] = useState<number>();
  const [shown, setShown] = useState<Shown>();
  const [travelError, setTravelError] = useState<string>();
  const [tab, setTab] = useState("transactions");
  const [filter, setFilter] = useState<Filter>("all");
  const [range, setRange] = useState<Range>(30);
  const [open, setOpen] = useState<number>();
  const details = useDetailsShown();
  const at = position === undefined || position >= last ? last : position;
  const travelling = position !== undefined && position < last;

  useEffect(() => {
    setPosition(undefined);
    setShown(undefined);
    setOpen(undefined);
  }, [id, lines.length]);

  useEffect(() => {
    const line = lines[at];
    if (!travelling || !line) {
      setShown(undefined);
      return;
    }
    let cancelled = false;
    const timer = setTimeout(() => {
      void api.accounts
        .GET("/accounts/{id}/balance-at", { params: { path: { id }, query: { at: line.at }, header: {} } })
        .then((result) => {
          if (cancelled) return;
          if (result.data) {
            setShown({ balance: result.data.balance, eventsApplied: result.data.eventsApplied, at: line.at });
            setTravelError(undefined);
          } else {
            setTravelError(messageFor(result.error));
          }
        });
    }, 120);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [api, id, lines, at, travelling]);

  const history = useMemo(() => buildHistory(lines, range), [lines, range]);
  const totals = history.summary;
  const merchants = useMemo(() => new Map(lines.flatMap((l, i) => (l.merchant ? [[i, l.merchant] as [number, string]] : []))), [lines]);
  const entries = useMemo(() => withBalance(lines), [lines]);
  const journal = useJournal(api, id, open !== undefined && details, lines.length);
  const matched = useMemo(() => (journal.entries ? matchJournal(lines, journal.entries) : new Map()), [lines, journal.entries]);

  const selectLine = (index: number | undefined) => setPosition(index === undefined || index >= last ? undefined : index);

  const lastTime = history.movements[history.movements.length - 1]?.time;
  const notes = [
    history.historyStart !== undefined && history.summary.count > 0 ? t("chart.historyStarts", { date: new Date(history.historyStart).toLocaleDateString(localeFor(snapshot?.currency), { day: "numeric", month: "long" }) }) : undefined,
    lastTime !== undefined && history.end - lastTime > 3_600_000 ? t("chart.lastMovement", { when: ago(lastTime, history.end) }) : undefined,
  ].filter((n): n is string => n !== undefined);

  const title = snapshot || error ? t("account.title") : t("common.loading");
  const opened = lines[0]?.at;
  const moved = lines.some((l) => l.amount !== 0);

  const stats = (
    <StatStrip
      label={t("statement.summary")}
      items={[
        { label: `${t("statement.in")}, ${t("chart.days", { count: range })}`, value: <Amount value={totals.inCents / 100} currency={snapshot?.currency} size="md" signed /> },
        { label: `${t("statement.out")}, ${t("chart.days", { count: range })}`, value: <Amount value={-totals.outCents / 100} currency={snapshot?.currency} size="md" signed /> },
      ]}
    />
  );

  const operation = snapshot && (
    <Card aria-label={t("account.newOperation")}>
      <CardHeader title={t("account.newOperation")} />
      <CardBody>
        <CommandForm busy={busy} currency={snapshot.currency} onSubmit={run} />
        {correlationId && <a className="trace-link" href={traceUrl(correlationId)} target="_blank" rel="noopener noreferrer">{t("account.trace")}</a>}
      </CardBody>
    </Card>
  );

  const openEntry = open === undefined ? undefined : entries[open];

  if (missing && !snapshot) {
    return (
      <div className="stack stack-5" data-testid="account-not-found">
        <PageHeader title={t("account.notFoundTitle")} description={t("account.notFoundText")} />
        <div>
          <Button variant="primary" onClick={() => (window.location.hash = "/")}>{t("account.backToAccounts")}</Button>
        </div>
      </div>
    );
  }

  return (
    <div className="stack stack-6">
      {snapshot ? (
        <BalanceHero snapshot={snapshot} synced={synced} live={live} title={title} shown={travelling ? shown : undefined} onBack={() => setPosition(undefined)} stats={moved ? stats : null} />
      ) : (
        <header className="hero">
          <h1 className="hero-label">{title}</h1>
          {!error && <Skeleton width={280} height={50} />}
          {!error && <span className="sr" role="status">{t("account.fetching")}</span>}
        </header>
      )}
      {error && !snapshot && <ErrorState onRetry={() => void refresh()}>{error}</ErrorState>}
      {error && snapshot && <Notice tone="error">{error}</Notice>}
      {replayed && <Notice tone="info">{t("account.replayed")}</Notice>}

      {snapshot && (
        <Section title={t("chart.title")}>
          <div className="chart-bar">
            <Segmented label={t("chart.range")} options={RANGES.map((r) => ({ value: String(r) as `${Range}`, label: t("chart.days", { count: r }) }))} value={String(range) as `${Range}`} onChange={(v) => setRange(Number(v) as Range)} />
            {history.summary.count > 0 && <ChartLegend />}
          </div>
          {notes.length > 0 && <p className="chart-notes">{notes.join(" · ")}</p>}
          <BalanceChart history={history} currency={snapshot.currency} selected={travelling ? at : undefined} onSelect={selectLine} label={t("chart.label")} merchants={merchants} />
          {history.summary.count > 0 && <ChartSummary summary={history.summary} currency={snapshot.currency} />}
          <TimeTravelSlider lines={lines} position={at} onChange={(p) => setPosition(p >= last ? undefined : p)} />
          {travelError && <Notice tone="error">{travelError}</Notice>}
        </Section>
      )}

      {snapshot && (
        <div className="grid">
          <div className="col-main">
            <Tabs
              label={t("account.views")}
              value={tab}
              onValueChange={setTab}
              trailing={tab === "transactions" && moved ? <Segmented label={t("statement.filter")} options={filterOptions()} value={filter} onChange={setFilter} /> : undefined}
              items={[
                {
                  value: "transactions",
                  label: t("account.timeline"),
                  content: (
                    <section aria-label={t("account.timeline")}>
                      <EventTimeline lines={lines} applied={travelling ? shown?.eventsApplied : undefined} currency={snapshot.currency} filter={filter} onFilterChange={setFilter} toolbar={false} onOpen={setOpen} openIndex={open} />
                    </section>
                  ),
                },
                {
                  value: "details",
                  label: t("account.detailsTab"),
                  content: (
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
                  ),
                },
              ]}
            />
          </div>
          <aside className="col-aside">{operation}</aside>
        </div>
      )}

      <LineDrawer
        open={open !== undefined}
        onOpenChange={(next) => !next && setOpen(undefined)}
        line={openEntry?.line}
        balance={openEntry?.balance}
        currency={snapshot?.currency ?? "BRL"}
        accountId={id}
        entry={open === undefined ? undefined : matched.get(open)}
        journalLoading={journal.entries === undefined && !journal.failed}
      />
    </div>
  );
}
