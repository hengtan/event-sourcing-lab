import type { Line } from "./model";

interface Props {
  lines: readonly Line[];
  position: number;
  onChange: (position: number) => void;
}

export function TimeTravelSlider({ lines, position, onChange }: Props) {
  if (lines.length < 2) return null;
  const last = lines.length - 1;
  const current = lines[position];
  return (
    <div>
      <label className="sr" htmlFor="travel">Voltar no tempo</label>
      <input id="travel" className="slider" type="range" min={0} max={last} value={position} onChange={(e) => onChange(Number(e.target.value))} />
      <div className="travel">
        <span>{current ? new Date(current.at).toLocaleString("pt-BR") : ""}</span>
        <span>{position === last ? "agora" : `${last - position} eventos atrás`}</span>
      </div>
    </div>
  );
}
