import * as RadixMenu from "@radix-ui/react-dropdown-menu";
import type { LucideIcon } from "lucide-react";
import type { ReactNode } from "react";
import { cn } from "./cn";

export interface MenuAction {
  key: string;
  label: string;
  icon?: LucideIcon;
  danger?: boolean;
  onSelect: () => void;
}

export function DropdownMenu({ trigger, actions }: { trigger: ReactNode; actions: readonly MenuAction[] }) {
  return (
    <RadixMenu.Root>
      <RadixMenu.Trigger asChild>{trigger}</RadixMenu.Trigger>
      <RadixMenu.Portal>
        <RadixMenu.Content className="menu" align="end" sideOffset={6}>
          {actions.map((a) => (
            <RadixMenu.Item key={a.key} className={cn("menu-item", a.danger && "menu-danger")} onSelect={a.onSelect}>
              {a.icon && <a.icon size={15} aria-hidden="true" />}
              {a.label}
            </RadixMenu.Item>
          ))}
        </RadixMenu.Content>
      </RadixMenu.Portal>
    </RadixMenu.Root>
  );
}
