import { t } from "../../lib/i18n";
import { stateLabel, stepsFrom } from "./model";

export function SagaTimeline({ history, running }: { history: readonly string[]; running: boolean }) {
  const steps = stepsFrom(history);
  return (
    <ol className="saga" aria-label={t("transfer.sagaLabel")}>
      {steps.map((step) => (
        <li key={step.name} data-state={step.state}>
          <span className="saga-dot" aria-hidden="true" />
          <span className="saga-label">{step.label}</span>
          <span className="saga-state">
            {step.state === "waiting" && !running ? t("transfer.notExecuted") : stateLabel(step.state)}
            {step.state === "compensated" && step.wasDone ? t("transfer.afterDone") : ""}
          </span>
        </li>
      ))}
    </ol>
  );
}
