import { useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AccountsApi } from "../../lib/lab";

export const projections = [
  { name: "accounts-read-model", label: () => t("workshop.p.balance") },
  { name: "accounts-monthly-spending", label: () => t("workshop.p.spending") },
  { name: "accounts-integration-publisher", label: () => t("workshop.p.publisher") },
] as const;

export function WorkshopScreen({ api }: { api: AccountsApi }) {
  const [name, setName] = useState<string>(projections[0].name);
  const [key, setKey] = useState("");
  const [message, setMessage] = useState<{ tone: "ok" | "error"; text: string }>();
  const [busy, setBusy] = useState(false);

  async function rebuild(event: FormEvent) {
    event.preventDefault();
    if (!key) return setMessage({ tone: "error", text: t("workshop.needKey") });
    setBusy(true);
    setMessage(undefined);
    try {
      const result = await api.accounts.POST("/admin/projections/{name}/rebuild", { params: { path: { name }, header: { "X-Admin-Key": key } } });
      const status = result.response.status;
      if (status === 202) setMessage({ tone: "ok", text: t("workshop.accepted") });
      else if (status === 401) setMessage({ tone: "error", text: t("workshop.wrongKey") });
      else if (status === 404 && !result.error) setMessage({ tone: "error", text: t("workshop.disabled") });
      else setMessage({ tone: "error", text: t("workshop.failed") });
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(false);
      setKey("");
    }
  }

  return (
    <>
      <p className="eyebrow">{t("workshop.eyebrow")}</p>
      <h1>{t("workshop.title")}</h1>
      <p className="lede">{t("workshop.lede")}</p>
      <section className="card" aria-label={t("workshop.cardLabel")}>
        <form onSubmit={rebuild} noValidate>
          <div className="seg" role="group" aria-label={t("workshop.projection")}>
            {projections.map((p) => (
              <button key={p.name} type="button" aria-pressed={name === p.name} onClick={() => setName(p.name)}>{p.label()}</button>
            ))}
          </div>
          <div className="row">
            <input className="field" type="password" autoComplete="off" aria-label={t("workshop.key")} placeholder={t("workshop.key")} value={key} onChange={(e) => setKey(e.target.value)} />
            <button className="pill" type="submit" disabled={busy}>{busy ? t("common.sending") : t("workshop.rebuild")}</button>
          </div>
        </form>
        <p className="note">{t("workshop.keyNote")}</p>
        {message && <p className={message.tone === "ok" ? "note" : "error"} role={message.tone === "ok" ? "status" : "alert"}>{message.text}</p>}
      </section>
    </>
  );
}
