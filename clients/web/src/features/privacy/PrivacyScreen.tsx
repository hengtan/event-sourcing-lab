import { ShieldCheck, Trash2 } from "lucide-react";
import { useState } from "react";
import { explain, messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { OrdersApi } from "../../lib/lab";
import { formatMoney, isAccountId } from "../../lib/money";
import { customerId, lastOrder } from "../../lib/storage";
import { headline, type OrderSnapshot } from "../order/model";
import { readOrder } from "../order/useOrder";
import { Badge, Button, Card, CardBody, CardHeader, EmptyState, Input, Notice, PageGrid, PageHeader } from "../../ui";

export const erased = "[erased]";

export function PrivacyScreen({ api }: { api: OrdersApi }) {
  const [customer, setCustomer] = useState(() => customerId());
  const [order, setOrder] = useState(() => lastOrder());
  const [snapshot, setSnapshot] = useState<OrderSnapshot>();
  const [confirming, setConfirming] = useState(false);
  const [done, setDone] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();

  async function look(): Promise<boolean> {
    const id = order.trim().toLowerCase();
    if (!isAccountId(id)) {
      setError(t("privacy.needOrder"));
      return false;
    }
    try {
      setSnapshot(await readOrder(api, id));
      return true;
    } catch (e) {
      setError(explain(e));
      return false;
    }
  }

  async function consult() {
    setBusy(true);
    setError(undefined);
    await look();
    setBusy(false);
  }

  async function erase() {
    const id = customer.trim().toLowerCase();
    if (!isAccountId(id)) return setError(t("privacy.needCustomer"));
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.orders.DELETE("/customers/{customerId}/personal-data", { params: { path: { customerId: id }, header: {} } });
      if (!result.response.ok) {
        setError(messageFor(result.error));
        return;
      }
      setDone(true);
      setConfirming(false);
      if (isAccountId(order.trim())) await look();
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  const result = snapshot ? (
    <Card aria-label={t("privacy.after")}>
      <CardHeader title={headline(snapshot.order.status)} description={t("privacy.total", { amount: formatMoney(snapshot.order.total) })} />
      <CardBody>
        <ul className="msg-list" aria-label={t("privacy.messages")}>
          {snapshot.reactions.notifications.map((n, i) => (
            <li key={`${n.kind}-${i}`}>
              <span>{n.recipient === erased ? t("privacy.erasedValue") : (n.recipient ?? t("privacy.noRecipient"))}</span>
              <Badge>{n.kind}</Badge>
            </li>
          ))}
          {snapshot.reactions.notifications.length === 0 && <li><span className="muted">{t("privacy.noMessages")}</span></li>}
        </ul>
      </CardBody>
    </Card>
  ) : (
    <Card aria-label={t("privacy.after")}>
      <EmptyState icon={ShieldCheck} title={t("privacy.emptyTitle")}>{t("privacy.emptyText")}</EmptyState>
    </Card>
  );

  return (
    <>
      <PageHeader title={t("privacy.title")} description={t("privacy.lede")} />
      <PageGrid aside={result}>
        <Card aria-label={t("privacy.cardLabel")}>
          <CardBody>
            <Input label={t("privacy.customerId")} value={customer} onChange={(e) => setCustomer(e.target.value)} autoComplete="off" />
            <Input label={t("privacy.orderId")} placeholder={t("privacy.orderPlaceholder")} value={order} onChange={(e) => setOrder(e.target.value)} autoComplete="off" />
            <div className="form-actions">
              <Button onClick={() => void consult()} loading={busy}>{t("privacy.consult")}</Button>
              {!confirming && !done && <Button variant="danger" icon={Trash2} onClick={() => setConfirming(true)} disabled={busy}>{t("privacy.erase")}</Button>}
            </div>
            {confirming && (
              <div className="confirm" role="group" aria-label={t("privacy.confirmGroup")}>
                <p>{t("privacy.confirmText")}</p>
                <div className="form-actions">
                  <Button variant="danger" onClick={() => void erase()} loading={busy}>{t("privacy.yes")}</Button>
                  <Button variant="ghost" onClick={() => setConfirming(false)} disabled={busy}>{t("common.cancel")}</Button>
                </div>
              </div>
            )}
            {done && <Notice tone="ok">{t("privacy.done")}</Notice>}
            {error && <Notice tone="error">{error}</Notice>}
          </CardBody>
        </Card>
      </PageGrid>
    </>
  );
}
