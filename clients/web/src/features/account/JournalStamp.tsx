import { Check, TriangleAlert } from "lucide-react";
import { t } from "../../lib/i18n";
import { formatMoneyExact } from "../../lib/money";
import { Badge } from "../../ui";
import type { JournalProblem, JournalSummary } from "./journal";

export const problemText = (problem: JournalProblem, difference: number, currency: string): string =>
  problem === "difference" ? t("journal.problem.difference", { amount: formatMoneyExact(Math.abs(difference), currency) }) : t(`journal.problem.${problem}`);

export function JournalStamp({ problem }: { problem?: JournalProblem }) {
  return problem ? (
    <Badge tone="err" icon={TriangleAlert} data-testid="journal-stamp" data-problem={problem}>{t("journal.off")}</Badge>
  ) : (
    <Badge tone="ok" icon={Check} data-testid="journal-stamp" data-problem="none">{t("journal.ok")}</Badge>
  );
}

function tallyText(balanced: number, total: number): string {
  if (total === 1) return balanced === 1 ? t("journal.single.ok") : t("journal.single.off");
  return balanced === 1 ? t("journal.countOne", { total }) : t("journal.count", { balanced, total });
}

export function JournalTally({ summary, currency }: { summary: JournalSummary; currency: string }) {
  const { total, balanced, first } = summary;
  return (
    <span className="journal-tally" data-testid="journal-tally" data-balanced={balanced} data-total={total}>
      <Badge tone={first ? "err" : "ok"} icon={first ? TriangleAlert : Check}>{tallyText(balanced, total)}</Badge>
      {first && <span className="journal-why">{t("journal.firstProblem", { revision: first.revision, problem: problemText(first.problem, first.difference, currency) })}</span>}
    </span>
  );
}
