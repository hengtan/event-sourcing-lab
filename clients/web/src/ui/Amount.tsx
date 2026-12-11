import { animate } from "motion";
import { useEffect, useRef, useState } from "react";
import { formatMoney, moneyParts, toCents } from "../lib/money";
import { cn } from "./cn";

type Size = "display" | "xl" | "lg" | "md" | "sm";
export type AmountTone = "neutral" | "in" | "out";

interface Props {
  value: number;
  currency?: string;
  size?: Size;
  tick?: boolean;
  signed?: boolean;
  tone?: AmountTone;
  testId?: string;
  className?: string;
}

const motionAllowed = (): boolean => typeof window.matchMedia === "function" && !window.matchMedia("(prefers-reduced-motion: reduce)").matches;

export function splitCents(text: string): { main: string; cents?: string } {
  const match = /^(.*?)([.,]\d{2})$/.exec(text);
  return match ? { main: match[1] ?? text, cents: match[2] } : { main: text };
}

function useTicked(value: number, enabled: boolean): number {
  const [tick, setTick] = useState<number>();
  const from = useRef(value);
  useEffect(() => {
    const start = toCents(from.current);
    const end = toCents(value);
    from.current = value;
    if (!enabled || !motionAllowed() || start === end) {
      setTick(undefined);
      return;
    }
    const controls = animate(0, 1, {
      duration: 0.5,
      ease: [0.22, 1, 0.36, 1],
      onUpdate: (p) => setTick(Math.round(start + (end - start) * p) / 100),
      onComplete: () => setTick(undefined),
    });
    return () => controls.stop();
  }, [value, enabled]);
  return tick ?? value;
}

export function Amount({ value, currency, size = "md", tick = false, signed = false, tone, testId, className }: Props) {
  const shown = useTicked(value, tick);
  const direction: AmountTone = tone ?? (signed ? (value < 0 ? "out" : value > 0 ? "in" : "neutral") : "neutral");
  const magnitude = signed ? Math.abs(shown) : shown;
  const final = signed ? `${value < 0 ? "−" : "+"}${formatMoney(Math.abs(value), currency)}` : formatMoney(value, currency);
  const sign = signed && value !== 0 ? (value < 0 ? "−" : "+") : "";
  return (
    <>
      <span className={cn("amount-fig money", `amount-${size}`, className)} data-tone={direction} data-sign={direction === "neutral" ? undefined : direction} data-testid={testId} aria-hidden={tick ? true : undefined}>
        {sign && <span className="sg">{sign}</span>}
        {moneyParts(magnitude, currency).map((p, i) =>
          p.kind === "currency" ? <span key={i} className="cu" data-side={p.side} data-spaced={p.spaced ? "true" : undefined}>{p.text}</span> : p.kind === "cents" ? <span key={i} className="ce">{p.text}</span> : p.text,
        )}
      </span>
      {tick && <span className="sr" aria-live="polite">{final}</span>}
    </>
  );
}
