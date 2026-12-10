import { History } from "lucide-react";
import { t } from "../../lib/i18n";
import { localeFor } from "../../lib/money";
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
    <details className="travel-box">
      <summary><History size={16} aria-hidden="true" />{t("travel.summary")}</summary>
      <div className="travel-body">
        <label className="sr" htmlFor="travel">{t("travel.label")}</label>
        <input id="travel" className="slider" type="range" min={0} max={last} value={position} onChange={(e) => onChange(Number(e.target.value))} />
        <div className="travel">
          <span>{current ? new Date(current.at).toLocaleString(localeFor()) : ""}</span>
          <span>{position === last ? t("travel.now") : t("travel.back", { count: last - position })}</span>
        </div>
      </div>
    </details>
  );
}
