import type { InputHTMLAttributes } from "react";

export function Switch({ label, ...rest }: { label: string } & Omit<InputHTMLAttributes<HTMLInputElement>, "type">) {
  return (
    <label className="switch-row">
      <input type="checkbox" className="switch-input" {...rest} />
      <span className="switch-track" aria-hidden="true"><span className="switch-thumb" /></span>
      <span>{label}</span>
    </label>
  );
}
