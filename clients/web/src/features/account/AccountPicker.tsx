import { newIdempotencyKey } from "@lab/api-client";
import { useState, type FormEvent } from "react";
import { messageFor, unreachableMessage } from "../../lib/errors";
import type { AccountsApi } from "../../lib/lab";
import { isAccountId } from "../../lib/money";
import type { KnownAccount } from "../../lib/storage";

interface Props {
  api: AccountsApi;
  known: readonly KnownAccount[];
  onOpen: (id: string) => void;
  onForget: (id: string) => void;
}

export function AccountPicker({ api, known, onOpen, onForget }: Props) {
  const [pasted, setPasted] = useState("");
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);

  async function create() {
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.accounts.POST("/accounts", {
        params: { header: { "Idempotency-Key": newIdempotencyKey() } },
        body: { holderId: crypto.randomUUID(), currency: "BRL" },
      });
      if (result.data) onOpen(result.data.accountId);
      else setError(messageFor(result.error));
    } catch (e) {
      setError(e instanceof TypeError ? unreachableMessage : messageFor(e));
    } finally {
      setBusy(false);
    }
  }

  function paste(event: FormEvent) {
    event.preventDefault();
    if (!isAccountId(pasted)) {
      setError("Cole um identificador de conta válido.");
      return;
    }
    onOpen(pasted.trim().toLowerCase());
  }

  return (
    <>
      <p className="eyebrow">Console do Lab</p>
      <h1>Suas contas</h1>
      <p className="lede">Um laboratório de event sourcing. Abra uma conta e veja cada evento que forma o saldo.</p>

      <section className="card" aria-label="Abrir conta">
        <h2>Começar</h2>
        <div className="row">
          <button className="pill" type="button" onClick={create} disabled={busy}>{busy ? "Abrindo" : "Abrir uma conta"}</button>
        </div>
        <form onSubmit={paste} className="row" style={{ marginTop: 14 }} noValidate>
          <input className="field" placeholder="Ou cole o id de uma conta" aria-label="Id da conta" value={pasted} onChange={(e) => setPasted(e.target.value)} />
          <button className="ghost" type="submit">Abrir</button>
        </form>
        {error && <p className="error" role="alert">{error}</p>}
      </section>

      {known.length > 0 && (
        <section className="card" aria-label="Contas neste aparelho">
          <h2>Neste aparelho</h2>
          <ul className="list">
            {known.map((a) => (
              <li key={a.id}>
                <button className="link mono" type="button" onClick={() => onOpen(a.id)}>{a.id}</button>
                <button className="ghost" type="button" onClick={() => onForget(a.id)} aria-label={`Esquecer ${a.id}`}>Esquecer</button>
              </li>
            ))}
          </ul>
        </section>
      )}
    </>
  );
}
