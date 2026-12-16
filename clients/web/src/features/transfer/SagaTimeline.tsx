import { t } from "../../lib/i18n";
import { localeFor } from "../../lib/money";
import { Stepper, type StepState } from "../../ui";
import { stateLabel, stepsFrom, type TransferView } from "./model";

export const clock = (at: string, currency?: string): string =>
  new Date(at).toLocaleTimeString(localeFor(currency), { hour: "2-digit", minute: "2-digit", second: "2-digit" });

export function SagaTimeline({ history, steps: stamps, running, currency }: { history: readonly string[]; steps?: TransferView["steps"]; running: boolean; currency?: string }) {
  const steps = stepsFrom(history, stamps);
  const firstWaiting = steps.findIndex((s) => s.state === "waiting");
  const items = steps.map((step, i) => {
    const state: StepState = step.state === "waiting" && running && i === firstWaiting ? "active" : step.state;
    const text = `${step.state === "waiting" && !running ? t("transfer.notExecuted") : stateLabel(step.state)}${step.state === "compensated" && step.wasDone ? t("transfer.afterDone") : ""}`;
    return {
      key: step.name,
      label: step.label,
      state,
      status: step.at ? <><span>{text}</span><time className="num step-time" dateTime={step.at}>{clock(step.at, currency)}</time></> : text,
    };
  });
  return <Stepper items={items} label={t("transfer.sagaLabel")} />;
}
