import { useEffect, useRef, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import type { LabApi } from "../../lib/lab";
import { isAccountId } from "../../lib/money";

interface Command {
  label: string;
  hint: string;
  hash: string;
  words: string;
}

export const commands: readonly Command[] = [
  { label: "Contas", hint: "Abrir ou ver uma conta", hash: "#/", words: "contas conta abrir saldo" },
  { label: "Nova transferência", hint: "Saga orquestrada", hash: "#/transfers", words: "transferir transferencia saga mover" },
  { label: "Novo pedido", hint: "Coreografia entre serviços", hash: "#/orders", words: "pedido comprar checkout loja" },
  { label: "Estoque", hint: "Ver e ajustar um SKU", hash: "#/stock", words: "estoque sku produto quantidade" },
  { label: "Privacidade", hint: "Apagar dados pessoais", hash: "#/privacy", words: "privacidade apagar lgpd dados pessoais" },
  { label: "Oficina", hint: "Reconstruir uma projeção", hash: "#/workshop", words: "oficina projecao reconstruir rebuild replay" },
];

const fold = (text: string): string => text.normalize("NFD").replace(/[̀-ͯ]/g, "").toLowerCase().trim();

export const matching = (text: string): Command[] => {
  const query = fold(text);
  return query ? commands.filter((c) => fold(`${c.label} ${c.words}`).includes(query)) : [...commands];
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
  const input = useRef<HTMLInputElement>(null);
  const dialog = useRef<HTMLDivElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const opener = useRef<Element | null>(null);
  const wasOpen = useRef(false);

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
    if (open) {
      wasOpen.current = true;
      opener.current = document.activeElement;
      input.current?.focus();
      return;
    }
    if (!wasOpen.current) return;
    wasOpen.current = false;
    setText("");
    setError(undefined);
    const back = opener.current instanceof HTMLElement && opener.current !== document.body ? opener.current : trigger.current;
    back?.focus();
    opener.current = null;
  }, [open]);

  const trap = (event: React.KeyboardEvent) => {
    if (event.key === "Escape") return setOpen(false);
    if (event.key !== "Tab" || !dialog.current) return;
    const items = [...dialog.current.querySelectorAll<HTMLElement>("input, button")].filter((el) => !el.hasAttribute("disabled"));
    const first = items[0];
    const last = items[items.length - 1];
    if (!first || !last) return;
    if (event.shiftKey && document.activeElement === first) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && document.activeElement === last) {
      event.preventDefault();
      first.focus();
    }
  };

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
        else setError("Não achamos esse identificador em nenhum serviço.");
      } catch (e) {
        setError(explain(e));
      } finally {
        setBusy(false);
      }
      return;
    }
    const first = matching(text)[0];
    if (first) go(first.hash);
    else setError("Nenhum comando corresponde.");
  }

  return (
    <>
      <button ref={trigger} className="kbd" type="button" onClick={() => setOpen(true)} aria-keyshortcuts="Meta+K Control+K">Comandos ⌘K</button>
      {open && (
        <div className="scrim" onMouseDown={() => setOpen(false)}>
          <div ref={dialog} className="palette" role="dialog" aria-modal="true" aria-label="Comandos" onMouseDown={(e) => e.stopPropagation()} onKeyDown={trap}>
            <form onSubmit={submit} noValidate>
              <input ref={input} className="palette-input" aria-label="Comando ou identificador" placeholder="Cole um id ou digite uma ação" value={text} onChange={(e) => setText(e.target.value)} />
            </form>
            <ul className="list palette-list">
              {matching(text).map((c) => (
                <li key={c.hash}>
                  <button className="link" type="button" onClick={() => go(c.hash)}>{c.label}</button>
                  <span className="note" style={{ margin: 0 }}>{c.hint}</span>
                </li>
              ))}
            </ul>
            {busy && <p className="note" aria-live="polite">Procurando nos serviços…</p>}
            {error && <p className="error" role="alert">{error}</p>}
          </div>
        </div>
      )}
    </>
  );
}
