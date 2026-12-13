import { useEffect, useState } from "react";
import { dayStart } from "./cashflow";

const nextMidnight = (from: number): number => {
  const d = new Date(from);
  return new Date(d.getFullYear(), d.getMonth(), d.getDate() + 1).getTime();
};

export function useToday(): number {
  const [today, setToday] = useState(() => dayStart(Date.now()));
  useEffect(() => {
    let timer: number | undefined;
    const sync = () => setToday(dayStart(Date.now()));
    const arm = () => {
      timer = window.setTimeout(() => {
        sync();
        arm();
      }, Math.max(1000, nextMidnight(Date.now()) - Date.now() + 500));
    };
    arm();
    document.addEventListener("visibilitychange", sync);
    return () => {
      window.clearTimeout(timer);
      document.removeEventListener("visibilitychange", sync);
    };
  }, []);
  return today;
}
