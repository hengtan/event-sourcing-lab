import { errorCode } from "@lab/api-client";
import { useEffect, useState, type FormEvent } from "react";
import { Icon, Mark } from "../../components/Icon";
import { brand } from "../../brand";
import { LanguageSwitch } from "../../components/LanguageSwitch";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AuthApi } from "../../lib/lab";
import { startSession } from "../../lib/session";

type Mode = "signin" | "register";

export function SignInScreen({ api, expired = false }: { api: AuthApi; expired?: boolean }) {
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
        setError(explain(login.error));
        return;
      }
      startSession({
        token: login.data.accessToken,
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
  return (
    <div className="auth">
      <div className="auth-brand">
        <div className="brand"><span className="mark"><Mark /></span><span>{brand.name}</span></div>
        <div className="auth-pitch">
          <h2>{t("signin.pitchTitle")}</h2>
          <p>{t("signin.pitchBody")}</p>
        </div>
        <ul className="auth-points">
          <li><Icon name="ledger" />{t("signin.point1")}</li>
          <li><Icon name="saga" />{t("signin.point2")}</li>
          <li><Icon name="outbox" />{t("signin.point3")}</li>
        </ul>
      </div>
      <div className="auth-form">
        <div className="auth-form-inner">
          <LanguageSwitch />
          <p className="eyebrow">{registering ? t("signin.eyebrowRegister") : t("signin.eyebrowSignIn")}</p>
          <h1>{registering ? t("signin.titleRegister") : t("signin.titleSignIn")}</h1>
          <p className="lede">
            {registering ? t("signin.ledeRegister") : t("signin.ledeSignIn")}
          </p>
          {expired && <p className="note" role="status">{t("signin.expired")}</p>}
          <section className="card" aria-label={registering ? t("signin.submitRegister") : t("signin.submitSignIn")}>
            <form onSubmit={submit} noValidate>
              <div className="stack">
                <label className="stack">
                  <span className="sum-label">{t("signin.email")}</span>
                  <input className="field" type="email" autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
                </label>
                <label className="stack">
                  <span className="sum-label">{t("signin.password")}</span>
                  <input className="field" type="password" autoComplete={registering ? "new-password" : "current-password"} value={password} onChange={(e) => setPassword(e.target.value)} />
                </label>
                {registering && banks.length > 1 && (
                  <label className="stack">
                    <span className="sum-label">{t("signin.bank")}</span>
                    <select className="field" value={bank} onChange={(e) => setBank(e.target.value)}>
                      {banks.map((b) => <option key={b.id} value={b.id}>{b.name}</option>)}
                    </select>
                  </label>
                )}
                {needsCode && !registering && (
                  <label className="stack">
                    <span className="sum-label">{t("signin.code")}</span>
                    <input className="field" inputMode="numeric" autoComplete="one-time-code" maxLength={6} value={code} onChange={(e) => setCode(e.target.value)} />
                  </label>
                )}
                <button className="pill wide" type="submit" disabled={busy || !email || !password}>{busy ? t("common.wait") : registering ? t("signin.submitRegister") : t("signin.submitSignIn")}</button>
                <button className="link" type="button" style={{ alignSelf: "center", marginTop: 6 }} onClick={() => { setMode(registering ? "signin" : "register"); setError(undefined); setNeedsCode(false); }}>
                  {registering ? t("signin.haveAccount") : t("signin.createAccount")}
                </button>
              </div>
            </form>
            {error && <p className="error" role="alert">{error}</p>}
          </section>
        </div>
      </div>
    </div>
  );
}
