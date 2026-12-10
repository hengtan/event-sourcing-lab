import { Check, Copy } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { t } from "../lib/i18n";
import { IconButton } from "./Button";
import { notify } from "./Toast";

export function CopyButton({ value, label }: { value: string; label?: string }) {
  const [done, setDone] = useState(false);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  useEffect(() => () => clearTimeout(timer.current), []);
  async function copy() {
    try {
      await navigator.clipboard.writeText(value);
      setDone(true);
      notify(t("common.copied"));
      clearTimeout(timer.current);
      timer.current = setTimeout(() => setDone(false), 1800);
    } catch {
      notify(t("common.copyFailed"));
    }
  }
  return <IconButton icon={done ? Check : Copy} label={label ?? t("common.copy")} size="sm" className="copy-btn" onClick={() => void copy()} />;
}
