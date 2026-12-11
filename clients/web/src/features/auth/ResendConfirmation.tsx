import { useState } from "react";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AuthApi } from "../../lib/lab";
import { Button, Notice } from "../../ui";

export function ResendConfirmation({ api, email, variant = "ghost" }: { api: AuthApi; email: string; variant?: "ghost" | "secondary" }) {
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<{ tone: "ok" | "error"; text: string }>();

  async function resend() {
    setBusy(true);
    setMessage(undefined);
    try {
      const result = await api.identity.POST("/customers/confirmation", { body: { email: email.trim() } });
      setMessage(result.data ? { tone: "ok", text: t("signin.resendDone") } : { tone: "error", text: explain(result.error) });
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <Button variant={variant} onClick={() => void resend()} loading={busy} disabled={!email.trim()} type="button">{t("signin.resend")}</Button>
      {message && <Notice tone={message.tone}>{message.text}</Notice>}
    </>
  );
}
