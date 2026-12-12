import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { REPO, SITE, manifest, readJson, stringsOf } from "./lib.mjs";

const METHODS = ["get", "put", "post", "delete", "patch", "options", "head"];

export function overlayOf(locale, service) {
  return readJson(join(SITE, "openapi-i18n", locale, `${service}.json`));
}

export function examplesOf(service) {
  const file = join(SITE, "openapi-examples", `${service}.json`);
  return existsSync(file) ? readJson(file) : {};
}

export function operationsOf(spec) {
  const found = [];
  for (const [path, item] of Object.entries(spec.paths)) {
    for (const method of METHODS) if (item[method]) found.push({ path, method, operation: item[method] });
  }
  return found;
}

export function jsonContent(node) {
  return node?.content?.["application/json"] ?? null;
}

function translate(node, strings, missing) {
  if (Array.isArray(node)) return node.map((n) => translate(n, strings, missing));
  if (node && typeof node === "object") {
    const copy = {};
    for (const [key, value] of Object.entries(node)) {
      if ((key === "description" || key === "summary") && typeof value === "string") {
        if (!(value in strings)) missing.add(value);
        copy[key] = strings[value] ?? value;
      } else copy[key] = translate(value, strings, missing);
    }
    return copy;
  }
  return node;
}

export function serverFor(service, mode = process.env.DOCS_API_SERVERS ?? "proxy") {
  if (mode === "local") return { url: `http://localhost:${manifest.servicePorts[service]}`, description: "Local stack (make up-services)" };
  return service === "bff" ? { url: "/", description: "Same origin" } : { url: `/api/${service}`, description: "Same origin, through the BFF" };
}

export function mergeSpec(service, locale) {
  const contract = readJson(join(REPO, "contracts/openapi", `${service}.json`));
  const overlay = overlayOf(locale, service);
  const examples = examplesOf(service);
  const missing = new Set();
  const spec = translate(contract, stringsOf(locale), missing);
  spec.info = { ...spec.info, title: overlay.info.title, description: overlay.info.description };
  const diagrams = readJson(join(SITE, "content/diagrams.json"));
  const links = readJson(join(SITE, "content/diagram-links.json"))[service] ?? {};
  const base = (process.env.DOCS_BASE_URL ?? "/docs/").replace(/\/?$/, "/");
  const see = (tag) => {
    if (process.env.DOCS_OPENAPI_DIAGRAM_LINKS === "off") return "";
    const ids = links[tag] ?? [];
    if (!ids.length) return "";
    const items = ids.map((id) => `[${diagrams[id].title[locale]}](${base}${locale === "en" ? "en/" : ""}diagrams#${id})`);
    return `\n\n${locale === "en" ? "Diagrams" : "Diagramas"}: ${items.join(", ")}.`;
  };
  spec.tags = (contract.tags ?? []).map((t) => ({ name: t.name, description: `${overlay.tags[t.name]}${see(t.name)}` }));
  spec.servers = [serverFor(service)];
  const byId = new Map(operationsOf(spec).map((o) => [o.operation.operationId, o.operation]));
  for (const [id, text] of Object.entries(overlay.operations)) {
    const op = byId.get(id);
    if (!op) throw new Error(`${locale}/${service}: overlay names an operation that is not in the contract: ${id}`);
    op.summary = text.summary;
    op.description = text.description;
  }
  for (const [id, example] of Object.entries(examples)) {
    const op = byId.get(id);
    if (!op) throw new Error(`examples/${service}: unknown operation ${id}`);
    if (example.request !== undefined) {
      const content = jsonContent(op.requestBody);
      if (!content) throw new Error(`examples/${service}.${id}: the contract has no JSON request body`);
      content.example = example.request;
    }
    for (const [code, body] of Object.entries(example.responses ?? {})) {
      const response = op.responses[code];
      if (!response) throw new Error(`examples/${service}.${id}: the contract declares no ${code} response`);
      if (body !== null) {
        const content = jsonContent(response);
        if (!content) throw new Error(`examples/${service}.${id}.${code}: the contract has no JSON body for this response`);
        content.example = body;
      }
    }
  }
  return { spec, missing: [...missing], contract };
}
