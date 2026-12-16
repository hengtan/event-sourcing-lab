import { Check, RotateCw } from "lucide-react";
import { t } from "../../lib/i18n";
import { formatMoneyExact, localeFor } from "../../lib/money";
import { Amount, Badge, Button, Description, EmptyState, Labeled, Money, Notice, Skeleton } from "../../ui";
import { describeLine } from "./describe";
import type { JournalView } from "./journal";
import { JournalStamp, JournalTally, problemText } from "./JournalStamp";
import type { Line } from "./model";
import { customerStatement, technicalStatement, type BlockState, type StatementVersion, type TechnicalBlock } from "./statementVersions";
import { maskOf } from "./useAccounts";

interface Props {
  version: StatementVersion;
  lines: readonly Line[];
  streamVersion: number;
  currency: string;
  accountId: string;
  journal: { entries?: JournalView[]; failed: boolean; reload?: () => void };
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

function CustomerStatement({ lines, streamVersion, currency }: Pick<Props, "lines" | "streamVersion" | "currency">) {
  const view = customerStatement(lines, streamVersion);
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
            const described = describeLine(line);
            const tone = line.amount < 0 ? "out" : "in";
            return (
              <li key={line.id} className="stmt-row" data-tone={tone}>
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
};

function Block({ block, currency }: { block: TechnicalBlock; currency: string }) {
  const { entry, check, line } = block;
  return (
    <li className="stmt-block" data-testid="statement-block" data-revision={block.revision} data-state={block.state}>
      <div className="stmt-block-head">
        <span className="stmt-rev num" aria-label={t("stmt.tech.revision", { revision: block.revision })}>v{String(block.revision).padStart(2, "0")}</span>
        <span className="stmt-block-what">
          <span className="evt">{block.eventType}</span>
          <span className="meta">{fullDate(block.at, currency)} · {time(block.at, currency)}{line && line.amount !== 0 ? " · " : ""}{line && line.amount !== 0 ? <Money value={line.amount} currency={currency} signed /> : null}</span>
        </span>
        {block.state === "checked" ? <JournalStamp problem={check?.problem} /> : <Badge tone={block.state === "no-postings" ? "neutral" : "warn"} data-testid="statement-block-state">{t(stateLabel[block.state])}</Badge>}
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
      {block.state === "statement-pending" && <p className="stmt-block-note">{t("stmt.tech.statementPendingText")}</p>}
      {block.state === "journal-pending" && <p className="stmt-block-note">{t("stmt.tech.journalPendingText")}</p>}
      {block.correlationId && <p className="stmt-corr"><span>{t("drawer.correlation")}</span> <code>{block.correlationId}</code></p>}
    </li>
  );
}

function TechnicalStatement({ lines, streamVersion, currency, accountId, journal }: Omit<Props, "version">) {
  if (journal.failed && !journal.entries) {
    return (
      <section className="stmt" aria-label={t("stmt.tech.label")} data-testid="statement-technical">
        <Notice tone="error">{t("stmt.tech.journalFailed")}</Notice>
        {journal.reload && <div><Button variant="secondary" size="sm" icon={RotateCw} onClick={journal.reload}>{t("stmt.tech.reload")}</Button></div>}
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
      {view.journalPending > 0 && journal.reload && <div><Button variant="secondary" size="sm" icon={RotateCw} onClick={journal.reload}>{t("stmt.tech.reload")}</Button></div>}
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
 * The account statement in two versions. The customer version is built from the statement lines alone and never renders
 * an event type, a reference, a stream version, a correlation id or a ledger account, so text copied or printed from it
 * holds nothing internal. The technical version joins each line with its journal entry and is only mounted when the
 * engineering details are on, which is also the only case in which the journal is read.
 */
export function AccountStatement(props: Props) {
  const { version, ...rest } = props;
  return version === "technical" ? <TechnicalStatement {...rest} /> : <CustomerStatement lines={rest.lines} streamVersion={rest.streamVersion} currency={rest.currency} />;
}
