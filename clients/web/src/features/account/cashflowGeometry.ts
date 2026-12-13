export function niceTicks(maxCents: number): number[] {
  const maxUnits = Math.max(maxCents, 0) / 100;
  if (maxUnits <= 0) return [0, 100];
  for (let e = 0; e < 12; e++) {
    for (const m of [1, 2, 5]) {
      const step = m * 10 ** e;
      const n = Math.ceil(maxUnits / step);
      if (n <= 4) return Array.from({ length: n + 1 }, (_, i) => i * step * 100);
    }
  }
  return [0, Math.ceil(maxUnits) * 100];
}

export const COLLISION_OFFSET = 6;

export interface Separated {
  inY: number;
  outY: number;
  moved: boolean;
}

export function separateMarkers(inValue: number, outValue: number, inY: number, outY: number): Separated {
  if (Math.abs(inY - outY) >= COLLISION_OFFSET * 2) return { inY, outY, moved: false };
  const mid = (inY + outY) / 2;
  const inAbove = inValue >= outValue;
  return { inY: inAbove ? mid - COLLISION_OFFSET : mid + COLLISION_OFFSET, outY: inAbove ? mid + COLLISION_OFFSET : mid - COLLISION_OFFSET, moved: true };
}

export interface AxisPlan {
  shown: boolean[];
  bare: boolean[];
}

export function planAxis(xs: readonly number[], widths: readonly number[], selected: number, gap: number, bareWidths: readonly number[] = widths, selectedGap: number = gap): AxisPlan {
  const n = xs.length;
  const shown = new Array<boolean>(n).fill(false);
  const bare = new Array<boolean>(n).fill(false);
  if (n === 0) return { shown, bare };
  const last = n - 1;
  const sel = Math.min(Math.max(selected, 0), last);
  const width = (i: number): number => (bare[i] ? bareWidths[i]! : widths[i]!);
  let thinning = false;
  const isEdge = (i: number): boolean => i === 0 || i === last;
  const spacing = (i: number, j: number): number => (thinning && (i === sel ? !isEdge(j) : j === sel && !isEdge(i)) ? selectedGap : gap);
  const fits = (i: number, j: number): boolean => Math.abs(xs[i]! - xs[j]!) >= (width(i) + width(j)) / 2 + spacing(i, j);
  const chosen: number[] = [];
  for (const i of [...new Set([sel, last, 0])]) {
    if (chosen.every((m) => fits(i, m))) {
      chosen.push(i);
    } else if (i !== sel) {
      bare[i] = true;
      if (chosen.every((m) => fits(i, m))) chosen.push(i);
      else bare[i] = false;
    }
  }
  const picksAt = (step: number): number[] => {
    const picks: number[] = [];
    for (let i = last; i >= 0; i -= step) picks.push(i);
    return picks;
  };
  const edgeWidth = (i: number): number => (i === 0 || i === last ? bareWidths[i]! : widths[i]!);
  const regular = (picks: readonly number[]): boolean =>
    picks.every((a, k) => picks.slice(k + 1).every((b) => Math.abs(xs[a]! - xs[b]!) >= (edgeWidth(a) + edgeWidth(b)) / 2 + gap));
  let step = 1;
  while (step < n && !regular(picksAt(step))) step++;
  thinning = step > 1;
  for (const p of picksAt(step)) {
    if (chosen.includes(p)) continue;
    if (!chosen.every((m) => fits(p, m))) {
      for (const m of chosen) {
        if (m === sel || (m !== 0 && m !== last) || bare[m] || fits(p, m)) continue;
        bare[m] = true;
      }
      if (!chosen.every((m) => fits(p, m))) continue;
    }
    chosen.push(p);
  }
  for (const i of chosen) shown[i] = true;
  return { shown, bare };
}

export function planTicks(xs: readonly number[], widths: readonly number[], selected: number, gap: number): boolean[] {
  return planAxis(xs, widths, selected, gap).shown;
}
