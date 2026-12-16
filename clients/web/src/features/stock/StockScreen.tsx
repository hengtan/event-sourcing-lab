import { useState, type FormEvent } from "react";
import { explain, messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { OrdersApi } from "../../lib/lab";
import { Search } from "lucide-react";
import { Button, Card, CardBody, CardHeader, Input, Notice, PageGrid, PageHeader } from "../../ui";

interface Level {
  sku: string;
  available: number;
}

export function StockScreen({ api }: { api: Pick<OrdersApi, "inventory"> }) {
  const [sku, setSku] = useState("SKU-DEMO");
  const [level, setLevel] = useState<Level>();
  const [target, setTarget] = useState("10");
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);

  async function look(event?: FormEvent) {
    event?.preventDefault();
    const name = sku.trim();
    if (!name) return setError(t("stock.needSku"));
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.inventory.GET("/stock/{sku}", { params: { path: { sku: name }, header: {} } });
      if (result.data) setLevel(result.data);
      else setError(messageFor(result.error));
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  async function save() {
    const name = sku.trim();
    const available = Number(target);
    if (!name) return setError(t("stock.needSku"));
    if (!Number.isInteger(available) || available < 0) return setError(t("stock.badQuantity"));
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.inventory.PUT("/stock/{sku}", { params: { path: { sku: name }, header: {} }, body: { available } });
      if (result.data) setLevel(result.data);
      else setError(result.response.status === 403 ? t("order.restockStaffOnly") : messageFor(result.error));
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <PageHeader title={t("stock.title")} description={t("stock.lede")} />
      <PageGrid
        aside={
          <Card aria-label={t("stock.current")}>
            <CardHeader title={t("stock.current")} />
            <CardBody>
              {level ? (
                <div className="stock-level">
                  <span className="stock-number num" data-testid="stock-available">{level.available}</span>
                  <span className="stock-unit">{level.available === 1 ? t("stock.unitOf") : t("stock.unitsOf")} {level.sku}</span>
                </div>
              ) : (
                <p className="aside-note">{t("stock.noneYet")}</p>
              )}
            </CardBody>
          </Card>
        }
      >
        <Card aria-label={t("stock.cardLabel")}>
          <CardBody>
            <form onSubmit={look} className="form-line" noValidate>
              <Input label={t("order.sku")} value={sku} onChange={(e) => setSku(e.target.value)} autoComplete="off" />
              <Button type="submit" icon={Search} loading={busy}>{t("stock.look")}</Button>
            </form>
            <div className="form-line">
              <Input label={t("stock.newQuantity")} inputMode="numeric" value={target} onChange={(e) => setTarget(e.target.value)} />
              <Button variant="primary" onClick={() => void save()} loading={busy}>{t("stock.set")}</Button>
            </div>
            {error && <Notice tone="error">{error}</Notice>}
          </CardBody>
        </Card>
      </PageGrid>
    </>
  );
}
