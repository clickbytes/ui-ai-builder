# Dialogs plan: lookup, record card, pick-then-act, a wand that listens

Started 2026-12-17 after a review of the ribbon wand (the "Build here" dialog refused "quick add of a contact from an
existing one, with a lookup, then an alternative address"). Decisions taken without the author's answer (defaults):
the record card is a **side panel** next to the list; **one dialog works on one record and its related records**
(no dialog that mixes unrelated aggregates, e.g. a contact and a leave).

## Findings that drive the plan

1. The wand asks for internal categories first (dialog vs form, selection rule); a wrong guess makes a refusal certain.
2. A refusal offers no way forward; it also leaked the internal shape ("banner") on the ribbon.
3. Suggestions are generic, not derived from the entity's relations and the role's rights.
4. Forms cannot pick a record of another entity (no lookup), cannot pick their own root record, and there is no view
   of related records with "+ Add".

## Nodes

| Node | What | Owner |
|---|---|---|
| D1 | Lookup fields in metadata (`FieldMeta.Lookup`), `FieldState.Lookup`, write check, `GET /api/lookup/{entity}` | lead |
| D2 | `daysBetween` in the expression language (server and `forms-expr.js`) | lead (server), worker A (js) |
| D3 | Form root picked in the dialog (`FormRoot.Pick`); ribbon form "always enabled" may be an edit form with a pick | lead |
| D4 | Record card API `GET /api/records/{entity}/{id}` and quick-create forms `POST .../related/{name}/form` | lead |
| D5 | Frontend lookup combobox (`lookup.js`), lookup fields and the root picker in `forms-dialog.js` | worker A |
| D6 | Frontend record card (`record.js`, `record.css`), opened from a row | worker B |
| D7 | Wand: text first, the copilot routes (form or dialog), refusal with alternatives, entity-aware suggestions, "here you can" capabilities, no "banner" on the ribbon | lead |
| D8 | Starters: "Nowy kontakt" (lookup of the customer), "Adres alternatywny" (pick a customer, add an address), "Zgłoś urlop" (pick an employee, dates, days computed) | lead |
| D9 | Docs, build, existing tests, live API check; UI click-through is left to the author (no browser here) | lead |

## Contracts

### D1 lookup

- `FieldMeta.Lookup`: target entity name of a foreign-key field (an int field such as `contacts.customerId`). Its type
  stays `number` for expressions; the UI renders a search box.
- `FieldState` (form load `form` + `fieldStates`): new last member `lookup` (target entity name) or null.
- Writes: a lookup value must be the id of a row of the target entity the user may read, else 404 (the unit of work
  checks it before anything is written).
- `GET /api/lookup/{entity}?q=text&limit=20` → `{ entity, label, items:[{id, label, detail}] }`: rows the user may
  read, `label` from `EntityMeta.Display` (e.g. `name`, `fullName`), `detail` from `EntityMeta.Detail` (e.g.
  `customer.name`), `q` matched with `contains` on the display field (empty q = first rows). `?ids=1,2` returns
  those rows (labels for current values). 404 for an unknown entity, 403 when the role cannot read it.

### D3 picked root

- `FormRoot.Pick` (bool): an edit form whose dialog first asks for the root row (lookup over `root.entity`), then
  loads `GET /api/forms/{id}/load?rowId=` as usual. Server rules are unchanged (the row is re-read under the ACL;
  read-only when the user may not update it).
- Ribbon: `selection: none` allows `mode: create`, or `mode: edit` with `root.pick: true`.

### D4 record card

`GET /api/records/{entity}/{id}` →
```
{ entity, entityLabel, id, title,
  fields:  [{ name, label, value }],                         // visible fields, masked as the role sees them
  parents: [{ relation, label, entity, id, title }],         // N:1, e.g. a contact's customer
  related: [{ name, label, entity, columns:[{name,label}], rows:[{id, values:{field: value}}], total, canAdd }] }
```
`related` = every entity with a relation to this one that the role may read (e.g. a customer's contacts, addresses,
deals; an employee's absences), at most 10 rows each. `canAdd` when the related entity has a lookup field back to
this entity and the role may create it. `name` is `{entity}.{relation}` (e.g. `contacts.customer`).

`POST /api/records/{entity}/{id}/related/{name}/form` → `{ formId }`: a quick-create form (create mode, root = the
related entity, the lookup back fixed to this record, every other writable field; computed fields from
`FieldMeta.Compute`). It is served by the usual `/api/forms/{id}/...` endpoints, is already "saved", never listed.

### D7 wand

`GET /api/screens/{id}/anchors` adds `capabilities: { read:[label], create:[label], update:[label], actions:[label] }`
for the screen's entity and the entities related to it. Ribbon slot suggestions are built from the same data
("dodaj kontakt do klienta", "znajdź klienta i dodaj adres"). The wand on the ribbon starts with "let the copilot
decide": words that change data try a form first, else a dialog; a refusal tries the other kind once, then shows
the reasons and alternative buttons (other kind, other selection rule).

## Status (2026-12-17)

All nodes D1 to D8 are implemented; D9 is done except the browser click-through (no browser in the session).

| Node | State | Evidence |
|---|---|---|
| D1 | done | lookup of customers, contacts; ids; a contact saved with `customerId`; a write to another rep's customer refused (403, row scope) |
| D2 | done | `daysBetween` on the server and in `forms-expr.js`; absence days computed (4 Jan to 8 Jan = 5) |
| D3 | done | "Adres alternatywny": load without a row answers `pick`, with `rowId` loads; the address is created with kind `alternative` |
| D4 | done | cards of a customer (contacts, addresses, deals) and an employee (absences, contracts...); quick-create of an absence and a contact; the lookup back is forced to the record |
| D5 | done (worker A) | `lookup.js`, lookup fields and the root picker in `forms-dialog.js` |
| D6 | done (worker B) | `record.js`, `record.css`, ↗ and double click on rows (`screens.js`) |
| D7 | done | capabilities, model-built suggestions, wand "let the copilot decide" with a fallback and alternatives; the author's sentence from the review now builds "Nowy: Kontakty" with a customer lookup (rules planner) |
| D8 | done | starters "Nowy kontakt", "Adres alternatywny", "Zgłoś urlop" |
| D9 | partly | build, 107 existing tests, live API checks with the rules planner; LLM planners (opencode, Claude) and the UI not run |

Review (a separate read-only pass over the frontend): fixed the card surviving a user switch, the lookup highlight
after new results, unhandled errors after the copilot answered, choices clickable during a build, non-integer fill
values in lookups, ribbon draft samples keyed by user, failed cards on the back stack.

Known limits: the card's `total` is capped at 500; changing the picked record discards unsaved edits without asking;
a lookup list inside a sub-list table scrolls inside the table; a disabled ribbon button
explains itself only in its tooltip (not reachable by keyboard); "Zgłoś urlop" only for roles that may write an
absence's type; the record card stays open when another screen is opened.
