import type { CSSProperties } from "react";
import { cn } from "./cn";

export function Skeleton({ width, height = 14, className }: { width?: number | string; height?: number | string; className?: string }) {
  const style: CSSProperties = { width, height };
  return <span className={cn("skeleton", className)} style={style} aria-hidden="true" />;
}

export function SkeletonRows({ rows = 3, label }: { rows?: number; label: string }) {
  return (
    <ul className="skeleton-rows" aria-busy="true" aria-label={label}>
      {Array.from({ length: rows }, (_, i) => (
        <li key={i} className="skeleton-row">
          <Skeleton width={40} height={40} className="skeleton-round" />
          <span className="skeleton-text"><Skeleton width="42%" height={12} /><Skeleton width="24%" height={10} /></span>
          <Skeleton width={84} height={14} />
        </li>
      ))}
    </ul>
  );
}
