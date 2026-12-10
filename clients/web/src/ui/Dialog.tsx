import * as RadixDialog from "@radix-ui/react-dialog";
import * as VisuallyHidden from "@radix-ui/react-visually-hidden";
import type { ReactNode } from "react";
import { cn } from "./cn";

interface Props {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  children: ReactNode;
  variant?: "dialog" | "sheet" | "palette";
  onCloseAutoFocus?: (event: Event) => void;
}

export function Dialog({ open, onOpenChange, title, children, variant = "dialog", onCloseAutoFocus }: Props) {
  return (
    <RadixDialog.Root open={open} onOpenChange={onOpenChange}>
      <RadixDialog.Portal>
        <RadixDialog.Overlay className="overlay" />
        <RadixDialog.Content className={cn("dialog", `dialog-${variant}`)} aria-describedby={undefined} onCloseAutoFocus={onCloseAutoFocus}>
          <VisuallyHidden.Root asChild><RadixDialog.Title>{title}</RadixDialog.Title></VisuallyHidden.Root>
          {children}
        </RadixDialog.Content>
      </RadixDialog.Portal>
    </RadixDialog.Root>
  );
}
