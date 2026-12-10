import { area, curveMonotoneX, line } from "d3-shape";
import { scaleLinear } from "d3-scale";
import { extent } from "d3-array";
import { useId } from "react";

interface Props {
  values: readonly number[];
  width?: number;
  height?: number;
}

export function Sparkline({ values, width = 96, height = 32 }: Props) {
  const id = useId();
  if (values.length < 2) return null;
  const [lo = 0, hi = 0] = extent(values);
  const pad = 3;
  const x = scaleLinear().domain([0, values.length - 1]).range([pad, width - pad]);
  const y = scaleLinear().domain(lo === hi ? [lo - 1, hi + 1] : [lo, hi]).range([height - pad, pad]);
  const points = values.map((v, i) => [x(i), y(v)] as [number, number]);
  const stroke = line<[number, number]>().curve(curveMonotoneX)(points) ?? "";
  const fill = area<[number, number]>().curve(curveMonotoneX).x((p) => p[0]).y0(height).y1((p) => p[1])(points) ?? "";
  const end = points[points.length - 1]!;
  return (
    <svg className="spark" width={width} height={height} viewBox={`0 0 ${width} ${height}`} aria-hidden="true" focusable="false">
      <defs>
        <linearGradient id={`${id}-g`} x1="0" x2="0" y1="0" y2="1">
          <stop offset="0" className="spark-stop" />
          <stop offset="1" className="spark-stop spark-stop-end" />
        </linearGradient>
      </defs>
      <path d={fill} fill={`url(#${id}-g)`} />
      <path d={stroke} className="spark-line" fill="none" />
      <circle cx={end[0]} cy={end[1]} r={2.5} className="spark-dot" />
    </svg>
  );
}
