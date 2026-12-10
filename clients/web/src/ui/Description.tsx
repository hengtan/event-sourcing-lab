import type { ReactNode } from "react";
import { cn } from "./cn";

export function Description({ items, label }: { items: readonly { term: string; value: ReactNode; mono?: boolean }[]; label?: string }) {
  return (
    <dl className="kv" aria-label={label}>
      {items.map((i) => (
        <div key={i.term} className="kv-row">
          <dt>{i.term}</dt>
          <dd className={cn(i.mono && "mono")}>{i.value}</dd>
        </div>
      ))}
    </dl>
  );
}

export function StatStrip({ items, label }: { items: readonly { label: string; value: ReactNode; alert?: boolean }[]; label: string }) {
  return (
    <section className="stats" aria-label={label}>
      {items.map((i) => (
        <div key={i.label} className="stat" data-alert={i.alert ? "true" : undefined}>
          <span className="stat-value num">{i.value}</span>
          <span className="stat-label">{i.label}</span>
        </div>
      ))}
    </section>
  );
}
