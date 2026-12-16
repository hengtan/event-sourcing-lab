import { errorCode } from "@lab/api-client";
import { ExternalLink } from "lucide-react";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import { getLocale, t } from "../../lib/i18n";
import type { AuthApi } from "../../lib/lab";
import { demoGuideUrl } from "../../lib/links";
import { asSession, startSession } from "../../lib/session";
import { Button, Input, Notice, Select, SessionNotice, type SelectOption } from "../../ui";
import { AuthShell } from "./AuthShell";
import { ResendConfirmation } from "./ResendConfirmation";

type Mode = "signin" | "register";

export function SignInScreen({ api }: { api: AuthApi }) {
  const [mode, setMode] = useState<Mode>("signin");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const [needsCode, setNeedsCode] = useState(false);
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [banks, setBanks] = useState<{ id: string; name: string; currency: string }[]>([]);
  const [bank, setBank] = useState("");
  const [sentTo, setSentTo] = useState<string>();
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    if (sentTo !== undefined) heading.current?.focus();
  }, [sentTo]);

  useEffect(() => {
    if (mode !== "register" || banks.length > 0) return;
    let alive = true;
    void (async () => {
      try {
        const result = await api.identity.GET("/banks");
        if (alive && result.data) {
          setBanks(result.data.map((b) => ({ id: b.id, name: b.name, currency: b.currency })));
          setBank((current) => current || (result.data.find((b) => b.id === "default") ?? result.data[0])?.id || "");
        }
      } catch {
        return;
      }
    })();
    return () => {
      alive = false;
    };
  }, [api, mode, banks.length]);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setError(undefined);
    setBusy(true);
    try {
      if (mode === "register") {
        const registered = await api.identity.POST("/customers", { body: { email: email.trim(), password, tenant: bank || undefined } });
        if (!registered.data) {
          setError(explain(registered.error));
          return;
        }
        setSentTo(email.trim());
        return;
      }
      const login = await api.bff.POST("/bff/session", { body: { email: email.trim(), password, totpCode: code.trim() || undefined } });
      const profile = login.data ? asSession({ ...login.data, expiresAt: Date.parse(login.data.expiresAt) }) : undefined;
      if (!profile) {
        if (errorCode(login.error) === "identity.totp_required") setNeedsCode(true);
        setError(explain(login.error));
        return;
      }
      startSession(profile);
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
      setPassword("");
      setCode("");
    }
  }

  const registering = mode === "register";
  const bankOptions: SelectOption[] = banks.map((b) => ({ value: b.id, label: b.name, detail: b.currency }));
  const demoGuide = demoGuideUrl(getLocale());

  if (sentTo !== undefined) {
    return (
      <AuthShell>
        <h1 className="auth-title" ref={heading} tabIndex={-1} style={{ outline: "none" }}>{t("signin.checkTitle")}</h1>
        <p className="page-desc">{t("signin.checkBody")}</p>
        <div className="form-stack auth-fields">
          <p className="page-desc" data-testid="sent-to">{t("signin.checkAddress", { email: sentTo })}</p>
          <ResendConfirmation api={api} email={sentTo} variant="secondary" />
          <Button variant="ghost" onClick={() => { setSentTo(undefined); setMode("signin"); }}>{t("signin.backToSignIn")}</Button>
        </div>
      </AuthShell>
    );
  }

  return (
    <AuthShell>
      <h1 className="auth-title">{registering ? t("signin.titleRegister") : t("signin.titleSignIn")}</h1>
      <p className="page-desc">{registering ? t("signin.ledeRegister") : t("signin.ledeSignIn")}</p>
      <SessionNotice />
      {demoGuide && (
        <aside className="auth-demo" aria-label={t("signin.demoTitle")} data-testid="demo-note">
          <strong>{t("signin.demoTitle")}</strong>
          <span>{t("signin.demoText")}</span>
          <a className="link" href={demoGuide} target="_blank" rel="noopener noreferrer">{t("signin.demoLink")}<ExternalLink size={14} aria-hidden="true" /></a>
        </aside>
      )}
      <form onSubmit={submit} noValidate className="form-stack auth-fields" aria-label={registering ? t("signin.submitRegister") : t("signin.submitSignIn")}>
        <Input label={t("signin.email")} type="email" autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
        <Input label={t("signin.password")} type="password" autoComplete={registering ? "new-password" : "current-password"} value={password} onChange={(e) => setPassword(e.target.value)} />
        {registering && banks.length > 1 && <Select label={t("signin.bank")} value={bank} onValueChange={setBank} options={bankOptions} hint={t("signin.bankHint")} />}
        {needsCode && !registering && <Input label={t("signin.code")} inputMode="numeric" autoComplete="one-time-code" maxLength={6} value={code} onChange={(e) => setCode(e.target.value)} />}
        <Button variant="primary" size="lg" block type="submit" loading={busy} disabled={!email || !password}>{busy ? t("common.wait") : registering ? t("signin.submitRegister") : t("signin.submitSignIn")}</Button>
        {error && <Notice tone="error">{error}</Notice>}
        {!registering && error && <ResendConfirmation api={api} email={email} />}
        <Button variant="ghost" onClick={() => { setMode(registering ? "signin" : "register"); setError(undefined); setNeedsCode(false); }}>
          {registering ? t("signin.haveAccount") : t("signin.createAccount")}
        </Button>
      </form>
    </AuthShell>
  );
}
