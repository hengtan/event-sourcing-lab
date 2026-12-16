import { brand } from "../../brand";
import { t } from "../../lib/i18n";
import { formatMoney } from "../../lib/money";
import { maskOf } from "../account/useAccounts";
import { clock, dateTimeOf, headline, stepStatusText, stepsFrom, type TransferView } from "./model";

export const RECEIPT_WIDTH = 46;

export interface ReceiptSource {
  transfer: TransferView;
  amount?: number | null;
  currency?: string;
  from?: string | null;
  to?: string | null;
  startedAt?: string | null;
  generatedAt: Date;
}

export interface ReceiptFact {
  key: "status" | "amount" | "from" | "to" | "date" | "fee" | "arrival";
  term: string;
  value: string;
}

export interface ReceiptStep {
  label: string;
  status: string;
  at?: string;
}

/** The code a receipt is filed under: the receipt code when the transfer has one, otherwise the operation id. */
export const receiptKeyOf = (transfer: TransferView): string => transfer.receiptCode ?? transfer.transferId;

const plain = (text: string): string => text.replace(/[\u00a0\u202f]/g, " ");

/**
 * The facts every copy of the receipt shows, in order. Accounts appear only masked, so neither the copied text nor the
 * printed sheet carries a full account id.
 */
export function receiptFacts(source: ReceiptSource): ReceiptFact[] {
  const { transfer, amount, currency, from, to, startedAt } = source;
  const facts: ReceiptFact[] = [{ key: "status", term: t("transfer.status"), value: headline(transfer.status) }];
  if (amount !== undefined && amount !== null) facts.push({ key: "amount", term: t("transfer.amount"), value: plain(formatMoney(amount, currency)) });
  if (from) facts.push({ key: "from", term: t("transfer.from"), value: maskOf(from) });
  if (to) facts.push({ key: "to", term: t("transfer.to"), value: maskOf(to) });
  if (startedAt) facts.push({ key: "date", term: t("transfer.date"), value: plain(dateTimeOf(startedAt, currency)) });
  facts.push({ key: "fee", term: t("transfer.fee"), value: t("transfer.noFee") }, { key: "arrival", term: t("transfer.arrival"), value: t("transfer.instant") });
  return facts;
}

export function receiptSteps(source: ReceiptSource): ReceiptStep[] {
  const { transfer, currency } = source;
  return stepsFrom(transfer.history, transfer.steps).map((step) => ({
    label: step.label,
    status: stepStatusText(step, false),
    at: step.at ? plain(clock(step.at, currency)) : undefined,
  }));
}

function row(label: string, value: string, width: number): string[] {
  const gap = width - label.length - value.length;
  if (gap >= 1) return [label + " ".repeat(gap) + value];
  return [label, value.padStart(width)];
}

const center = (text: string, width: number): string => " ".repeat(Math.max(0, Math.floor((width - text.length) / 2))) + text;

/**
 * The receipt as plain monospace text, at most `width` columns wide and in the reader's language, for pasting into a
 * chat or an email where the formatted page would be lost.
 */
export function transferText(source: ReceiptSource, width = RECEIPT_WIDTH): string {
  const { transfer, currency, generatedAt } = source;
  const rule = "-".repeat(width);
  const strong = "=".repeat(width);
  const lines: string[] = [center(brand.name, width), center(t("transfer.sheetTitle").toUpperCase(), width), strong];
  for (const fact of receiptFacts(source)) lines.push(...row(fact.term, fact.value, width));
  lines.push(rule, t("transfer.stepByStep").toUpperCase());
  for (const step of receiptSteps(source)) lines.push(...row(step.label, step.at ? `${step.status} ${step.at}` : step.status, width));
  lines.push(rule);
  if (transfer.receiptCode) lines.push(...row(t("transfer.receiptCode"), transfer.receiptCode, width));
  lines.push(...row(t("transfer.operationId"), transfer.transferId, width));
  lines.push(strong, center(t("transfer.generated", { when: plain(dateTimeOf(generatedAt.toISOString(), currency)) }), width));
  return lines.map((line) => line.trimEnd()).join("\n") + "\n";
}

export function hashOf(text: string): number {
  let hash = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) {
    hash ^= text.charCodeAt(i);
    hash = Math.imul(hash, 0x01000193);
  }
  return hash >>> 0;
}

function sequence(seed: number): () => number {
  let state = seed || 0x9e3779b9;
  return () => {
    state ^= state << 13;
    state ^= state >>> 17;
    state ^= state << 5;
    state >>>= 0;
    return state;
  };
}

const GUARD = [1, 1, 1] as const;

/**
 * Bar and gap widths, alternating and starting with a bar, drawn from the receipt code. The same code always draws
 * the same barcode, whatever its letter case, and the guards at both ends frame it. It is a picture that identifies
 * the receipt at a glance, not a scannable symbology: the code printed beside it is what a person types.
 */
export function barcodeOf(code: string, modules = 41): number[] {
  const next = sequence(hashOf(code.toLowerCase()));
  const body: number[] = [];
  for (let i = 0; i < modules; i++) body.push(1 + (next() % (i % 2 === 0 ? 4 : 3)));
  return [...GUARD, 2, ...body, 2, ...GUARD];
}
