import { Check, RotateCw, TriangleAlert } from "lucide-react";
import { t } from "../../lib/i18n";
import { formatMoneyExact, localeFor } from "../../lib/money";
import { Amount, Badge, Button, Description, EmptyState, Labeled, Money, Notice, Skeleton } from "../../ui";
import { describeKind } from "./describe";
import type { JournalView } from "./journal";
import { JournalStamp, JournalTally, problemText } from "./JournalStamp";
import type { Line } from "./model";
import { customerStatement, technicalStatement, type BlockState, type CustomerStatement as CustomerView, type StatementVersion, type TechnicalBlock } from "./statementVersions";
import { maskOf } from "./useAccounts";

interface Props {
  version: StatementVersion;
  lines: readonly Line[];
  streamVersion: number;
  currency: string;
  accountId: string;
  journal: { entries?: JournalView[]; failed: boolean; reload?: () => void; reloading?: boolean };
}

const fullDate = (at: string, currency: string): string =>
  new Date(at).toLocaleDateString(localeFor(currency), { day: "numeric", month: "short", year: "numeric" }).replace(/\./g, "");

const shortDate = (at: string, currency: string): string =>
  new Date(at).toLocaleDateString(localeFor(currency), { day: "numeric", month: "short" }).replace(/\./g, "");

const periodStart = (from: string, to: string, currency: string): string =>
  new Date(from).getFullYear() === new Date(to).getFullYear() ? shortDate(from, currency) : fullDate(from, currency);

const time = (at: string, currency: string): string =>
  new Date(at).toLocaleTimeString(localeFor(currency), { hour: "2-digit", minute: "2-digit", second: "2-digit" });

const count = (n: number, one: Parameters<typeof t>[0], many: Parameters<typeof t>[0]): string => t(n === 1 ? one : many, { count: n });

function CustomerStatement({ view, currency }: { view: CustomerView; currency: string }) {
  const period = view.from && view.to ? t("stmt.period", { from: periodStart(view.from, view.to, currency), to: fullDate(view.to, currency) }) : "–";
  return (
    <section className="stmt" aria-label={t("stmt.customer.label")} data-testid="statement-customer">
      <p className="stmt-lead">{t("stmt.customer.lead")}</p>
      {view.pending > 0 && (
        <Notice tone="info" className="stmt-pending">
          <span data-testid="statement-pending">{count(view.pending, "stmt.customer.pendingOne", "stmt.customer.pendingMany")}</span>
        </Notice>
      )}
      <dl className="stmt-sum" aria-label={t("stmt.summary")}>
        <div className="stmt-sum-item stmt-sum-period">
          <dt>{t("stmt.periodTerm")}</dt>
          <dd>{period}</dd>
        </div>
        <div className="stmt-sum-item" data-tone="in">
          <dt>{t("statement.in")}</dt>
          <dd className="num"><Money value={view.inflow} currency={currency} signed /></dd>
        </div>
        <div className="stmt-sum-item" data-tone="out">
          <dt>{t("statement.out")}</dt>
          <dd className="num"><Money value={view.outflow} currency={currency} signed={view.outflow !== 0} /></dd>
        </div>
        <div className="stmt-sum-item">
          <dt>{t("stmt.closing")}</dt>
          <dd className="num" data-testid="statement-closing"><Money value={view.closing} currency={currency} /></dd>
        </div>
      </dl>
      {view.rows.length === 0 ? (
        <EmptyState title={t("statement.firstRun")} />
      ) : (
        <ol className="stmt-rows" aria-label={t("stmt.customer.movements")}>
          {view.rows.map(({ line, balance }) => {
            const described = describeKind(line.kind, line.merchant, line.counterparty);
            const tone = line.amount < 0 ? "out" : "in";
            return (
              <li key={line.key} className="stmt-row" data-tone={tone}>
                <time className="stmt-date" dateTime={line.at}>{shortDate(line.at, currency)}</time>
                <span className="what">
                  <span className="kind">{described.title}</span>
                  <span className="meta"><span className="stmt-date-sm">{shortDate(line.at, currency)}{described.subtitle ? " · " : ""}</span>{described.subtitle ?? ""}</span>
                </span>
                <span className="figures">
                  <span className="amount"><Amount value={line.amount} currency={currency} size="md" signed /></span>
                  <span className="balance num"><Labeled template={(slot) => t("statement.balance", { amount: slot })}><Money value={balance} currency={currency} /></Labeled></span>
                </span>
              </li>
            );
          })}
        </ol>
      )}
    </section>
  );
}

