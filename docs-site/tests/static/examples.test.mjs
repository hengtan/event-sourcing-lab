import assert from "node:assert/strict";
import test from "node:test";
import { manifest } from "../../scripts/lib.mjs";
import { examplesOf, jsonContent, mergeSpec, operationsOf } from "../../scripts/openapi-merge.mjs";
import { validatorFor } from "../examples/schema.mjs";

const KEY_OPERATIONS = { identity: ["register", "confirmEmail", "login", "refreshSession"], accounts: ["openAccount", "deposit", "transferOut"], transfers: ["startTransfer"] };

test("the key operations have examples", () => {
  for (const [service, ids] of Object.entries(KEY_OPERATIONS)) {
    const examples = examplesOf(service);
    for (const id of ids) assert.ok(examples[id]?.request !== undefined && Object.keys(examples[id].responses ?? {}).length, `${service}.${id} has no request and response example`);
  }
});

test("every example is valid against the schema it documents", () => {
  for (const service of manifest.services) {
    const { spec } = mergeSpec(service, "en");
    const validate = validatorFor(spec);
    for (const { operation } of operationsOf(spec)) {
      const request = jsonContent(operation.requestBody);
      if (request?.example !== undefined) assert.deepEqual(validate(request.schema, request.example), [], `${service}.${operation.operationId} request example`);
      for (const [code, response] of Object.entries(operation.responses)) {
        const content = jsonContent(response);
        if (content?.example !== undefined) assert.deepEqual(validate(content.schema, content.example), [], `${service}.${operation.operationId} ${code} response example`);
      }
    }
  }
});

test("both languages publish the same examples", () => {
  for (const service of manifest.services) {
    const pt = mergeSpec(service, "pt-BR").spec;
    const en = mergeSpec(service, "en").spec;
    const pick = (spec) => operationsOf(spec).map(({ operation }) => [operation.operationId, JSON.stringify([jsonContent(operation.requestBody)?.example, Object.values(operation.responses).map((r) => jsonContent(r)?.example)])]);
    assert.deepEqual(pick(pt), pick(en));
  }
});
