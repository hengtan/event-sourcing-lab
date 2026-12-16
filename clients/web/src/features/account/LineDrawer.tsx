import { Check, ChevronDown, ChevronUp, Fingerprint, ExternalLink } from "lucide-react";
import { useState } from "react";
import { useDetailsShown } from "../../lib/claims";
import { t } from "../../lib/i18n";
import { formatMoneyExact, localeFor } from "../../lib/money";
import { jaegerUrl, traceUrl } from "../../lib/lab";
import { Amount, Badge, Description, Money, Sheet, Skeleton } from "../../ui";
import { describeLine } from "./describe";
import { checkJournal, type JournalView } from "./journal";
import { JournalStamp, problemText } from "./JournalStamp";
import type { Line } from "./model";
import { maskOf } from "./useAccounts";

interface Props {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  line?: Line;
  balance?: number;
  currency: string;
  accountId: string;
  entry?: JournalView;
  journalLoading: boolean;
}

export function LineDrawer({ open, onOpenChange, line, balance, currency, accountId, entry, journalLoading }: Props) {
  const details = useDetailsShown();
  const [proof, setProof] = useState(true);
  if (!line) return null;
  const view = describeLine(line);
  const Icon = view.icon;
  const when = new Date(line.at).toLocaleString(localeFor(currency), { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" }).replace(/\./g, "");
  const check = entry ? checkJournal(entry, { accountId, amount: line.amount }) : undefined;
  const correlationId = line.correlationId ?? entry?.correlationId ?? undefined;
  const eventType = line.eventType || entry?.eventType;
  const revision = line.revision ?? entry?.revision;
  const trace = correlationId ? traceUrl(correlationId) : `${jaegerUrl}/search?service=Lab.Accounts.Api`;

  return (
    <Sheet open={open} onOpenChange={onOpenChange} title={t("drawer.title")} variant="drawer" testId="line-drawer">
      <div className="drawer-who">
        <span className="glyph">{Icon && <Icon size={16} aria-hidden="true" />}</span>
        <div className="drawer-who-text">
          <span className="drawer-name">{view.title}</span>
          {view.subtitle && view.subtitle !== view.title && <span className="drawer-sub">{view.subtitle}</span>}
        </div>
      </div>
      <div className="drawer-amount">
        {line.amount === 0 ? <Amount value={0} currency={currency} size="display" /> : <Amount value={line.amount} currency={currency} size="display" signed />}
      </div>
      <Description
        items={[
          { term: t("drawer.date"), value: when },
          { term: t("drawer.status"), value: <Badge tone="accent" dot>{t("drawer.done")}</Badge> },
          ...(balance === undefined ? [] : [{ term: t("drawer.balanceAfter"), value: <Amount value={balance} currency={currency} size="md" /> }]),
        ]}
      />
      {details && (
        <section className="disclosure" aria-label={t("drawer.proof")}>
          <button type="button" className="disclosure-head" aria-expanded={proof} onClick={() => setProof((v) => !v)}>
            <Fingerprint size={16} aria-hidden="true" />
            {t("drawer.proof")}
            <span className="c3">{t("drawer.proofFor")}</span>
            {proof ? <ChevronUp size={16} aria-hidden="true" /> : <ChevronDown size={16} aria-hidden="true" />}
          </button>
          {proof && (
            <div className="proof">
              <p className="proof-lead">{t("drawer.proofLead")}</p>
              <dl className="pk-list">
                <div className="pk-row"><dt>{t("drawer.kind")}</dt><dd><span className="evt" data-testid="drawer-event-type">{eventType}</span></dd></div>
                {revision !== undefined && revision !== null ? <div className="pk-row"><dt>{t("drawer.revision")}</dt><dd className="num">{revision}</dd></div> : null}
                <div className="pk"><dt>{t("drawer.aggregate")}</dt><dd>{accountId}</dd></div>
                {line.counterpartyAccountId && <div className="pk"><dt>{t("drawer.counterparty")}</dt><dd>{line.counterpartyAccountId}</dd></div>}
                {correlationId && <div className="pk"><dt>{t("drawer.correlation")}</dt><dd data-testid="drawer-correlation">{correlationId}</dd></div>}
                {line.reference && <div className="pk"><dt>{t("drawer.reference")}</dt><dd>{line.reference}</dd></div>}
                <div className="pk-row"><dt>{t("drawer.trace")}</dt><dd><a className="link" href={trace} target="_blank" rel="noopener noreferrer">{correlationId ? t("drawer.traceThis") : t("drawer.traceSearch")}<ExternalLink size={14} aria-hidden="true" /></a></dd></div>
              </dl>
              <div className="ledger">
                <div className="ledger-head">
                  <h3 className="ledger-t">{t("drawer.ledger")}</h3>
                  {check && <JournalStamp problem={check.problem} />}
                </div>
                {entry && check ? (
                  <>
                    {entry.postings.map((p, i) => (
                      <div key={`${p.ledger}-${i}`} className="lg">
                        <span className={p.debit > 0 ? "side-t lg-d" : "side-t lg-c"}>{p.debit > 0 ? t("drawer.debit") : t("drawer.credit")}</span>
                        <span className="lg-name">{p.ledgerName}{p.accountId ? ` ${maskOf(p.accountId)}` : ""}</span>
                        <span className="num"><Money value={p.debit > 0 ? p.debit : p.credit} currency={currency} /></span>
                      </div>
                    ))}
                    <div className="lg-sum">
                      <span>{t("drawer.debitsMinusCredits")}</span>
                      <b data-off={check.difference === 0 ? undefined : "true"}>
                        {check.difference === 0 ? <><Check size={14} aria-hidden="true" /><Money value={0} currency={currency} /></> : <span className="num">{formatMoneyExact(check.difference, currency)}</span>}
                      </b>
                    </div>
                    {check.problem && <p className="lg-problem" data-testid="journal-problem">{problemText(check.problem, check.difference, currency)}</p>}
                  </>
                ) : journalLoading ? (
                  <Skeleton height={32} />
                ) : (
                  <p className="drawer-sub">{t("drawer.noLedger")}</p>
                )}
              </div>
            </div>
          )}
        </section>
      )}
    </Sheet>
  );
}
