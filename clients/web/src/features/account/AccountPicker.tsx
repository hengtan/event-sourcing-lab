import { newIdempotencyKey } from "@lab/api-client";
import { useEffect, useState, type FormEvent } from "react";
import { Mark } from "../../components/Icon";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import { tenantCurrency } from "../../lib/claims";
import type { AccountsApi } from "../../lib/lab";
import { formatMoney, isAccountId } from "../../lib/money";
import { customerId, type KnownAccount } from "../../lib/storage";

interface Props {
  api: AccountsApi;
  known: readonly KnownAccount[];
  onOpen: (id: string) => void;
  onForget: (id: string) => void;
}

function AccountCard({ api, id, canForget, onOpen, onForget }: { api: AccountsApi; id: string; canForget: boolean; onOpen: (id: string) => void; onForget: (id: string) => void }) {
  const [balance, setBalance] = useState<number>();
  const [currency, setCurrency] = useState<string>();
  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const ledger = await api.accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } });
        if (!cancelled && ledger.data) {
          setBalance(ledger.data.balance);
          setCurrency(ledger.data.currency);
        }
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
      <button className="acct-open" type="button" onClick={() => onOpen(id)}>
        <span className="wallet-brand"><Mark />{t("picker.current")}</span>
        <span className="acct-balance">{balance === undefined ? "—" : formatMoney(balance, currency)}</span>
        <span className="mono">•••• {id.slice(-4)}</span>
      </button>
      {canForget && <button className="ghost" type="button" onClick={() => onForget(id)} aria-label={t("picker.cardForget", { id })}>{t("common.forget")}</button>}
    </li>
  );
}

export function AccountPicker({ api, known, onOpen, onForget }: Props) {
  const [pasted, setPasted] = useState("");
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [mine, setMine] = useState<string[]>([]);

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const result = await api.accounts.GET("/accounts", { params: { header: {} } });
        if (!cancelled && result.data) setMine(result.data.accounts.map((a) => a.accountId));
      } catch {
        return;
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [api]);

  const ids = [...new Set([...mine, ...known.map((a) => a.id)])];

  async function create() {
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.accounts.POST("/accounts", {
        params: { header: { "Idempotency-Key": newIdempotencyKey() } },
        body: { holderId: customerId(), currency: tenantCurrency() },
      });
      if (result.data) onOpen(result.data.accountId);
      else setError(explain(result.error));
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  function paste(event: FormEvent) {
    event.preventDefault();
    if (!isAccountId(pasted)) {
      setError(t("picker.invalidId"));
      return;
    }
    onOpen(pasted.trim().toLowerCase());
  }

  return (
    <>
      <p className="eyebrow">{t("picker.eyebrow")}</p>
      <h1>{t("picker.title")}</h1>
      <p className="lede">{t("picker.lede")}</p>

      {ids.length > 0 && (
        <ul className="accounts" aria-label={t("picker.listLabel")}>
          {ids.map((id) => <AccountCard key={id} api={api} id={id} canForget={!mine.includes(id)} onOpen={onOpen} onForget={onForget} />)}
        </ul>
      )}

      <section className={ids.length > 0 ? "card" : "card first-card"} aria-label={t("picker.openLabel")}>
        <h2>{ids.length > 0 ? t("picker.another") : t("picker.start")}</h2>
        {ids.length === 0 && <p className="lede">{t("picker.startLede")}</p>}
        <div className="row">
          <button className="pill" type="button" onClick={create} disabled={busy}>{busy ? t("picker.opening") : t("picker.openButton")}</button>
        </div>
        <form onSubmit={paste} className="row" style={{ marginTop: 14 }} noValidate>
          <input className="field" placeholder={t("picker.pastePlaceholder")} aria-label={t("picker.pasteLabel")} value={pasted} onChange={(e) => setPasted(e.target.value)} />
          <button className="ghost" type="submit">{t("common.open")}</button>
        </form>
        {error && <p className="error" role="alert">{error}</p>}
      </section>
    </>
  );
}
