import Ajv from "ajv";
import addFormats from "ajv-formats";

export function validatorFor(spec) {
  const ajv = new Ajv({ strict: false, allErrors: true });
  addFormats(ajv);
  for (const format of ["int32", "int64", "double", "float"]) ajv.addFormat(format, true);
  ajv.addSchema({ $id: "spec", components: spec.components });
  return (schema, value) => {
    const resolved = JSON.parse(JSON.stringify(schema).replace(/"#\/components\//g, '"spec#/components/'));
    const check = ajv.compile(resolved);
    return check(value) ? [] : check.errors.map((e) => `${e.instancePath || "/"} ${e.message}`);
  };
}
