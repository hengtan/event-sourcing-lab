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

const exactFormats = new Map<string, Intl.NumberFormat>();

/**
 * Money with up to four decimal places, for the rare figure that must not be rounded away, such as a remainder
 * smaller than one cent.
 */
export function formatMoneyExact(value: number, currency: string = tenantCurrency()): string {
  const locale = intlLocale(currency);
  const key = `${locale}:${currency}`;
  let format = exactFormats.get(key);
  if (!format) {
    format = new Intl.NumberFormat(locale, { style: "currency", currency, maximumFractionDigits: 4 });
    exactFormats.set(key, format);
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
  side?: "pre" | "post";
  spaced?: boolean;
}

const numeric = new Set(["integer", "group", "decimal", "fraction"]);

function partsOf(format: Intl.NumberFormat, value: number, centsApart: boolean, upperCompact: boolean): MoneyPart[] {
  const parts: MoneyPart[] = [];
  let numberSeen = false;
  for (const p of format.formatToParts(value)) {
    if (numeric.has(p.type)) numberSeen = true;
    const kind = p.type === "currency" ? "currency" : centsApart && (p.type === "decimal" || p.type === "fraction") ? "cents" : "plain";
    const text = upperCompact && p.type === "compact" ? p.value.toLocaleUpperCase() : p.value;
    const last = parts[parts.length - 1];
    if (last && last.kind === kind && kind !== "currency") last.text += text;
    else parts.push({ kind, text, side: kind === "currency" ? (numberSeen ? "post" : "pre") : undefined });
  }
  for (let i = 0; i < parts.length; i++) {
    const part = parts[i]!;
    if (part.kind !== "currency") continue;
    const prev = parts[i - 1];
    const next = parts[i + 1];
    if (part.side === "pre" && next?.kind === "plain") {
      const space = /^\s+/.exec(next.text);
      if (space) {
        part.text += space[0];
        next.text = next.text.slice(space[0].length);
      }
    } else if (part.side === "post" && prev?.kind === "plain") {
      const space = /\s+$/.exec(prev.text);
      if (space) {
        part.text = space[0] + part.text;
        prev.text = prev.text.slice(0, prev.text.length - space[0].length);
      }
    }
    part.spaced = /^\s|\s$/.test(part.text);
  }
  return parts.filter((p) => p.text !== "");
}

export function moneyParts(value: number, currency: string = tenantCurrency()): MoneyPart[] {
  const locale = intlLocale(currency);
  const key = `${locale}:${currency}`;
  let format = formats.get(key);
  if (!format) {
    format = new Intl.NumberFormat(locale, { style: "currency", currency });
    formats.set(key, format);
  }
  return partsOf(format, value, true, false);
}

const compactFormats = new Map<string, Intl.NumberFormat>();

export function compactMoneyParts(value: number, currency: string = tenantCurrency()): MoneyPart[] {
  const locale = intlLocale(currency);
  const small = Math.abs(value) < 1000;
  const key = `${locale}:${currency}:${small}`;
  let format = compactFormats.get(key);
  if (!format) {
    format = new Intl.NumberFormat(locale, { style: "currency", currency, notation: "compact", compactDisplay: "short", minimumFractionDigits: 0, maximumFractionDigits: small ? 0 : 1 });
    compactFormats.set(key, format);
  }
  return partsOf(format, value, false, locale.startsWith("en"));
}
