import { animate } from "motion";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { compactMoneyParts, formatMoney, moneyParts, toCents } from "../lib/money";
import { cn } from "./cn";

type Size = "display" | "xl" | "lg" | "md" | "sm" | "inline";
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

function Figure({ magnitude, currency, compact = false }: { magnitude: number; currency?: string; compact?: boolean }) {
  return (compact ? compactMoneyParts(magnitude, currency) : moneyParts(magnitude, currency)).map((p, i) =>
    p.kind === "currency" ? <span key={i} className="cu" data-side={p.side} data-spaced={p.spaced ? "true" : undefined}>{p.text}</span> : p.kind === "cents" ? <span key={i} className="ce">{p.text}</span> : p.text,
  );
}

export function Money({ value, currency, signed = false }: { value: number; currency?: string; signed?: boolean }) {
  const sign = signed && value !== 0 ? (value < 0 ? "−" : "+") : "";
  return (
    <span className="money-fig money amount-inline">
      {sign && <span className="sg">{sign}</span>}
      <Figure magnitude={signed ? Math.abs(value) : value} currency={currency} />
    </span>
  );
}

export function CompactMoney({ value, currency, signed = false, className }: { value: number; currency?: string; signed?: boolean; className?: string }) {
  const sign = signed && value !== 0 ? (value < 0 ? "−" : "+") : "";
  return (
    <span className={cn("money-fig money amount-inline", className)}>
      {sign && <span className="sg">{sign}</span>}
      <Figure magnitude={signed ? Math.abs(value) : value} currency={currency} compact />
    </span>
  );
}

const SLOT = "\u0001";

export function Labeled({ template, children }: { template: (slot: string) => string; children: ReactNode }) {
  const [before = "", after = ""] = template(SLOT).split(SLOT);
  return (
    <>
      {before}
      {children}
      {after}
    </>
  );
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
        <Figure magnitude={magnitude} currency={currency} />
      </span>
      {tick && <span className="sr" aria-live="polite">{final}</span>}
    </>
  );
}
