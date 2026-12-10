import { animate } from "motion";
import { useEffect, useRef, useState } from "react";
import { formatMoney } from "../lib/money";
import { cn } from "./cn";

type Size = "display" | "xl" | "lg" | "md";

interface Props {
  value: number;
  currency?: string;
  size?: Size;
  tick?: boolean;
  testId?: string;
  className?: string;
}

const cents = (value: number): number => Math.round(value * 100);

const motionAllowed = (): boolean => typeof window.matchMedia === "function" && !window.matchMedia("(prefers-reduced-motion: reduce)").matches;

export function splitCents(text: string): { main: string; cents?: string } {
  const match = /^(.*?)([.,]\d{2})$/.exec(text);
  return match ? { main: match[1] ?? text, cents: match[2] } : { main: text };
}

function useTicked(value: number, enabled: boolean): number {
  const [tick, setTick] = useState<number>();
  const from = useRef(value);
  useEffect(() => {
    const start = cents(from.current);
    const end = cents(value);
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

export function Amount({ value, currency, size = "md", tick = false, testId, className }: Props) {
  const shown = useTicked(value, tick);
  const final = formatMoney(value, currency);
  const { main, cents: decimals } = splitCents(formatMoney(shown, currency));
  return (
    <>
      <span className={cn("amount-fig num", `amount-${size}`, className)} data-testid={testId} aria-hidden={tick ? true : undefined}>
        {main}
        {decimals && <span className="cents">{decimals}</span>}
      </span>
      {tick && <span className="sr" aria-live="polite">{final}</span>}
    </>
  );
}
