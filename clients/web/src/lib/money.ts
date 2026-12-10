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
