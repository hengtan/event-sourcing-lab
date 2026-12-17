import { t } from "../../lib/i18n";
import { Stepper, type StepState } from "../../ui";
import { clock, stepStatusText, stepsFrom, type TransferView } from "./model";

export function SagaTimeline({ history, steps: stamps, running, currency }: { history: readonly string[]; steps?: TransferView["steps"]; running: boolean; currency?: string }) {
  const steps = stepsFrom(history, stamps);
  const firstWaiting = steps.findIndex((s) => s.state === "waiting");
  const items = steps.map((step, i) => {
    const state: StepState = step.state === "waiting" && running && i === firstWaiting ? "active" : step.state;
    const text = stepStatusText(step, running);
    return {
      key: step.name,
      label: step.label,
      state,
      status: step.at ? <><span>{text}</span><time className="num step-time" dateTime={step.at}>{clock(step.at, currency)}</time></> : text,
    };
  });
  return <Stepper items={items} label={t("transfer.sagaLabel")} />;
}
