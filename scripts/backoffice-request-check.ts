// The smoke test's check of the backoffice's request bodies (run with esbuild from the generated backoffice's node_modules):
// every entity of the generated model, its form filled as the inputs fill it (a number input gives text: "12.5"), through
// toRequest; every number field, at every level (value objects, items, lists), has to reach the API as a JSON number.
// Exit code 1 with what's wrong, so a new kind of field or editor can't send the API what it can't read.
import { toRequest } from "./src/stratum/core.g";
import { model } from "./src/stratum/model.g";
import type { FieldModel, ServiceModel } from "./src/stratum/types.g";

declare const process: { exit(code: number): never };   // Node (the backoffice has no @types/node)

const numbers = new Set(["int", "long", "decimal"]);
const problems: string[] = [];
let checked = 0;
let nested = 0;

/** What a form holds for a field: numbers as text, one item in every list. */
function formValue(f: FieldModel, service: ServiceModel, depth: number): unknown {
  const single = (): unknown => {
    if (f.kind === "object") {
      const fields = service.types[f.type ?? ""]?.fields ?? [];
      return Object.fromEntries(fields.map((x) => [x.name, formValue(x, service, depth + 1)]));
    }

    if (numbers.has(f.kind)) {
      return f.kind === "decimal" ? "12.5" : "3";
    }

    return null;
  };
  return f.list ? [single()] : single();
}

/** Every number in the body is a number. */
function check(f: FieldModel, value: unknown, service: ServiceModel, path: string, depth: number): void {
  if (f.list) {
    if (!Array.isArray(value)) {
      problems.push(`${path}: not a list (${JSON.stringify(value)})`);
      return;
    }

    value.forEach((v, i) => check({ ...f, list: false }, v, service, `${path}[${i}]`, depth));
    return;
  }

  if (f.kind === "object") {
    const fields = service.types[f.type ?? ""]?.fields ?? [];
    const record = (value ?? {}) as Record<string, unknown>;
    fields.forEach((x) => check(x, record[x.name], service, `${path}.${x.name}`, depth + 1));
    return;
  }

  if (numbers.has(f.kind)) {
    checked++;
    if (depth > 0) nested++;
    if (typeof value !== "number") {
      problems.push(`${path}: ${JSON.stringify(value)} is not a JSON number`);
    }
  }
}

// Besides the system's own: a service with every nesting (the system may have no value objects).
const money = (name: string, required: boolean): FieldModel => ({ name, label: name, kind: "object", type: "Money", required });
const nestedService: ServiceModel = {
  name: "Check", key: "check", label: "Check", enums: {},
  types: {
    Money: { valueObject: true, fields: [
      { name: "currency", label: "Currency", kind: "string", required: true },
      { name: "amount", label: "Amount", kind: "decimal", required: true },
    ] },
    Tier: { valueObject: false, fields: [
      { name: "minUnits", label: "Min units", kind: "int", required: true },
      money("price", true),
      money("discount", false),
      { name: "steps", label: "Steps", kind: "long", required: true, list: true },
    ] },
  },
  entities: [{
    name: "PriceList", key: "check.PriceList", route: "price-lists", api: "/api/v1/price-lists", label: "Price lists", singular: "Price list",
    display: null, columns: [], sortable: [], searchable: false, groups: null, children: [],
    fields: [
      money("base", true),
      money("extra", false),
      { ...money("prices", true), list: true },
      { name: "tiers", label: "Tiers", kind: "object", type: "Tier", required: true, list: true },
      { name: "ratios", label: "Ratios", kind: "decimal", required: true, list: true },
    ],
    operations: [{ name: "Reprice", label: "Reprice", route: "reprice", params: [money("by", true)] }],
  }],
};

for (const service of [...model.services, nestedService]) {
  for (const entity of service.entities) {
    const values = Object.fromEntries(entity.fields.map((f) => [f.name, formValue(f, service, 0)]));
    const body = toRequest(entity, values, service);
    entity.fields.forEach((f) => check(f, body[f.name], service, `${service.key}.${entity.name}.${f.name}`, 0));
    for (const operation of entity.operations ?? []) {
      const params = Object.fromEntries(operation.params.map((f) => [f.name, formValue(f, service, 0)]));
      const sent = toRequest({ ...entity, fields: operation.params }, params, service);
      operation.params.forEach((f) => check(f, sent[f.name], service, `${service.key}.${entity.name}.${operation.name}(${f.name})`, 0));
    }
  }
}

if (problems.length > 0) {
  console.log(problems.slice(0, 20).join("\n"));
  process.exit(1);
}

if (nested === 0) {
  console.log("no number field inside a value object or an item was checked");
  process.exit(1);
}

console.log(`${checked} number fields (${nested} inside value objects or items)`);
