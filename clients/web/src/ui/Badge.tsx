import type { LucideIcon } from "lucide-react";
import type { HTMLAttributes } from "react";
import { cn } from "./cn";

export type Tone = "neutral" | "ok" | "warn" | "err" | "accent";

interface Props extends HTMLAttributes<HTMLSpanElement> {
  tone?: Tone;
  icon?: LucideIcon;
  dot?: boolean;
}

export function Badge({ tone = "neutral", icon: Icon, dot, className, children, ...rest }: Props) {
  return (
    <span className={cn("badge", `badge-${tone}`, className)} {...rest}>
      {Icon && <Icon size={12} strokeWidth={2.4} aria-hidden="true" />}
      {dot && <span className="badge-dot" aria-hidden="true" />}
      {children}
    </span>
  );
}
