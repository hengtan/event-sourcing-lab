import { useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AccountsApi } from "../../lib/lab";
import { Button, Card, CardBody, CardHeader, Input, Notice, PageGrid, PageHeader, Segmented } from "../../ui";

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
      <PageHeader title={t("workshop.title")} description={t("workshop.lede")} />
      <PageGrid
        aside={
          <Card>
            <CardHeader title={t("workshop.key")} />
            <CardBody><p className="aside-note">{t("workshop.keyNote")}</p></CardBody>
          </Card>
        }
      >
        <Card aria-label={t("workshop.cardLabel")}>
          <CardBody>
            <form onSubmit={rebuild} noValidate className="form-stack">
              <Segmented label={t("workshop.projection")} options={projections.map((p) => ({ value: p.name, label: p.label() }))} value={name} onChange={setName} fill />
              <Input label={t("workshop.key")} type="password" autoComplete="off" value={key} onChange={(e) => setKey(e.target.value)} />
              <Button variant="primary" size="lg" type="submit" loading={busy}>{busy ? t("common.sending") : t("workshop.rebuild")}</Button>
              {message && <Notice tone={message.tone === "ok" ? "ok" : "error"}>{message.text}</Notice>}
            </form>
          </CardBody>
        </Card>
      </PageGrid>
    </>
  );
}
