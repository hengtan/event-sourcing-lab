import * as RadixDialog from "@radix-ui/react-dialog";
import { X } from "lucide-react";
import type { ReactNode } from "react";
import { t } from "../lib/i18n";
import { cn } from "./cn";
import { IconButton } from "./Button";

interface Props {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  subtitle?: string;
  variant?: "side" | "drawer";
  footer?: ReactNode;
  children: ReactNode;
  onCloseAutoFocus?: (event: Event) => void;
  testId?: string;
}

export function Sheet({ open, onOpenChange, title, subtitle, variant = "side", footer, children, onCloseAutoFocus, testId }: Props) {
  return (
    <RadixDialog.Root open={open} onOpenChange={onOpenChange}>
      <RadixDialog.Portal>
        <RadixDialog.Overlay className={cn("overlay", variant === "drawer" && "overlay-clear")} />
        <RadixDialog.Content className={cn("dialog", `dialog-${variant}`)} {...(subtitle ? {} : { "aria-describedby": undefined })} data-testid={testId} onCloseAutoFocus={onCloseAutoFocus}>
          <div className="panel-body">
            <div className="panel-head">
              <div>
                <RadixDialog.Title className="panel-title">{title}</RadixDialog.Title>
                {subtitle && <RadixDialog.Description className="panel-sub">{subtitle}</RadixDialog.Description>}
              </div>
              <RadixDialog.Close asChild><IconButton icon={X} label={t("common.close")} size="sm" /></RadixDialog.Close>
            </div>
            {children}
          </div>
          {footer && <div className="panel-foot">{footer}</div>}
        </RadixDialog.Content>
      </RadixDialog.Portal>
    </RadixDialog.Root>
  );
}
