import { CircleAlert, CircleCheck, Info } from "lucide-react";
import type { ReactNode } from "react";
import { cn } from "./cn";

type NoticeTone = "error" | "ok" | "info";

const icons = { error: CircleAlert, ok: CircleCheck, info: Info } as const;

export function Notice({ tone = "info", children, className }: { tone?: NoticeTone; children: ReactNode; className?: string }) {
  const Icon = icons[tone];
  return (
    <p className={cn("notice", `notice-${tone}`, className)} role={tone === "error" ? "alert" : "status"}>
      <Icon size={16} aria-hidden="true" />
      <span>{children}</span>
    </p>
  );
}
