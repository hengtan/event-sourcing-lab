import { useEffect, useRef, useState } from "react";
import { CircleCheck } from "lucide-react";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AuthApi } from "../../lib/lab";
import { Button, Input, Notice } from "../../ui";
import { AuthShell } from "./AuthShell";
import { ResendConfirmation } from "./ResendConfirmation";

type State = { kind: "working" } | { kind: "done" } | { kind: "failed"; reason: string };

export function ConfirmEmailScreen({ api, token, onDone }: { api: AuthApi; token: string; onDone: () => void }) {
  const [state, setState] = useState<State>(() => (token ? { kind: "working" } : { kind: "failed", reason: "" }));
  const [email, setEmail] = useState("");
  const started = useRef(false);
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    if (!token || started.current) return;
    started.current = true;
    void (async () => {
      try {
        const result = await api.identity.POST("/customers/confirm", { body: { token } });
        setState(result.response.status === 204 ? { kind: "done" } : { kind: "failed", reason: explain(result.error) });
      } catch (e) {
        setState({ kind: "failed", reason: explain(e) });
      }
    })();
  }, [api, token]);

  useEffect(() => {
    heading.current?.focus();
  }, [state.kind]);

  const title = state.kind === "working" ? t("confirm.workingTitle") : state.kind === "done" ? t("confirm.doneTitle") : t("confirm.failedTitle");
  return (
    <AuthShell>
      <h1 className="auth-title" ref={heading} tabIndex={-1} style={{ outline: "none" }}>{title}</h1>
      {state.kind === "working" && <p className="page-desc" role="status" aria-live="polite">{t("confirm.workingBody")}</p>}
      {state.kind === "done" && (
        <div className="form-stack auth-fields">
          <Notice tone="ok">{t("confirm.doneBody")}</Notice>
          <Button variant="primary" size="lg" block onClick={onDone}><CircleCheck size={16} aria-hidden="true" />{t("confirm.signIn")}</Button>
        </div>
      )}
      {state.kind === "failed" && (
        <div className="form-stack auth-fields">
          <Notice tone="error">{state.reason && state.reason !== t("common.fallback") ? state.reason : t("confirm.failedBody")}</Notice>
          <Input label={t("signin.email")} type="email" autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
          <ResendConfirmation api={api} email={email} variant="secondary" />
          <Button variant="ghost" onClick={onDone}>{t("signin.backToSignIn")}</Button>
        </div>
      )}
    </AuthShell>
  );
}
