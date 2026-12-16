import { useEffect, useMemo, useState } from "react";
import { messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import { localeFor } from "../../lib/money";
import { traceUrl, type AccountsApi, type LabStreams } from "../../lib/lab";
import { buildHistory } from "../../lib/history";
import { RANGES, type Range } from "../../lib/series";
import { Badge, Button, Card, CardBody, CardHeader, Description, ErrorState, Notice, PageHeader, Section, Segmented, Tabs } from "../../ui";
import { BalanceChart } from "./BalanceChart";
import { AccountSkeleton } from "./AccountSkeleton";
import { BalanceHero } from "./BalanceHero";
import { CashflowCard } from "./CashflowCard";
import { ChartLegend, ChartSummary } from "./ChartSummary";
import { CommandForm } from "./CommandForm";
import { EventTimeline, filterOptions } from "./EventTimeline";
import { AccountStatement } from "./AccountStatement";
import { InlineNotice } from "./InlineNotice";
import { LineDrawer } from "./LineDrawer";
import { TimeTravelSlider } from "./TimeTravelSlider";
import { matchJournal, summarizeJournals, useJournal } from "./journal";
import { JournalTally } from "./JournalStamp";
import type { Filter } from "./statement";
import { withBalance } from "./statement";
import type { StatementVersion } from "./statementVersions";
import { useAccount } from "./useAccount";
import { useOwnAccountIds } from "./useOwnAccounts";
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
  const { snapshot, lines, synced, statement, retryingStatement, retryStatement, live, busy, error, missing, correlationId, replayed, run, refresh } = useAccount(api, id, wait, streams);
  const last = Math.max(lines.length - 1, 0);
  const [position, setPosition] = useState<number>();
  const [shown, setShown] = useState<Shown>();
  const [travelError, setTravelError] = useState<string>();
  const [tab, setTab] = useState("transactions");
  const [filter, setFilter] = useState<Filter>("all");
  const [range, setRange] = useState<Range>(30);
  const [view, setView] = useState<"flow" | "ledger">("flow");
  const [open, setOpen] = useState<number>();
  const details = useDetailsShown();
  const [chosenVersion, setVersion] = useState<StatementVersion>();
  const version: StatementVersion = details ? chosenVersion ?? "technical" : "customer";
  const own = useOwnAccountIds(api, id);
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
  const journal = useJournal(api, id, details && (open !== undefined || tab === "details" || (tab === "statement" && version === "technical")), lines.length);
  const matched = useMemo(() => (journal.entries ? matchJournal(lines, journal.entries) : new Map()), [lines, journal.entries]);
  const tally = useMemo(() => (details && journal.entries && journal.entries.length > 0 ? summarizeJournals(lines, journal.entries, id) : undefined), [details, lines, journal.entries, id]);

  const selectLine = (index: number | undefined) => setPosition(index === undefined || index >= last ? undefined : index);

  const lastTime = history.movements[history.movements.length - 1]?.time;
  const notes = [
    history.historyStart !== undefined && history.summary.count > 0 ? t("chart.historyStarts", { date: new Date(history.historyStart).toLocaleDateString(localeFor(snapshot?.currency), { day: "numeric", month: "long" }) }) : undefined,
    lastTime !== undefined && history.end - lastTime > 3_600_000 ? t("chart.lastMovement", { when: ago(lastTime, history.end) }) : undefined,
  ].filter((n): n is string => n !== undefined);

  const title = t("account.title");
  const statementDown = statement === "failed";
  const statementLost = statementDown && lines.length === 0;
  const noEvents = statement === "ready" && lines.length === 0;
  const opened = lines[0]?.at;
  const moved = lines.some((l) => l.amount !== 0);

  const addMoney = () => {
    const field = document.querySelector<HTMLInputElement>(".col-aside input");
    field?.scrollIntoView({ block: "center" });
    field?.focus();
  };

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

  if (!snapshot && !error) return <AccountSkeleton title={title} />;

  return (
    <div className="stack stack-6">
      {snapshot ? (
        <BalanceHero snapshot={snapshot} synced={synced} degraded={statementDown} live={live} title={title} shown={travelling ? shown : undefined} onBack={() => setPosition(undefined)} />
      ) : (
        <header className="hero">
          <h1 className="hero-label">{title}</h1>
        </header>
      )}
      {error && !snapshot && <ErrorState onRetry={() => void refresh()}>{error}</ErrorState>}
      {error && snapshot && <Notice tone="error">{error}</Notice>}
      {replayed && <Notice tone="info">{t("account.replayed")}</Notice>}

      {snapshot && statementLost && (
        <Section title={t("cash.title")}>
          <InlineNotice tone="error" title={t("cash.statementTitle")} onRetry={() => void retryStatement()} retrying={retryingStatement} testId="statement-failed">
            {t("cash.statementError")}
          </InlineNotice>
        </Section>
      )}

      {snapshot && !statementLost && (
        <Section
          title={view === "flow" ? t("cash.title") : t("chart.title")}
          actions={<Segmented label={t("cash.view")} options={[{ value: "flow", label: t("cash.viewFlow") }, { value: "ledger", label: t("cash.viewLedger") }]} value={view} onChange={setView} />}
        >
          {statementDown && (
            <InlineNotice tone="warn" onRetry={() => void retryStatement()} retrying={retryingStatement} testId="statement-stale">
              {t("cash.statementStale")}
            </InlineNotice>
          )}
          {view === "flow" ? (
            <CashflowCard lines={lines} currency={snapshot.currency} balance={snapshot.balance} ownAccountIds={own.ids} ownFailed={own.failed} onRetryOwn={own.retry} onShowLedger={() => setView("ledger")} onAddMoney={addMoney} />
          ) : (
            <>
              <p className="chart-notes" data-testid="ledger-hint">{t("cash.ledgerHint")}</p>
              <div className="chart-bar">
                <Segmented label={t("chart.range")} options={RANGES.map((r) => ({ value: String(r) as `${Range}`, label: t("chart.days", { count: r }) }))} value={String(range) as `${Range}`} onChange={(v) => setRange(Number(v) as Range)} />
                {history.summary.count > 0 && <ChartLegend />}
              </div>
              {notes.length > 0 && <p className="chart-notes">{notes.join(" · ")}</p>}
              <BalanceChart history={history} currency={snapshot.currency} selected={travelling ? at : undefined} onSelect={selectLine} label={t("chart.label")} merchants={merchants} />
              {history.summary.count > 0 && <ChartSummary summary={history.summary} currency={snapshot.currency} />}
            </>
          )}
          <TimeTravelSlider lines={lines} position={at} onChange={(p) => setPosition(p >= last ? undefined : p)} />
          {travelError && <Notice tone="error">{travelError}</Notice>}
        </Section>
      )}

      {snapshot && (
        <div className="grid">
          <div className="col-main">
            <Tabs
              label={t("account.views")}
              value={statementLost || noEvents ? "details" : tab}
              onValueChange={setTab}
              trailing={
                tab === "transactions" && moved && !statementLost ? (
                  <Segmented label={t("statement.filter")} options={filterOptions()} value={filter} onChange={setFilter} />
                ) : tab === "statement" && details && !statementLost && !noEvents ? (
                  <Segmented label={t("stmt.version")} options={[{ value: "customer", label: t("stmt.version.customer") }, { value: "technical", label: t("stmt.version.technical") }]} value={version} onChange={setVersion} />
                ) : undefined
              }
              items={[
                ...(statementLost || noEvents ? [] : [{
                  value: "transactions",
                  label: t("account.timeline"),
                  content: (
                    <section aria-label={t("account.timeline")}>
                      <EventTimeline lines={lines} applied={travelling ? shown?.eventsApplied : undefined} currency={snapshot.currency} filter={filter} onFilterChange={setFilter} toolbar={false} onOpen={setOpen} openIndex={open} />
                    </section>
                  ),
                }, {
                  value: "statement",
                  label: t("stmt.tab"),
                  content: <AccountStatement version={version} lines={lines} streamVersion={snapshot.version} currency={snapshot.currency} accountId={id} journal={journal} />,
                }]),
                {
                  value: "details",
                  label: t("account.detailsTab"),
                  content: (
                    <Description
                      label={t("account.detailsTab")}
                      items={[
                        { term: t("account.accountId"), value: snapshot.accountId, mono: true },
                        { term: t("account.currency"), value: snapshot.currency },
                        { term: t("account.status"), value: statementDown ? <Badge tone="warn" dot>{t("cash.statementDown")}</Badge> : <Badge tone={synced ? "ok" : "warn"} dot>{synced ? t("account.synced") : t("account.syncing")}</Badge> },
                        { term: t("account.events"), value: statement === "ready" ? lines.length : "–" },
                        ...(tally ? [{ term: t("journal.term"), value: <JournalTally summary={tally} currency={snapshot.currency} /> }] : []),
                        ...(opened ? [{ term: t("account.openedAt"), value: new Date(opened).toLocaleDateString(localeFor(snapshot.currency), { day: "numeric", month: "long", year: "numeric" }) }] : []),
                        { term: t("account.versionLabel"), value: snapshot.version },
                      ]}
                    />
                  ),
                },
              ]}
            />
          </div>
          <aside className="col-aside" aria-label={t("account.newOperation")}>{operation}</aside>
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