const stateLabel: Record<Exclude<BlockState, "checked">, Parameters<typeof t>[0]> = {
  "no-postings": "stmt.tech.noPostings",
  "journal-pending": "stmt.tech.journalPending",
  "statement-pending": "stmt.tech.statementPending",
  "journal-gap": "journal.off",
  "statement-gap": "journal.off",
  unpaired: "stmt.tech.unpaired",
};

const stateNote: Partial<Record<BlockState, Parameters<typeof t>[0]>> = {
  "journal-pending": "stmt.tech.journalPendingText",
  "statement-pending": "stmt.tech.statementPendingText",
  "journal-gap": "stmt.tech.journalGapText",
  "statement-gap": "stmt.tech.statementGapText",
};

const noteOf = (block: TechnicalBlock): Parameters<typeof t>[0] | undefined =>
  block.state === "unpaired" ? (block.line ? "stmt.tech.unpairedLineText" : "stmt.tech.unpairedEntryText") : stateNote[block.state];

const isGap = (state: BlockState): boolean => state === "journal-gap" || state === "statement-gap";

function StateBadge({ state }: { state: Exclude<BlockState, "checked"> }) {
  if (isGap(state)) return <Badge tone="err" icon={TriangleAlert} data-testid="statement-block-state">{t(stateLabel[state])}</Badge>;
  return <Badge tone={state === "no-postings" || state === "unpaired" ? "neutral" : "warn"} data-testid="statement-block-state">{t(stateLabel[state])}</Badge>;
}

function Block({ block, currency }: { block: TechnicalBlock; currency: string }) {
  const { entry, check, line } = block;
  const note = noteOf(block);
  return (
    <li className="stmt-block" data-testid="statement-block" data-revision={block.legacy ? undefined : block.revision} data-state={block.state}>
      <div className="stmt-block-head">
        {block.legacy ? (
          <span className="stmt-rev num" aria-label={t("stmt.tech.revisionUnknown")}>v–</span>
        ) : (
          <span className="stmt-rev num" aria-label={t("stmt.tech.revision", { revision: block.revision })}>v{String(block.revision).padStart(2, "0")}</span>
        )}
        <span className="stmt-block-what">
          <span className="evt">{block.eventType}</span>
          <span className="meta">{fullDate(block.at, currency)} · {time(block.at, currency)}{line && line.amount !== 0 ? " · " : ""}{line && line.amount !== 0 ? <Money value={line.amount} currency={currency} signed /> : null}</span>
        </span>
        {block.state === "checked" ? <JournalStamp problem={check?.problem} /> : <StateBadge state={block.state} />}
      </div>
      {entry && check && (
        <div className="stmt-postings">
          {entry.postings.map((p, i) => (
            <div key={`${p.ledger}-${i}`} className="lg">
              <span className={p.debit > 0 ? "side-t lg-d" : "side-t lg-c"}>{p.debit > 0 ? t("drawer.debit") : t("drawer.credit")}</span>
              <span className="lg-name"><span className="stmt-ledger">{p.ledger}</span> {p.ledgerName}{p.accountId ? ` ${maskOf(p.accountId)}` : ""}</span>
              <span className="num"><Money value={p.debit > 0 ? p.debit : p.credit} currency={currency} /></span>
            </div>
          ))}
          <div className="lg-sum">
            <span>{t("drawer.debitsMinusCredits")}</span>
            <b data-off={check.difference === 0 ? undefined : "true"}>
              {check.difference === 0 ? <><Check size={14} aria-hidden="true" /><Money value={0} currency={currency} /></> : <span className="num">{formatMoneyExact(check.difference, currency)}</span>}
            </b>
          </div>
          {check.problem && <p className="lg-problem" data-testid="statement-block-problem">{problemText(check.problem, check.difference, currency)}</p>}
        </div>
      )}
      {note && <p className="stmt-block-note">{t(note)}</p>}
      {block.correlationId && <p className="stmt-corr"><span>{t("drawer.correlation")}</span> <code>{block.correlationId}</code></p>}
    </li>
  );
}

