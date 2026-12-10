import { useEffect, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AuthApi } from "../../lib/lab";
import { KeyRound } from "lucide-react";
import { Badge, Button, Card, CardBody, CardHeader, Description, Input, Notice, PageGrid, PageHeader, Skeleton } from "../../ui";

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
        setMessage({ tone: "ok", text: t("security.enabledNow") });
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
      <PageHeader title={t("security.title")} description={email ? t("security.connected", { email }) : t("security.loadingData")} />
      <PageGrid
        aside={
          <Card>
            <CardHeader title={t("nav.account")} />
            <CardBody>
              <Description
                items={[
                  { term: t("signin.email"), value: email || <Skeleton width={140} height={14} /> },
                  { term: t("security.cardLabel"), value: enabled === undefined ? <Skeleton width={56} height={18} /> : <Badge tone={enabled ? "ok" : "neutral"} dot>{enabled ? t("security.statusOn") : t("security.statusOff")}</Badge> },
                ]}
              />
            </CardBody>
          </Card>
        }
      >
        <Card aria-label={t("security.cardLabel")}>
          <CardHeader title={t("security.cardLabel")} action={enabled === undefined ? <Skeleton width={72} height={22} /> : <Badge tone={enabled ? "ok" : "neutral"} dot>{enabled ? t("security.statusOn") : t("security.statusOff")}</Badge>} />
          <CardBody>
            {enabled === undefined && !message && <p className="muted" role="status">{t("security.checking")}</p>}
            {enabled && <Notice tone="ok">{t("security.on")}</Notice>}
            {enabled === false && !enrollment && (
              <>
                <p className="muted">{t("security.explain")}</p>
                <div><Button variant="primary" icon={KeyRound} onClick={begin} loading={busy}>{t("security.activate")}</Button></div>
              </>
            )}
            {enrollment && (
              <form onSubmit={confirm} noValidate className="form-stack">
                <p className="muted">{t("security.enrollNote")}</p>
                <code className="secret" aria-label={t("security.keyLabel")}>{enrollment.secret}</code>
                <div className="form-line">
                  <Input label={t("security.codeLabel")} inputMode="numeric" autoComplete="one-time-code" maxLength={6} value={code} onChange={(e) => setCode(e.target.value)} />
                  <Button variant="primary" type="submit" loading={busy} disabled={code.length !== 6}>{t("common.confirm")}</Button>
                </div>
              </form>
            )}
            {message && message.tone === "error" && <Notice tone="error">{message.text}</Notice>}
            {message && message.tone === "ok" && <Notice tone="ok">{message.text}</Notice>}
          </CardBody>
        </Card>
      </PageGrid>
    </>
  );
}
