import { ExternalLink } from "lucide-react";
import { t } from "../../lib/i18n";
import { traceUrl } from "../../lib/lab";
import { CopyButton, Sheet } from "../../ui";
import { clock } from "./SagaTimeline";
import { logRows, type TransferView } from "./model";

interface Props {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  history: readonly string[];
  steps?: TransferView["steps"];
  correlationId?: string | null;
  currency?: string;
  onCloseAutoFocus?: (event: Event) => void;
}

export function SagaLog({ open, onOpenChange, history, steps, correlationId, currency, onCloseAutoFocus }: Props) {
  const rows = logRows(history, steps);
  return (
    <Sheet open={open} onOpenChange={onOpenChange} title={t("transfer.logTitle")} subtitle={t("transfer.logLead")} testId="saga-log" onCloseAutoFocus={onCloseAutoFocus}>
      <ol className="saga-log" aria-label={t("transfer.logEntries")}>
        {rows.map((row, index) => (
          <li key={`${index}:${row.entry}`}>
            <div className="saga-log-row">
              <span className="saga-log-what">
                <code className="mono" data-testid="saga-log-entry">{row.entry}</code>
                <span className="saga-log-label">{row.label}</span>
              </span>
              {row.at && <time className="num step-time" dateTime={row.at}>{clock(row.at, currency)}</time>}
            </div>
          </li>
        ))}
      </ol>
      {correlationId && (
        <dl className="pk-list saga-log-ids">
          <div className="pk">
            <dt>{t("drawer.correlation")}</dt>
            <dd className="saga-log-id"><span data-testid="saga-log-correlation">{correlationId}</span><CopyButton value={correlationId} label={t("transfer.copyCorrelation")} /></dd>
          </div>
          <div className="pk-row">
            <dt>{t("drawer.trace")}</dt>
            <dd><a className="link" href={traceUrl(correlationId)} target="_blank" rel="noopener noreferrer">{t("drawer.traceThis")}<ExternalLink size={14} aria-hidden="true" /></a></dd>
          </div>
        </dl>
      )}
    </Sheet>
  );
}
