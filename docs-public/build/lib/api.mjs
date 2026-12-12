process.env.DOCS_OPENAPI_DIAGRAM_LINKS = "off";
process.env.DOCS_API_SERVERS ??= "proxy";
const { mergeSpec, operationsOf, examplesOf } = await import("../../../docs-site/scripts/openapi-merge.mjs");
const { manifest } = await import("../../../docs-site/scripts/lib.mjs");

const LOCALE = { en: "en", pt: "pt-BR" };
export const SERVICES = manifest.services;

export function specFor(service, locale) {
  const { spec, missing } = mergeSpec(service, LOCALE[locale]);
  return { spec, missing };
}

export function rowsFor(service, locale) {
  const { spec } = specFor(service, locale);
  return operationsOf(spec).map(({ path, method, operation }) => ({
    method: method.toUpperCase(),
    path,
    summary: operation.summary ?? "",
    id: operation.operationId,
    auth: Array.isArray(operation.security) && operation.security.length > 0,
    tag: operation.tags?.[0] ?? "",
  }));
}

export function exampleFor(service, opId, locale) {
  const { spec } = specFor(service, locale);
  const found = operationsOf(spec).find((o) => o.operation.operationId === opId);
  if (!found) throw new Error(`unknown operation ${service}.${opId}`);
  const ex = examplesOf(service)[opId];
  if (!ex) throw new Error(`no example for ${service}.${opId}`);
  const base = service === "bff" ? "" : `/api/${service}`;
  return { method: found.method.toUpperCase(), path: found.path, base, request: ex.request, responses: ex.responses ?? {}, needsKey: (found.operation.parameters ?? []).some((p) => p.name === "Idempotency-Key"), auth: Array.isArray(found.operation.security) && found.operation.security.length > 0, summary: found.operation.summary };
}

export const versionOf = (service) => specFor(service, "en").spec.info?.version ?? "1.0.0";
export const titleOf = (service, locale) => specFor(service, locale).spec.info?.title ?? service;