function TechnicalStatement({ lines, streamVersion, currency, accountId, journal }: Omit<Props, "version">) {
  if (journal.failed && !journal.entries) {
    return (
      <section className="stmt" aria-label={t("stmt.tech.label")} data-testid="statement-technical">
        <Notice tone="error">{t("stmt.tech.journalFailed")}</Notice>
        {journal.reload && <div><Button variant="secondary" size="sm" icon={RotateCw} loading={journal.reloading} onClick={journal.reload}>{t("stmt.tech.reload")}</Button></div>}
      </section>
    );
  }
  if (!journal.entries) {
    return (
      <section className="stmt" aria-label={t("stmt.tech.label")} data-testid="statement-technical" aria-busy="true">
        <Skeleton height={120} />
      </section>
    );
  }
  const view = technicalStatement(lines, journal.entries, accountId, streamVersion);
  return (
    <section className="stmt" aria-label={t("stmt.tech.label")} data-testid="statement-technical">
      <p className="stmt-lead">{t("stmt.tech.lead")}</p>
      {view.gaps > 0 && (
        <Notice tone="error" className="stmt-pending">
          <span data-testid="statement-gaps">{count(view.gaps, "stmt.tech.gapOne", "stmt.tech.gapMany")}</span>
        </Notice>
      )}
      {view.statementPending > 0 && (
        <Notice tone="info" className="stmt-pending">
          <span data-testid="statement-pending">{count(view.statementPending, "stmt.tech.behindOne", "stmt.tech.behindMany")}</span>
        </Notice>
      )}
      {view.journalPending > 0 && (
        <Notice tone="info" className="stmt-pending">
          <span data-testid="journal-pending">{count(view.journalPending, "stmt.tech.journalBehindOne", "stmt.tech.journalBehindMany")}</span>
        </Notice>
      )}
      {view.journalPending > 0 && journal.reload && <div><Button variant="secondary" size="sm" icon={RotateCw} loading={journal.reloading} onClick={journal.reload}>{t("stmt.tech.reload")}</Button></div>}
      {view.unpaired > 0 && (
        <Notice tone="info" className="stmt-pending">
          <span data-testid="statement-unpaired">{count(view.unpaired, "stmt.tech.unpairedOne", "stmt.tech.unpairedMany")}</span>
        </Notice>
      )}
      <Description
        label={t("stmt.tech.facts")}
        items={[
          { term: t("stmt.tech.streamVersion"), value: streamVersion },
          { term: t("stmt.tech.lines"), value: lines.length },
          { term: t("stmt.tech.entries"), value: journal.entries.length },
          { term: t("stmt.tech.totalDebits"), value: <span data-testid="statement-debits"><Money value={view.debit} currency={currency} /></span> },
          { term: t("stmt.tech.totalCredits"), value: <span data-testid="statement-credits"><Money value={view.credit} currency={currency} /></span> },
          ...(view.summary.total > 0 ? [{ term: t("journal.term"), value: <JournalTally summary={view.summary} currency={currency} /> }] : []),
        ]}
      />
      <ol className="stmt-blocks" aria-label={t("stmt.tech.blocks")}>
        {view.blocks.map((block) => <Block key={block.id} block={block} currency={currency} />)}
      </ol>
    </section>
  );
}

/**
 * The account statement in two versions. The customer version is built from the statement lines alone, and the lines
 * are projected down to `CustomerLine` before it is drawn, so the component that draws it never receives an event type,
 * a reference, a stream version, a correlation id, a full account id or a ledger account, and text copied or printed
 * from it holds nothing internal. The technical version joins each line with its journal entry and is only mounted when the
 * engineering details are on, which is also the only case in which the journal is read.
 */
export function AccountStatement(props: Props) {
  const { version, ...rest } = props;
  return version === "technical" ? <TechnicalStatement {...rest} /> : <CustomerStatement view={customerStatement(rest.lines, rest.streamVersion)} currency={rest.currency} />;
}
