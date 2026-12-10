import { stateLabel, stepsFrom } from "./model";

export function SagaTimeline({ history, running }: { history: readonly string[]; running: boolean }) {
  const steps = stepsFrom(history);
  return (
    <ol className="saga" aria-label="Etapas da saga">
      {steps.map((step) => (
        <li key={step.name} data-state={step.state}>
          <span className="saga-dot" aria-hidden="true" />
          <span className="saga-label">{step.label}</span>
          <span className="saga-state">
            {step.state === "waiting" && !running ? "Não executada" : stateLabel[step.state]}
            {step.state === "compensated" && step.wasDone ? ", depois de feito" : ""}
          </span>
        </li>
      ))}
    </ol>
  );
}
