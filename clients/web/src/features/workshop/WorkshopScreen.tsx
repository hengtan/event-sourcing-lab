import { useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import type { AccountsApi } from "../../lib/lab";

export const projections = [
  { name: "accounts-read-model", label: "Saldo e extrato" },
  { name: "accounts-monthly-spending", label: "Gasto por mês" },
  { name: "accounts-integration-publisher", label: "Publicador de integração" },
] as const;

export function WorkshopScreen({ api }: { api: AccountsApi }) {
  const [name, setName] = useState<string>(projections[0].name);
  const [key, setKey] = useState("");
  const [message, setMessage] = useState<{ tone: "ok" | "error"; text: string }>();
  const [busy, setBusy] = useState(false);

  async function rebuild(event: FormEvent) {
    event.preventDefault();
    if (!key) return setMessage({ tone: "error", text: "Informe a chave de operador." });
    setBusy(true);
    setMessage(undefined);
    try {
      const result = await api.accounts.POST("/admin/projections/{name}/rebuild", { params: { path: { name }, header: { "X-Admin-Key": key } } });
      const status = result.response.status;
      if (status === 202) setMessage({ tone: "ok", text: "Reconstrução aceita. A leitura está sendo refeita a partir do primeiro evento, sem tocar nos eventos." });
      else if (status === 401) setMessage({ tone: "error", text: "Chave de operador incorreta." });
      else if (status === 404 && !result.error) setMessage({ tone: "error", text: "O serviço não tem chave de operador configurada, então a reconstrução está desligada." });
      else setMessage({ tone: "error", text: "Não foi possível reconstruir essa projeção." });
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(false);
      setKey("");
    }
  }

  return (
    <>
      <p className="eyebrow">Oficina</p>
      <h1>A leitura é reconstruível?</h1>
      <p className="lede">Os eventos são a verdade. As telas de saldo e extrato leem projeções, e uma projeção pode ser apagada e refeita do zero.</p>
      <section className="card" aria-label="Reconstruir projeção">
        <form onSubmit={rebuild} noValidate>
          <div className="seg" role="group" aria-label="Projeção">
            {projections.map((p) => (
              <button key={p.name} type="button" aria-pressed={name === p.name} onClick={() => setName(p.name)}>{p.label}</button>
            ))}
          </div>
          <div className="row">
            <input className="field" type="password" autoComplete="off" aria-label="Chave de operador" placeholder="Chave de operador" value={key} onChange={(e) => setKey(e.target.value)} />
            <button className="pill" type="submit" disabled={busy}>{busy ? "Enviando" : "Reconstruir"}</button>
          </div>
        </form>
        <p className="note">A chave fica só nesta tela e é apagada depois de cada envio.</p>
        {message && <p className={message.tone === "ok" ? "note" : "error"} role={message.tone === "ok" ? "status" : "alert"}>{message.text}</p>}
      </section>
    </>
  );
}
