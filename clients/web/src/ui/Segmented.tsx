import { cn } from "./cn";

export interface SegmentOption<T extends string> {
  value: T;
  label: string;
}

interface Props<T extends string> {
  label: string;
  options: readonly SegmentOption<T>[];
  value: T;
  onChange: (value: T) => void;
  className?: string;
  fill?: boolean;
}

export function Segmented<T extends string>({ label, options, value, onChange, className, fill }: Props<T>) {
  return (
    <div className={cn("segmented", fill && "segmented-fill", className)} role="group" aria-label={label}>
      {options.map((o) => (
        <button key={o.value} type="button" className="segmented-item" aria-pressed={value === o.value} onClick={() => onChange(o.value)}>
          {o.label}
        </button>
      ))}
    </div>
  );
}
