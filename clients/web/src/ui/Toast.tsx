import { Toaster as Sonner, toast } from "sonner";

export const notify = (message: string): void => {
  toast(message, { duration: 3200 });
};

export function Toaster() {
  return <Sonner theme={typeof window.matchMedia === "function" ? "system" : "light"} position="bottom-right" className="toaster" offset={20} visibleToasts={3} />;
}
