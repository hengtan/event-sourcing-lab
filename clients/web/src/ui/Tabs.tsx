import * as RadixTabs from "@radix-ui/react-tabs";
import type { ReactNode } from "react";

export interface TabItem {
  value: string;
  label: string;
  content: ReactNode;
}

interface Props {
  items: readonly TabItem[];
  value: string;
  onValueChange: (value: string) => void;
  label: string;
  trailing?: ReactNode;
}

export function Tabs({ items, value, onValueChange, label, trailing }: Props) {
  return (
    <RadixTabs.Root value={value} onValueChange={onValueChange} className="tabs">
      <div className="tabs-bar">
        <RadixTabs.List className="tabs-list" aria-label={label}>
          {items.map((item) => (
            <RadixTabs.Trigger key={item.value} value={item.value} className="tabs-trigger">{item.label}</RadixTabs.Trigger>
          ))}
        </RadixTabs.List>
        {trailing && <div className="tabs-trailing">{trailing}</div>}
      </div>
      {items.map((item) => (
        <RadixTabs.Content key={item.value} value={item.value} className="tabs-panel">{item.content}</RadixTabs.Content>
      ))}
    </RadixTabs.Root>
  );
}
