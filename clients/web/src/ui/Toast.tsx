import { Toaster as Sonner, toast } from "sonner";
import { useTheme } from "../lib/theme";

export const notify = (message: string): void => {
  toast(message, { duration: 3200 });
};

export function Toaster() {
  const theme = useTheme();
  return <Sonner theme={theme === "auto" ? (typeof window.matchMedia === "function" ? "system" : "light") : theme} position="bottom-right" className="toaster" offset={20} visibleToasts={3} />;
}
