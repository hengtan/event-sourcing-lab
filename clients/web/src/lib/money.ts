import { tenantCurrency } from "./claims";
import { getLocale, intlLocale } from "./i18n";

export const localeFor = (currency: string = tenantCurrency()): string => intlLocale(currency);

const formats = new Map<string, Intl.NumberFormat>();

export function formatMoney(value: number, currency: string = tenantCurrency()): string {
  const locale = intlLocale(currency);
  const key = `${locale}:${currency}`;
  let format = formats.get(key);
  if (!format) {
    format = new Intl.NumberFormat(locale, { style: "currency", currency });
    formats.set(key, format);
  }

  return format.format(value);
}

export function parseAmount(raw: string): number | undefined {
  const text = raw.trim();
  const cleaned = getLocale() === "pt-BR" ? text.replace(/\./g, "").replace(",", ".") : text.replace(/,/g, "");
  if (!/^\d+(\.\d{1,2})?$/.test(cleaned)) return undefined;
  const value = Number(cleaned);
  return value > 0 ? value : undefined;
}

export const isAccountId = (raw: string): boolean =>
  /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(raw.trim());

export function currencySymbol(currency: string = tenantCurrency()): string {
  const part = new Intl.NumberFormat(intlLocale(currency), { style: "currency", currency }).formatToParts(0).find((p) => p.type === "currency");
  return part?.value ?? currency;
}

export const toCents = (value: number): number => Math.round(value * 100);

export const fromCents = (cents: number): number => cents / 100;

export interface MoneyPart {
  kind: "currency" | "cents" | "plain";
  text: string;
}

export function moneyParts(value: number, currency: string = tenantCurrency()): MoneyPart[] {
  const locale = intlLocale(currency);
  const key = `${locale}:${currency}`;
  let format = formats.get(key);
  if (!format) {
    format = new Intl.NumberFormat(locale, { style: "currency", currency });
    formats.set(key, format);
  }
  const parts: MoneyPart[] = [];
  for (const p of format.formatToParts(value)) {
    const kind = p.type === "currency" ? "currency" : p.type === "decimal" || p.type === "fraction" ? "cents" : "plain";
    const last = parts[parts.length - 1];
    if (last && last.kind === kind) last.text += p.value;
    else parts.push({ kind, text: p.value });
  }
  for (let i = 1; i < parts.length; i++) {
    const prev = parts[i - 1]!;
    const part = parts[i]!;
    const space = /^\s+/.exec(part.text);
    if (prev.kind === "currency" && part.kind === "plain" && space) {
      prev.text += space[0];
      part.text = part.text.slice(space[0].length);
    }
  }
  return parts.filter((p) => p.text !== "");
}
