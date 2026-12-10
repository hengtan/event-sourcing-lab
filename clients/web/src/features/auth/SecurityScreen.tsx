import { useEffect, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import type { AuthApi } from "../../lib/lab";

export function SecurityScreen({ api }: { api: AuthApi }) {
  const [enabled, setEnabled] = useState<boolean>();
  const [email, setEmail] = useState("");
  const [enrollment, setEnrollment] = useState<{ secret: string; uri: string }>();
  const [code, setCode] = useState("");
  const [message, setMessage] = useState<{ tone: "ok" | "error"; text: string }>();
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    let alive = true;
    api.identity
      .GET("/me", { params: { header: {} } })
      .then((r) => {
        if (!alive) return;
        if (r.data) {
          setEnabled(r.data.totpEnabled);
          setEmail(r.data.email);
        } else setMessage({ tone: "error", text: explain(r.error) });
      })
      .catch((e: unknown) => alive && setMessage({ tone: "error", text: explain(e) }));
    return () => {
      alive = false;
    };
  }, [api]);

  async function begin() {
    setBusy(true);
    setMessage(undefined);
    try {
      const r = await api.identity.POST("/me/totp", { params: { header: {} } });
      if (r.data) setEnrollment({ secret: r.data.secret, uri: r.data.otpauthUri });
      else setMessage({ tone: "error", text: explain(r.error) });
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(false);
    }
  }

  async function confirm(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setMessage(undefined);
    try {
      const r = await api.identity.POST("/me/totp/confirm", { body: { code: code.trim() } });
      if (r.response.status === 204) {
        setEnabled(true);
        setEnrollment(undefined);
        setMessage({ tone: "ok", text: "Verificação em duas etapas ligada. No próximo login o código será pedido." });
      } else setMessage({ tone: "error", text: explain(r.error) });
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(false);
      setCode("");
    }
  }

  return (
    <>
      <p className="eyebrow">Segurança</p>
      <h1>Sua conta no console</h1>
      <p className="lede">{email ? `Conectado como ${email}.` : "Carregando seus dados."}</p>
      <section className="card" aria-label="Verificação em duas etapas">
        <h2>Verificação em duas etapas</h2>
        {enabled === undefined && !message && <p className="note">Verificando…</p>}
        {enabled && <p className="note" role="status">Ligada. Um aplicativo autenticador gera o código pedido no login.</p>}
        {enabled === false && !enrollment && (
          <>
            <p className="note">Além da senha, o login passa a pedir um código de seis dígitos de um aplicativo autenticador.</p>
            <button className="pill" type="button" onClick={begin} disabled={busy}>Ativar</button>
          </>
        )}
        {enrollment && (
          <form onSubmit={confirm} noValidate>
            <p className="note">No aplicativo autenticador, adicione uma conta pela chave abaixo e digite o código que ele mostrar.</p>
            <p><code aria-label="Chave do autenticador">{enrollment.secret}</code></p>
            <div className="row">
              <input className="field" inputMode="numeric" autoComplete="one-time-code" maxLength={6} aria-label="Código de seis dígitos" value={code} onChange={(e) => setCode(e.target.value)} />
              <button className="pill" type="submit" disabled={busy || code.length !== 6}>Confirmar</button>
            </div>
          </form>
        )}
        {message && <p className={message.tone === "ok" ? "note" : "error"} role={message.tone === "ok" ? "status" : "alert"}>{message.text}</p>}
      </section>
    </>
  );
}
