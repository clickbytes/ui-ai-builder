# HTTP API

Base: `http://localhost:5080`. JSON uses camelCase; dates are `YYYY-MM-DD`.
Authentication is simulated: every `/api/*` call except `/api/info` and `/api/users` needs the header `X-User: <login>`.

## Errors

| Status | Body | When |
|---|---|---|
| 401 | `{error:"unauthorized", message}` | missing or unknown `X-User` |
| 403 | `{error:"forbidden", message}` | the ACL refuses (data layer) |
| 404 | `{error:"not_found", message}` | unknown screen or view, or another user's view |
| 409 | `{error:"rule", message}` | a business rule refuses (e.g. deciding one's own leave request) |
| 422 | `{error:"rejected", reasons:[...], spec?}` | the validator refuses a spec; `reasons` are user-facing Polish sentences |
| 502 | `{error:"planner", message}` | the copilot failed or refused |

## Session

- `GET /api/info` → `{app, frontend, planner, today}`
- `GET /api/users` → `[{login, displayName, role, roleLabel}]` (demo login picker)
- `GET /api/me` →
  ```json
  { "user": {"login","displayName","role","roleLabel","employeeId","departmentId"},
    "planner": "rules", "today": "2026-12-16", "canCompose": true,
    "screens": [{"id","title","section","component","actions":["requestAbsence"]}],
    "views":   [{"id","title","state":"draft|saved","uses","intent","planner","component","entity","createdAt"}] }
  ```
- `GET /api/catalog` → what this user may compose views from:
  `{role, roleLabel, entities:[{name,label,description,hasPeriod,fields:[{path,label,type,values:[{value,label}],masked,sensitivity}]}]}`.
  Use `values` to translate enum codes (e.g. `annual` → `wypoczynkowy`) and to fill selects.

## Results

Every run returns `result`:

```json
{ "columns": [{"field":"employee.fullName","label":"Pracownik: Imię i nazwisko","type":"text"}],
  "rows": [{"_id": 3, "employee.fullName": "Marta Wiśniewska", "type": "maternity"}] }
```

`type` is `text | number | date | enum | bool`. `_id` is the key of the row (for actions).
A summary (`component: "summary"`) has two columns: the grouped field and `count`.
A masked value arrives as the field's mask value (for absence type: `absence`, label `nieobecność`).

## Built-in screens (the normal application)

- `POST /api/screens/{id}/run` body `{args?}` → `{screen:{id,title,section,actions}, spec, result}`

`args` sets date-range parameters: `{"range": {"from":"2026-12-01","to":"2026-12-31"}}`. A spec's
`parameters` object lists them (`{"range":{"type":"dateRange","label":"Okres","default":"today"}}`).

## Live views (the copilot)

- `POST /api/copilot` `{intent}` → `{view, spec, result}` (a new **draft**) or 422 with `reasons`
- `POST /api/views` `{spec, intent?}` → same, for a hand-written spec
- `GET /api/views` → my views
- `POST /api/views/{id}/run` `{args?}` → `{view, spec, result}` (re-validated against the current ACL)
- `POST /api/views/{id}/save` `{title?}` → `{view}`: the view enters the user's menu ("Moje widoki")
- `DELETE /api/views/{id}` → 204
- `GET /api/views/{id}/export` → `text/plain` C# snippet for a pull request

## Lookups and record cards (docs/DIALOGS-PLAN.md)

- `GET /api/lookup/{entity}?q=&limit=` → `{entity, label, items:[{id, label, detail}]}`: rows the user may read,
  matched with `contains` on the entity's display field; `?ids=1,2` returns those rows (the label of a current value).
- `GET /api/records/{entity}/{id}` → the record card: `{entity, entityLabel, id, title, fields, parents, related}`;
  `related` lists every entity pointing at this one that the role may read (10 rows each, `total`, `canAdd`).
- `POST /api/records/{entity}/{id}/related/{name}/form` → `{formId}`: a quick-create form for a related entity, its
  lookup back fixed to the record; served by the `/api/forms/{id}/...` endpoints, never listed.
- `GET /api/forms/{id}/load` of a form with `root.pick` and no `rowId` → `{id, state, form, pick:{entity, label}}`
  (no values): the dialog asks for the record first, then loads with `?rowId=`.

## Actions

The `actions` of a screen say which forms to offer. Row-level rights are checked on the call.

| Action | Call | Body |
|---|---|---|
| `requestAbsence` | `POST /api/absences` | `{type, from, to, employeeId?}`; type from the catalog values of `absences.type` except `absence` |
| `decideAbsence` | `POST /api/absences/{id}/decision` | `{approve: true\|false}` (per row; rows with status `requested`) |
| `createCustomer` | `POST /api/customers` | `{name, city, industry}` |
| `changeDealStage` | `POST /api/deals/{id}/stage` | `{stage}`; stage from the catalog values of `deals.stage` |

## Copilot answers

`POST /api/copilot` returns 422 both when the validator refuses the spec and when the copilot itself
refuses (for example a filter on a field masked for the role); in both cases `reasons` holds the
explanation. 502 means the copilot could not be reached or gave no usable plan.
