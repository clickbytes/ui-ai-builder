# Forms: dynamic popups with business logic (design)

Iteration of 2026-12-16. Tiles read and propose actions; **forms change data**, often across several entities
at once. Example: "edit contact with its address": in a CRM these are two entities (a contact and an address)
that the user thinks of as one thing.

## Inspirations and what we take

| Source | Mechanism | Taken |
|---|---|---|
| Dynamics 365 / Power Apps | main, quick-create and quick-view forms; **Business Rules** (if → show/hide, require, set value, show error) as configuration | rules as data, never code; a related record shown inside the form |
| Salesforce Screen Flows | a wizard with steps, branches, a write at the end | a popup can be a flow, not only a form |
| Odoo form views | `one2many` lists edited inside the parent form | a contact with its addresses or phones in one window |
| JSON Forms / react-jsonschema-form | data schema separate from UI schema | our model is the data schema; the form adds only the UI schema |
| Adaptive Cards | declarative card with inputs and actions, rendered by the host | a format an AI can generate safely because it is only data |
| DDD aggregate, unit of work | an aggregate written atomically | all-or-nothing writes across entities |

## FormSpec: a popup as an aggregate

1. **Aggregate**: a root entity (contact) and related parts through model relations: 1:1 (address) and 1:N
   (phones) as a sub-list. At most 3 parts, depth 1 in the first version.
2. **Layout**: sections, columns (1–2), field order, sub-lists; labels from the model (PL/EN).
3. **Rules** (a small expression tree, the same language on client and server):
   `visibleWhen`, `requiredWhen`, `readOnlyWhen`, `compute` (derived value, e.g. city from postal code via a
   command, full address), `validate` (named validators: postalCodePL, email, phone, dateOrder…), `default`;
   rules may span parts ("billing address required when the customer is a company").
4. **Commands** (developer-written catalog, composed by the copilot, never generated): `lookupPostalCode`,
   `checkDuplicates`, `normalizePhone`, `notifyOwner`; each with ACL like tile actions; triggered on change of a
   field or on save.
5. **Write**: one transaction through the secure data layer: every changed field checked against the
   role's update/create rules (masked = read-only, hidden = absent); row scope per entity; **diff preview**
   ("you will change 2 fields of the contact and 3 of the address"); **optimistic concurrency** by row version;
   an audit entry.

**One spec, two interpreters.** The browser evaluates rules for instant feedback; the server evaluates the same
rules again on save and is the only authority. The client's computed values are never trusted.

## Flexibility on top

- **Paste and fill**: paste an email signature or business card; the copilot proposes *values* (contact +
  address), each marked as an AI suggestion until the user accepts it. The copilot never writes data.
- **Steps**: a form may have steps with conditions ("change of address" → from when → if the tax office changes,
  notify HR), the same rules and commands underneath.
- **Data quality while typing**: duplicates, phone normalisation, city from postal code.
- **In place**: a form is an anchored item (row ⋯ "edit contact with address", ✨ on a list header "quick add").
- **Per role**: the same form spec, filtered by the ACL: a sales person and HR see different editable fields.
- **Promotion**: a form that proves itself goes into the built-in screens by a PR, like views.

## Model additions

`Contact` (person at a customer: name, email, phone, role, customer), `Address` (kind: correspondence, billing,
delivery; street, postal code, city, country; owner: a customer or a contact), `Version` on writable entities.

## Lookups, picked records and quick-create (2026-12-17, docs/DIALOGS-PLAN.md)

- **Lookup fields**: a foreign key in the model (`FieldMeta.Lookup`, e.g. `contacts.customerId` → `customers`) is a
  number field the dialog shows as a search box (`GET /api/lookup/{entity}`). A write must point at a row of that
  entity the user may read (checked in the unit of work), and the row scope check after the write still applies.
- **Picked root** (`root.pick: true`, edit forms only): the dialog first searches for the record, then edits it. On
  the ribbon a form "always enabled" may be a create form or a pick form; "for one row" edits the ticked row.
- **Model computes and internal fields**: `FieldMeta.Compute` (an expression, e.g. an absence's days) is used by
  quick-create forms and by copilot forms that leave it out; `FieldMeta.Internal` fields (an absence's status) are
  left out of create forms. New op `daysBetween(a, b)`.
- **Quick-create** from a record card: a create form for the related entity with the lookup back read-only and its
  default set to the record (the server evaluates the default, whatever the client sends).
- The ribbon copilot chooses the root from the request's words: an entity with a lookup to the screen's entity that
  the role may create ("dodaj kontakt..." on Customers → contacts), and a pick form when a search word comes before
  the record's name ("znajdź klienta i dodaj adres alternatywny").
- Starters: "Nowy kontakt" and "Adres alternatywny" on the Customers ribbon, "Zgłoś urlop" on "Moje sprawy" (roles
  that may write an absence's type: HR and admin; others request leave with the `requestAbsence` action).

## Security rules (same as views and tiles, extended to writes)

- The copilot composes the form spec and may suggest values; only the user's Save writes.
- Every write goes through the ACL per entity, row and field; the server recomputes rules and validations.
- Commands run under the user's ACL; their effects show in the diff before saving.
- Limits: fields per form, parts per aggregate, commands per form, rows per sub-list.

## Contract (N0)

Types: `src/Alive.Core/Forms/Contract.cs` (FormSpec, parts, sections, fields, rules, commands, steps, expression
AST, values payload, unit-of-work types, command catalog, copilot interfaces). Schema: `ChildMeta` (inverse 1:N
relations, `EntityMeta.Children`) and `EntityMeta.VersionProperty` in `src/Alive.Core/Metadata/Schema.cs`.

### HTTP

| Method and path | Body | Answer |
|---|---|---|
| `GET /api/forms` | – | the user's board forms `[{id, title, icon, mode, state}]` |
| `GET /api/forms/{id}/load?rowId=` | – | `{form (spec filtered for the role, localized), values, fieldStates {path: {readOnly, masked, reason}}, today}`; create mode: no rowId, defaults applied |
| `POST /api/forms/{id}/evaluate` | `{rowId?, values}` | `{values (computed recomputed), states {path: {visible, required, readOnly}}, errors [{path, message}]}` |
| `POST /api/forms/{id}/commands/{name}` | `{rowId?, values, index?}` | `{set {path: value}, warnings, links}` |
| `POST /api/forms/{id}/preview` | `{rowId?, values}` | `{diff}` or 422 `{errors}` |
| `POST /api/forms/{id}/submit` | `{rowId?, values}` | `{diff, rootId}`; 422 `{errors}`; 409 `{conflict: {entity, id, fields [{field, label, mine, theirs}]}}`; 403/404 like views |
| `POST /api/forms/{id}/save` | `{title?}` | keeps a draft |
| `DELETE /api/forms/{id}` | – | 204 |
| `POST /api/copilot/form` | `{intent, anchor {target, screen, rowId?, section?}}` | `{form (draft id), preview}`; 422 `{reasons}` |
| `POST /api/forms/{id}/fill` | `{text}` | `{suggestions {path: value}}`: never written until submit |
| `GET /api/audit?entity=&id=` | – | field-level history visible to the user |

Anchors: `GET /api/screens/{id}/anchors` gains `rowForms [{formId, title, icon, rows}]` (row ⋯) and
`bannerForms [{formId, title, icon}]` (create forms above the list); `GET /api/menu/anchors` gains `forms`.
