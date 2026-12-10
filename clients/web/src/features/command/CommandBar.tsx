import { CornerDownLeft, Search } from "lucide-react";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { LabApi } from "../../lib/lab";
import { isAccountId } from "../../lib/money";
import { Dialog, Notice } from "../../ui";

interface Command {
  label: string;
  hint: string;
  hash: string;
  words: string;
}

export const commands = (): readonly Command[] => [
  { label: t("palette.accounts"), hint: t("palette.accountsHint"), hash: "#/", words: t("palette.accountsWords") },
  { label: t("palette.transfer"), hint: t("palette.transferHint"), hash: "#/transfers", words: t("palette.transferWords") },
  { label: t("palette.order"), hint: t("palette.orderHint"), hash: "#/orders", words: t("palette.orderWords") },
  { label: t("palette.stock"), hint: t("palette.stockHint"), hash: "#/stock", words: t("palette.stockWords") },
  { label: t("palette.privacy"), hint: t("palette.privacyHint"), hash: "#/privacy", words: t("palette.privacyWords") },
  { label: t("palette.operations"), hint: t("palette.operationsHint"), hash: "#/operations", words: t("palette.operationsWords") },
  { label: t("palette.workshop"), hint: t("palette.workshopHint"), hash: "#/workshop", words: t("palette.workshopWords") },
];

const fold = (text: string): string => text.normalize("NFD").replace(/[̀-ͯ]/g, "").toLowerCase().trim();

export const matching = (text: string): Command[] => {
  const query = fold(text);
  const all = commands();
  return query ? all.filter((c) => fold(`${c.label} ${c.words}`).includes(query)) : [...all];
};

export async function resolveId(api: LabApi, id: string): Promise<string | undefined> {
  const path = { id };
  const [account, transfer, order] = await Promise.all([
    api.accounts.GET("/accounts/{id}/ledger", { params: { path, header: {} } }),
    api.transfers.GET("/transfers/{id}", { params: { path, header: {} } }),
    api.orders.GET("/orders/{id}", { params: { path, header: {} } }),
  ]);
  if (account.data) return `#/accounts/${id}`;
  if (transfer.data) return `#/transfers/${id}`;
  if (order.data) return `#/orders/${id}`;
  return undefined;
}

interface Props {
  api: LabApi;
  navigate: (hash: string) => void;
}

export function CommandBar({ api, navigate }: Props) {
  const [open, setOpen] = useState(false);
  const [text, setText] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const trigger = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        setOpen((value) => !value);
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  useEffect(() => {
    if (open) return;
    setText("");
    setError(undefined);
  }, [open]);

  const go = (hash: string) => {
    setOpen(false);
    navigate(hash);
  };

  async function submit(event: FormEvent) {
    event.preventDefault();
    const raw = text.trim().toLowerCase();
    setError(undefined);
    if (isAccountId(raw)) {
      setBusy(true);
      try {
        const hash = await resolveId(api, raw);
        if (hash) go(hash);
        else setError(t("palette.notFound"));
      } catch (e) {
        setError(explain(e));
      } finally {
        setBusy(false);
      }
      return;
    }
    const first = matching(text)[0];
    if (first) go(first.hash);
    else setError(t("palette.noMatch"));
  }

  return (
    <>
      <button ref={trigger} className="cmd-trigger" type="button" onClick={() => setOpen(true)} aria-keyshortcuts="Meta+K Control+K">
        <Search size={15} aria-hidden="true" />
        <span className="cmd-text">{t("nav.commands")}</span>
        <kbd className="cmd-kbd" aria-hidden="true">⌘K</kbd>
      </button>
      <Dialog
        open={open}
        onOpenChange={setOpen}
        title={t("palette.title")}
        variant="palette"
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          trigger.current?.focus();
        }}
      >
        <form onSubmit={submit} noValidate className="palette-form">
          <Search size={18} aria-hidden="true" />
          <input className="palette-input" aria-label={t("palette.inputLabel")} placeholder={t("palette.placeholder")} value={text} onChange={(e) => setText(e.target.value)} autoComplete="off" />
        </form>
        <ul className="palette-list">
          {matching(text).map((c) => (
            <li key={c.hash}>
              <button className="palette-item" type="button" onClick={() => go(c.hash)}>
                <span className="palette-label">{c.label}</span>
                <span className="palette-hint">{c.hint}</span>
                <CornerDownLeft size={14} aria-hidden="true" className="palette-enter" />
              </button>
            </li>
          ))}
        </ul>
        {busy && <p className="palette-note" aria-live="polite">{t("palette.searching")}</p>}
        {error && <div className="palette-note"><Notice tone="error">{error}</Notice></div>}
      </Dialog>
    </>
  );
}
