import { newIdempotencyKey } from "@lab/api-client";
import { useEffect, useState, type FormEvent } from "react";
import { Mark } from "../../components/Icon";
import { messageFor, unreachableMessage } from "../../lib/errors";
import type { AccountsApi } from "../../lib/lab";
import { formatMoney, isAccountId } from "../../lib/money";
import { customerId, type KnownAccount } from "../../lib/storage";

interface Props {
  api: AccountsApi;
  known: readonly KnownAccount[];
  onOpen: (id: string) => void;
  onForget: (id: string) => void;
}

function AccountCard({ api, id, onOpen, onForget }: { api: AccountsApi; id: string; onOpen: (id: string) => void; onForget: (id: string) => void }) {
  const [balance, setBalance] = useState<number>();
  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const ledger = await api.accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } });
        if (!cancelled && ledger.data) setBalance(ledger.data.balance);
      } catch {
        return;
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [api, id]);

  return (
    <li className="acct">
      <button className="acct-open" type="button" onClick={() => onOpen(id)} aria-label={`Abrir conta ${id}`}>
        <span className="wallet-brand"><Mark />Conta corrente</span>
        <span className="acct-balance" aria-hidden="true">{balance === undefined ? "—" : formatMoney(balance)}</span>
        <span className="mono" aria-hidden="true">•••• {id.slice(-4)}</span>
      </button>
      <button className="ghost" type="button" onClick={() => onForget(id)} aria-label={`Esquecer ${id}`}>Esquecer</button>
    </li>
  );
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
        body: { holderId: customerId(), currency: "BRL" },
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

      {known.length > 0 && (
        <ul className="accounts" aria-label="Contas neste aparelho">
          {known.map((a) => <AccountCard key={a.id} api={api} id={a.id} onOpen={onOpen} onForget={onForget} />)}
        </ul>
      )}

      <section className="card" aria-label="Abrir conta">
        <h2>{known.length > 0 ? "Outra conta" : "Começar"}</h2>
        <div className="row">
          <button className="pill" type="button" onClick={create} disabled={busy}>{busy ? "Abrindo" : "Abrir uma conta"}</button>
        </div>
        <form onSubmit={paste} className="row" style={{ marginTop: 14 }} noValidate>
          <input className="field" placeholder="Ou cole o id de uma conta" aria-label="Id da conta" value={pasted} onChange={(e) => setPasted(e.target.value)} />
          <button className="ghost" type="submit">Abrir</button>
        </form>
        {error && <p className="error" role="alert">{error}</p>}
      </section>
    </>
  );
}
