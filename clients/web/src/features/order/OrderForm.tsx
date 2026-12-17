import { useCallback, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import type { OrdersApi } from "../../lib/lab";
import { t } from "../../lib/i18n";
import { currencySymbol, parseAmount } from "../../lib/money";
import { customerId } from "../../lib/storage";
import { Amount, Button, Money, Card, CardBody, CardHeader, Description, Input, MoneyInput, Notice, PageGrid, PageHeader } from "../../ui";
import { PackagePlus } from "lucide-react";
import { useStart } from "../../lib/useStart";

interface Input {
  customerId: string;
  customerEmail: string;
  lines: { sku: string; quantity: number; unitPrice: number }[];
}

interface Props {
  api: OrdersApi;
  onStarted: (orderId: string) => void;
}

export function OrderForm({ api, onStarted }: Props) {
  const [email, setEmail] = useState("cliente@example.com");
  const [sku, setSku] = useState("SKU-DEMO");
  const [quantity, setQuantity] = useState("1");
  const [price, setPrice] = useState("49,90");
  const [problem, setProblem] = useState<string>();
  const [stock, setStock] = useState<string>();

  const send = useCallback((input: Input, key: string) => api.orders.POST("/orders", { params: { header: { "Idempotency-Key": key } }, body: input }), [api]);
  const { start, busy, error } = useStart(send);

  async function submit(event: FormEvent) {
    event.preventDefault();
    const unitPrice = parseAmount(price);
    const count = Number(quantity);
    if (!email.includes("@")) return setProblem(t("order.invalidEmail"));
    if (!sku.trim()) return setProblem(t("order.needSku"));
    if (!Number.isInteger(count) || count < 1) return setProblem(t("order.badQuantity"));
    if (unitPrice === undefined) return setProblem(t("order.badPrice"));
    setProblem(undefined);
    const placed = await start({ customerId: customerId(), customerEmail: email.trim(), lines: [{ sku: sku.trim(), quantity: count, unitPrice }] });
    if (placed) onStarted(placed.orderId);
  }

  async function restock() {
    const target = sku.trim();
    if (!target) return setProblem(t("order.needSkuRestock"));
    setProblem(undefined);
    try {
      const result = await api.inventory.PUT("/stock/{sku}", { params: { path: { sku: target }, header: {} }, body: { available: 10 } });
      if (result.data) setStock(t("order.stockLevel", { sku: result.data.sku, available: result.data.available }));
      else setProblem(t(result.response.status === 403 ? "order.restockStaffOnly" : "order.restockFailed"));
    } catch (e) {
      setProblem(explain(e));
    }
  }

  const priceCents = parseAmount(price);
  const count = Number(quantity);
  const totalCents = priceCents !== undefined && Number.isInteger(count) && count > 0 ? Math.round(priceCents * 100) * count : undefined;

  const summary = (
    <Card aria-label={t("order.summary")}>
      <CardHeader title={t("order.summary")} />
      <CardBody>
        <Description
          items={[
            { term: t("order.sku"), value: sku.trim() || "-" },
            { term: t("order.quantity"), value: Number.isInteger(count) && count > 0 ? count : "-" },
            { term: t("order.price"), value: priceCents === undefined ? "-" : <Money value={priceCents} /> },
          ]}
        />
        <div className="order-total">
          <span className="order-total-label">{t("order.total")}</span>
          <Amount value={totalCents === undefined ? 0 : totalCents / 100} size="xl" />
        </div>
        <Button variant="primary" size="lg" block type="submit" loading={busy}>{busy ? t("common.sending") : t("order.submit")}</Button>
        {(problem ?? error) && <Notice tone="error">{problem ?? error}</Notice>}
        <p className="aside-note">{t("order.note")}</p>
      </CardBody>
    </Card>
  );

  return (
    <>
      <PageHeader title={t("order.formTitle")} description={t("order.formLede")} />
      <form onSubmit={submit} noValidate>
        <PageGrid aside={summary}>
          <Card aria-label={t("order.formLabel")}>
            <CardHeader title={t("order.formLabel")} />
            <CardBody>
              <Input label={t("order.email")} type="email" value={email} onChange={(e) => setEmail(e.target.value)} autoComplete="off" />
              <div className="form-line">
                <Input label={t("order.sku")} value={sku} onChange={(e) => setSku(e.target.value)} autoComplete="off" />
                <Button icon={PackagePlus} onClick={() => void restock()}>{t("order.restock")}</Button>
              </div>
              <div className="form-pair">
                <Input label={t("order.quantity")} inputMode="numeric" value={quantity} onChange={(e) => setQuantity(e.target.value)} />
                <MoneyInput label={t("order.price")} currency={currencySymbol()} value={price} onChange={(e) => setPrice(e.target.value)} />
              </div>
              {stock && <Notice tone="ok">{stock}</Notice>}
            </CardBody>
          </Card>
        </PageGrid>
      </form>
    </>
  );
}
