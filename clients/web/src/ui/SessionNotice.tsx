import { LockKeyhole } from "lucide-react";
import { t, type Key } from "../lib/i18n";
import { useSignOutReason } from "../lib/session";

const keys: Record<string, { title: Key; text: Key }> = {
  idle: { title: "session.idleTitle", text: "session.idleText" },
  expired: { title: "session.expiredTitle", text: "session.expiredText" },
  unauthorized: { title: "session.unauthorizedTitle", text: "session.unauthorizedText" },
};

export function SessionNotice() {
  const reason = useSignOutReason();
  const copy = reason ? keys[reason] : undefined;
  if (!copy) return null;
  return (
    <div className="session-note" role="status">
      <span className="session-note-title"><LockKeyhole size={16} aria-hidden="true" />{t(copy.title)}</span>
      <span className="session-note-text">{t(copy.text)}</span>
    </div>
  );
}
