import { t } from "../../lib/i18n";
import { Stepper, type StepState } from "../../ui";
import { stateLabel, stepsFrom } from "./model";

export function SagaTimeline({ history, running }: { history: readonly string[]; running: boolean }) {
  const steps = stepsFrom(history);
  const firstWaiting = steps.findIndex((s) => s.state === "waiting");
  const items = steps.map((step, i) => {
    const state: StepState = step.state === "waiting" && running && i === firstWaiting ? "active" : step.state;
    return {
      key: step.name,
      label: step.label,
      state,
      status: `${step.state === "waiting" && !running ? t("transfer.notExecuted") : stateLabel(step.state)}${step.state === "compensated" && step.wasDone ? t("transfer.afterDone") : ""}`,
    };
  });
  return <Stepper items={items} label={t("transfer.sagaLabel")} />;
}
