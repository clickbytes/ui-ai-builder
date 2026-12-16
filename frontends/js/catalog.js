// Catalog label store: translates enum codes (e.g. annual -> wypoczynkowy) for every table.

let catalog = null;
let labelMap = new Map(); // entity -> field path -> value -> label

export function setCatalog(data) {
  catalog = data;
  labelMap = new Map();
  for (const e of data?.entities || []) {
    const fields = new Map();
    for (const f of e.fields) {
      if (f.values?.length) fields.set(f.path, new Map(f.values.map((v) => [v.value, v.label])));
    }
    labelMap.set(e.name, fields);
  }
}

export function catalogValues(entity, path) {
  const e = catalog?.entities.find((x) => x.name === entity);
  return e?.fields.find((f) => f.path === path)?.values || [];
}

export function labelFor(entity, path, value) {
  return labelMap.get(entity)?.get(path)?.get(value);
}
