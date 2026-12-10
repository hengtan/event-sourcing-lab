import { Check, LoaderCircle, Undo2, X } from "lucide-react";
import type { ReactNode } from "react";

export type StepState = "waiting" | "active" | "done" | "failed" | "compensated";

export interface StepperItem {
  key: string;
  label: string;
  state: StepState;
  status: ReactNode;
}

function StepIcon({ state, index }: { state: StepState; index: number }) {
  if (state === "done") return <Check size={14} strokeWidth={2.6} aria-hidden="true" />;
  if (state === "failed") return <X size={14} strokeWidth={2.6} aria-hidden="true" />;
  if (state === "compensated") return <Undo2 size={13} strokeWidth={2.4} aria-hidden="true" />;
  if (state === "active") return <LoaderCircle size={14} className="spin" aria-hidden="true" />;
  return <span aria-hidden="true">{index + 1}</span>;
}

export function Stepper({ items, label }: { items: readonly StepperItem[]; label: string }) {
  return (
    <ol className="stepper" aria-label={label}>
      {items.map((item, index) => (
        <li key={item.key} className="step" data-state={item.state}>
          <span className="step-icon"><StepIcon state={item.state} index={index} /></span>
          <span className="step-label">{item.label}</span>
          <span className="step-status">{item.status}</span>
        </li>
      ))}
    </ol>
  );
}
