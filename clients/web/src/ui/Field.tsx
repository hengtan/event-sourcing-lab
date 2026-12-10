import { useId, type InputHTMLAttributes, type ReactNode, type TextareaHTMLAttributes } from "react";
import { forwardRef } from "react";
import { cn } from "./cn";

interface FieldShellProps {
  label: string;
  hint?: ReactNode;
  error?: string;
  className?: string;
  hideLabel?: boolean;
}

export function useFieldIds() {
  const id = useId();
  return { id, hintId: `${id}-hint`, errorId: `${id}-error` };
}

export function FieldShell({ label, hint, error, className, hideLabel, id, hintId, errorId, children }: FieldShellProps & { id: string; hintId: string; errorId: string; children: ReactNode }) {
  return (
    <div className={cn("field", className)}>
      <label className={cn("field-label", hideLabel && "sr")} htmlFor={id}>{label}</label>
      {children}
      {hint && !error && <p className="field-hint" id={hintId}>{hint}</p>}
      {error && <p className="field-error" id={errorId}>{error}</p>}
    </div>
  );
}

export interface InputProps extends InputHTMLAttributes<HTMLInputElement>, FieldShellProps {
  prefixText?: string;
  suffixText?: string;
}

export const Input = forwardRef<HTMLInputElement, InputProps>(function Input({ label, hint, error, className, hideLabel, prefixText, suffixText, ...rest }, ref) {
  const ids = useFieldIds();
  const describedBy = error ? ids.errorId : hint ? ids.hintId : undefined;
  return (
    <FieldShell {...ids} label={label} hint={hint} error={error} className={className} hideLabel={hideLabel}>
      <div className={cn("control", error && "has-error")}>
        {prefixText && <span className="control-prefix" aria-hidden="true">{prefixText}</span>}
        <input ref={ref} id={ids.id} className="control-input" aria-invalid={error ? true : undefined} aria-describedby={describedBy} {...rest} />
        {suffixText && <span className="control-prefix" aria-hidden="true">{suffixText}</span>}
      </div>
    </FieldShell>
  );
});

export interface TextareaProps extends TextareaHTMLAttributes<HTMLTextAreaElement>, FieldShellProps {}

export const Textarea = forwardRef<HTMLTextAreaElement, TextareaProps>(function Textarea({ label, hint, error, className, hideLabel, ...rest }, ref) {
  const ids = useFieldIds();
  return (
    <FieldShell {...ids} label={label} hint={hint} error={error} className={className} hideLabel={hideLabel}>
      <div className={cn("control control-area", error && "has-error")}>
        <textarea ref={ref} id={ids.id} className="control-input" aria-invalid={error ? true : undefined} {...rest} />
      </div>
    </FieldShell>
  );
});

export interface MoneyInputProps extends Omit<InputProps, "prefixText" | "suffixText" | "inputMode" | "size"> {
  currency?: string;
  suffixCode?: string;
  large?: boolean;
}

export const MoneyInput = forwardRef<HTMLInputElement, MoneyInputProps>(function MoneyInput({ currency, suffixCode, large, className, ...rest }, ref) {
  return <Input ref={ref} inputMode="decimal" autoComplete="off" prefixText={currency} suffixText={suffixCode} className={cn(large && "field-large", className)} {...rest} />;
});
