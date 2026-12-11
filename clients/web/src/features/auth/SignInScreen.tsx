import { errorCode } from "@lab/api-client";
import { useEffect, useState, type FormEvent } from "react";
import { BookText, Inbox, Workflow } from "lucide-react";
import { brand } from "../../brand";
import { LanguageSwitch } from "../../components/LanguageSwitch";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AuthApi } from "../../lib/lab";
import { startSession } from "../../lib/session";
import { Button, Input, Mark, Notice, Select, SessionNotice, type SelectOption } from "../../ui";

type Mode = "signin" | "register";

export function SignInScreen({ api }: { api: AuthApi }) {
  const [mode, setMode] = useState<Mode>("signin");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const [needsCode, setNeedsCode] = useState(false);
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [banks, setBanks] = useState<{ id: string; name: string }[]>([]);
  const [bank, setBank] = useState("");

  useEffect(() => {
    if (mode !== "register" || banks.length > 0) return;
    let alive = true;
    void (async () => {
      try {
        const result = await api.identity.GET("/banks");
        if (alive && result.data) {
          setBanks(result.data.map((b) => ({ id: b.id, name: b.name })));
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
      }
      const login = await api.identity.POST("/sessions", { body: { email: email.trim(), password, totpCode: code.trim() || undefined } });
      if (!login.data) {
        if (errorCode(login.error) === "identity.totp_required") setNeedsCode(true);
        setError(mode === "register" && errorCode(login.error) === "identity.invalid_credentials" ? t("signin.registerNotCompleted") : explain(login.error));
        return;
      }
      startSession({
        token: login.data.accessToken,
        refreshToken: login.data.refreshToken,
        customerId: login.data.customerId,
        email: email.trim().toLowerCase(),
        expiresAt: Date.now() + login.data.expiresInSeconds * 1000,
      });
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
      setPassword("");
      setCode("");
    }
  }

  const registering = mode === "register";
  const points = [
    { icon: BookText, text: t("signin.point1") },
    { icon: Workflow, text: t("signin.point2") },
    { icon: Inbox, text: t("signin.point3") },
  ];
  const bankOptions: SelectOption[] = banks.map((b) => ({ value: b.id, label: b.name }));
  return (
    <div className="auth">
      <div className="auth-brand">
        <div className="brand"><span className="brand-mark"><Mark size={24} /></span><span>{brand.name}</span></div>
        <div className="auth-pitch">
          <h2>{t("signin.pitchTitle")}</h2>
          <p>{t("signin.pitchBody")}</p>
        </div>
        <ul className="auth-points">
          {points.map((p) => (
            <li key={p.text}><p.icon size={16} aria-hidden="true" />{p.text}</li>
          ))}
        </ul>
      </div>
      <div className="auth-form">
        <div className="auth-form-inner">
          <LanguageSwitch className="auth-lang" />
          <h1 className="auth-title">{registering ? t("signin.titleRegister") : t("signin.titleSignIn")}</h1>
          <p className="page-desc">{registering ? t("signin.ledeRegister") : t("signin.ledeSignIn")}</p>
          <SessionNotice />
          <form onSubmit={submit} noValidate className="form-stack auth-fields" aria-label={registering ? t("signin.submitRegister") : t("signin.submitSignIn")}>
            <Input label={t("signin.email")} type="email" autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
            <Input label={t("signin.password")} type="password" autoComplete={registering ? "new-password" : "current-password"} value={password} onChange={(e) => setPassword(e.target.value)} />
            {registering && banks.length > 1 && <Select label={t("signin.bank")} value={bank} onValueChange={setBank} options={bankOptions} />}
            {needsCode && !registering && <Input label={t("signin.code")} inputMode="numeric" autoComplete="one-time-code" maxLength={6} value={code} onChange={(e) => setCode(e.target.value)} />}
            <Button variant="primary" size="lg" block type="submit" loading={busy} disabled={!email || !password}>{busy ? t("common.wait") : registering ? t("signin.submitRegister") : t("signin.submitSignIn")}</Button>
            {error && <Notice tone="error">{error}</Notice>}
            <Button variant="ghost" onClick={() => { setMode(registering ? "signin" : "register"); setError(undefined); setNeedsCode(false); }}>
              {registering ? t("signin.haveAccount") : t("signin.createAccount")}
            </Button>
          </form>
        </div>
      </div>
    </div>
  );
}
