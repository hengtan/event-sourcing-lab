import * as RadixSelect from "@radix-ui/react-select";
import { Check, ChevronDown } from "lucide-react";
import type { ReactNode } from "react";
import { cn } from "./cn";
import { FieldShell, useFieldIds } from "./Field";

export interface SelectOption {
  value: string;
  label: string;
  detail?: string;
  trailing?: ReactNode;
}

interface Props {
  label: string;
  value: string;
  onValueChange: (value: string) => void;
  options: readonly SelectOption[];
  placeholder?: string;
  hint?: ReactNode;
  error?: string;
  className?: string;
  disabled?: boolean;
}

export function Select({ label, value, onValueChange, options, placeholder, hint, error, className, disabled }: Props) {
  const ids = useFieldIds();
  const chosen = options.find((o) => o.value === value);
  return (
    <FieldShell {...ids} label={label} hint={hint} error={error} className={className}>
      <RadixSelect.Root value={value} onValueChange={onValueChange} disabled={disabled}>
        <RadixSelect.Trigger id={ids.id} className={cn("control select-trigger", error && "has-error")} aria-describedby={error ? ids.errorId : hint ? ids.hintId : undefined}>
          <span className="select-value">
            {chosen ? (
              <>
                <span className="select-main">{chosen.label}</span>
                {chosen.detail && <span className="select-detail num">{chosen.detail}</span>}
              </>
            ) : (
              <span className="select-placeholder">{placeholder}</span>
            )}
          </span>
          <RadixSelect.Icon asChild><ChevronDown size={16} aria-hidden="true" /></RadixSelect.Icon>
        </RadixSelect.Trigger>
        <RadixSelect.Portal>
          <RadixSelect.Content className="menu select-content" position="popper" sideOffset={6}>
            <RadixSelect.Viewport className="select-viewport">
              {options.map((o) => (
                <RadixSelect.Item key={o.value} value={o.value} className="menu-item select-item" textValue={o.label}>
                  <RadixSelect.ItemText>{o.label}</RadixSelect.ItemText>
                  {o.detail && <span className="select-detail num">{o.detail}</span>}
                  <RadixSelect.ItemIndicator className="select-check"><Check size={14} aria-hidden="true" /></RadixSelect.ItemIndicator>
                </RadixSelect.Item>
              ))}
            </RadixSelect.Viewport>
          </RadixSelect.Content>
        </RadixSelect.Portal>
      </RadixSelect.Root>
    </FieldShell>
  );
}
