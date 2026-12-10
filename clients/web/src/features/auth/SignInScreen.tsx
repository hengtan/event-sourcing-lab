import { errorCode } from "@lab/api-client";
import { useState, type FormEvent } from "react";
import { Icon, Mark } from "../../components/Icon";
import { explain } from "../../lib/errors";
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

  async function submit(event: FormEvent) {
    event.preventDefault();
    setError(undefined);
    setBusy(true);
    try {
      if (mode === "register") {
        const registered = await api.identity.POST("/customers", { body: { email: email.trim(), password } });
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
        <div className="brand"><span className="mark"><Mark /></span><span>Console do Lab</span></div>
        <div className="auth-pitch">
          <h2>Cada centavo tem uma história.</h2>
          <p>Um banco de estudo onde o saldo é a soma de eventos, e nada se perde no caminho.</p>
        </div>
        <ul className="auth-points">
          <li><Icon name="ledger" />Razão em partidas dobradas que sempre fecha</li>
          <li><Icon name="saga" />Sagas que compensam quando algo falha</li>
          <li><Icon name="outbox" />Mensagens que nunca se perdem nem se repetem</li>
        </ul>
      </div>
      <div className="auth-form">
        <div className="auth-form-inner">
          <p className="eyebrow">{registering ? "Novo por aqui" : "Bem-vindo de volta"}</p>
          <h1>{registering ? "Criar sua conta" : "Entrar"}</h1>
          <p className="lede">
            {registering ? "Use um e-mail e uma senha de 12 caracteres ou mais." : "Entre para ver suas contas, transferir e acompanhar pedidos."}
          </p>
          {expired && <p className="note" role="status">Sua sessão terminou. Entre de novo para continuar.</p>}
          <section className="card" aria-label={registering ? "Criar conta" : "Entrar"}>
            <form onSubmit={submit} noValidate>
              <div className="stack">
                <label className="stack">
                  <span className="sum-label">E-mail</span>
                  <input className="field" type="email" autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
                </label>
                <label className="stack">
                  <span className="sum-label">Senha</span>
                  <input className="field" type="password" autoComplete={registering ? "new-password" : "current-password"} value={password} onChange={(e) => setPassword(e.target.value)} />
                </label>
                {needsCode && !registering && (
                  <label className="stack">
                    <span className="sum-label">Código de seis dígitos</span>
                    <input className="field" inputMode="numeric" autoComplete="one-time-code" maxLength={6} value={code} onChange={(e) => setCode(e.target.value)} />
                  </label>
                )}
                <button className="pill wide" type="submit" disabled={busy || !email || !password}>{busy ? "Aguarde" : registering ? "Criar conta" : "Entrar"}</button>
                <button className="link" type="button" style={{ alignSelf: "center", marginTop: 6 }} onClick={() => { setMode(registering ? "signin" : "register"); setError(undefined); setNeedsCode(false); }}>
                  {registering ? "Já tenho conta" : "Criar uma conta"}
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
