# Forms: dynamic popups with business logic. Full plan, 4 agents

## Context
Tiles read data and propose actions. The next step is **popups that change data across several entities**, for
example "edit a contact together with its address": two entities in a CRM, one thing for the user. As with views
and tiles, the copilot composes a spec (data, not code). The server validates the spec, enforces the ACL on every
field and row, recomputes the rules and writes atomically. Design: `docs/FORMS.md`. This plan replaces the 6-agent
graph in `docs/FORMS-PLAN.md`, which N12 rewrites to this version.

What exists and what is missing (from the code):
- `SecureDataSource` (`src/Alive.Core/Data/SecureDataSource.cs`) has `Create` and `Update<T>` for one row each. It
  checks scope before and after, and column rules via `acl.Column(role, entity, field)`. There is **no rollback**:
  a mutation that throws halfway leaves the row changed. There is no multi-row write, no delete and no versions.
- `IDataSource` / `InMemoryCrmContext` (`src/Alive.Crm/Data/InMemoryCrmContext.cs`) take a write lock for
  `Update(Action)`, and `Add` assigns the key.
- `DataSchema` / `EntityMeta` (`src/Alive.Core/Metadata/Schema.cs`) have only N:1 relations (`RelationMeta`) and no
  inverse 1:N. Field types are Text/Number/Date/Enum/Bool. `CheckDrift()` compares the schema with the CLR types.
- `customers` has name, city, industry and owner (OwnerPath `OwnerId`, DepartmentPath `Owner.DepartmentId`). There
  are no contacts and no addresses.
- Patterns to reuse:
  - `TileStore` (draft, saved, owner) and `ActionCatalog` (registry with ACL `actions` grants) for the forms store
    and the command catalog;
  - `Localizer.Pick` / `schema.Text.L` for PL/EN;
  - `BusinessRuleException` → 409 and `ConflictException` → 409 mapping in `AliveServer.cs`;
  - `AnchorsApi` (places, per-slot limits, drafts) to anchor forms;
  - `CrmModel.English` for English labels.

Standing rules: no new tests while prototyping; a node is done when the solution builds, the existing 107 tests
pass and its live check works. Agents build with `--artifacts-path .artifacts/<agent>` and do not commit. The lead
reviews and commits each node. Repo content is in English, and the work is logged in `D:\Git\LOG.md`.

## Team
| Agent | Model | Role | Nodes |
|---|---|---|---|
| **A** | Sonnet | expression language (C# + JS identical), copilot; reviews B's code | N2 → N8 → N11a |
| **B** | Sonnet | atomic write under ACL, versions, audit; reviews A's code | N3 → N9 → N11b |
| **C** | Haiku (xhigh) | model and data, commands, validator, steps | N1 → N5 → N4 → N10 |
| **D** | Haiku (xhigh) | browser popup, steps UI | N7 → N10u |
| lead | – | contract, endpoints, integration, review, commits | N0, N6, N12 |

Review independence: A reviews only B's and the lead's write path. B reviews only A's expressions and copilot.
Neither reviews its own code.

## Graph
```
N0 lead ─┬─ N1 C ──┬─ N5 C ── N4 C* ─┐
         ├─ N2 A ──┴──────────── N4 ─┤
         ├─ N3 B (needs N1 for contacts) ──┤
         └─ N7 D (needs N2's JS file to plug in) ───┐
                                     N6 lead ◄──────┘ (N3, N4, N5)
         N6 ─┬─ N8 A ─┐
             ├─ N9 B ─┤
             ├─ N10 C ─ N10u D
             └ (N7 wired) ─┴─ N11a A, N11b B ── N12 lead
```
\*N4 needs N1 and N2.

Waves:
1. N0
2. N1 (C), N2 (A), N3 (B: starts on `customers`, adds contacts when N1 lands), N7 (D)
3. N5, then N4 (C); D and B finish their nodes
4. N6
5. N8, N9, N10, then N10u
6. N11a, N11b in parallel
7. N12

## N0 Contract (lead): `src/Alive.Core/Forms/Contract.cs`, `Schema.cs` additions
- **Schema:**
  - `ChildMeta(Name, Label, Target, ForeignKey)` on `EntityMeta.Children` gives the inverse 1:N relation, for example
    `customers.contacts` → `contacts` via `CustomerId`.
  - `EntityMeta.VersionProperty` (nullable).
  - `CheckDrift` covers both.
- **FormSpec:**
  - `title/titleEn`, `icon`;
  - `root: { entity }`;
  - `parts: [{ name, via (relation or child name from root), kind: one|many, pick?: {field, value} (which child
    is "the" one, e.g. kind=correspondence), create: bool }]`, with at most 3 parts and depth 1;
  - `sections: [{ id, title/titleEn, part ("root" or a part name), columns: 1|2, visibleWhen?, fields: [{ field,
    label?/labelEn?, readOnly?, visibleWhen?, requiredWhen?, readOnlyWhen?, compute?, default?, validate?: [{ rule
    (named) | expr, message/messageEn }] }] }]`;
  - `checks: [{ expr, message/messageEn }]`: form-level checks that can span parts;
  - `commands: [{ name, on: change|save|button, field?, label?/labelEn?, args: {name: expr}, into: {path: "result.x"} }]`;
  - `steps?: [{ title/titleEn, sections: [ids], visibleWhen? }]`;
  - `mode: edit|create`.
- **Expression AST (JSON):**
  - leaves: `{"lit": v}`, `{"ref": "contact.email"}` (path = part name + field; `root.x` for the root);
  - operators: `{"op": name, "args": [...]}` with ops `and or not eq ne gt gte lt lte in isEmpty concat upper lower trim
    len today addDays if coalesce matches(rule)`;
  - named rules: `email`, `postalCodePL`, `phone`, `taxIdPL`, `dateOrder`.
- **Values payload:** `{ root: {field: value, _id, _version}, <part>: {…} | [ {…, _id?, _version?, _delete?} ] }`.
- **Write contract:**
  - `RowChange { Entity, Id?, Version?, Fields: IReadOnlyDictionary<string, JsonElement>, Delete, ParentKey? }`;
  - `WriteSet(List<RowChange>)`;
  - `FormDiff(List<DiffRow(Entity, Label, Id?, Kind: create|update|delete, List<DiffField(Field, Label, Old, New)>)>)`;
  - `WriteConflict(Entity, Id, List<(Field, Mine, Theirs)>)` exception.
- **Commands:**
  - `ICommandDefinition { Name, Label/LabelEn, Args, Result fields, RunAsync(args, ctx) → CommandResult {Set, Warnings, Links} }`;
  - `CommandCatalog` modelled on `ActionCatalog`.
- **Interfaces:**
  - `IFormPlanner.PlanFormAsync(intent, FormPlanContext, catalog, commands, place, ct)`;
  - `IFormFiller.FillAsync(text, FormSpec, ct) → suggestions {path: value}`.
- **HTTP contract** (written into `docs/FORMS.md`):
  - forms: `GET /api/forms`, `GET /api/forms/{id}/load?rowId=`, `POST /api/forms/{id}/evaluate`, `/commands/{name}`,
    `/preview`, `/submit`, `/save`, `DELETE /api/forms/{id}`;
  - copilot: `POST /api/copilot/form {intent, anchor}`, `POST /api/forms/{id}/fill {text}`;
  - anchors response gains `rowForms`, `bannerForms` and menu `forms`.
  - Responses: 422 `{errors:[{path, message}]}`, 409 `{conflict:{fields:[…]}}`.
- Done when it builds, the 107 tests pass and it is committed before wave 2.

## N1 Model (C)
- Files: `Crm/Domain/Entities.cs`, `CrmModel.cs` (+English), `Crm/Data/CrmSeed.cs`, `InMemoryCrmContext.cs` (sets),
  `acl.json` (grants).
- `Customer`: add `Kind` (company|person), `TaxId`, `Version`.
- `Contact { Id, CustomerId, Customer, FullName, Email, Phone, MobilePhone (sensitivity "personal", mask "•••"),
  Role (decisionMaker|user|billing), IsPrimary, Version }`.
  - OwnerPath `Customer.OwnerId`, DepartmentPath `Customer.Owner.DepartmentId`.
- `Address { Id, CustomerId, Customer, ContactId?, Kind (correspondence|billing|delivery), Street, PostalCode, City,
  Country, Version }`, with the same paths. `CustomerId` is always set, so navigations are never null.
- Children:
  - `customers.contacts`, `customers.addresses`, `contacts.addresses` (by `ContactId`).
- Seed:
  - 2–3 contacts per customer, a correspondence address for each customer and billing addresses for some;
  - one duplicate e-mail on purpose across two customers;
  - postal codes from N5's table.
- ACL:
  - admin All;
  - sales: contacts and addresses read All, create/update Self;
  - manager: Department, with `mobilePhone` Masked;
  - hr and employee: none.
- Done when the drift check is clean and the 107 tests pass.

## N2 Expressions (A)
- Files: `Core/Forms/Expr.cs` (AST parse from JSON), `ExprTypes.cs` (type-check over the schema and parts),
  `ExprEval.cs`, `frontends/js/forms-expr.js` (ES module, same semantics).
- Null rules:
  - comparisons with null are false except `eq null`;
  - `isEmpty` is true for null, "" and [];
  - `concat` skips nulls.
- Dates are `YYYY-MM-DD`, and `today` is the server's date, sent to the client in the load response.
- Named rules come with PL/EN messages. Limits: depth ≤ 8, nodes ≤ 64, string literals ≤ 200 characters.
- Done when a scratch C# program and a node script run the same 30-case file in the scratchpad and print equal
  results. The case file and scripts are not committed.

## N3 Unit of work (B)
- Files: `Core/Data/UnitOfWork.cs`, `SecureDataSource.Write(WriteSet, ctx)`, `IDataSource.Remove` +
  `IDataSource.Transaction(Action)`, `InMemoryCrmContext`.
- Phase 1, check everything before touching anything:
  - entity grant;
  - row visible (Read scope) and allowed (Create/Update scope);
  - each field `Visible` for the role: Masked or Hidden gives 403 with the field named;
  - JSON converts to the CLR type via `FieldMeta.Property`;
  - version equals the current one, else `WriteConflict` with mine vs theirs per field.
- Phase 2, apply under one write lock:
  - keep a memento of the old property values;
  - creates get keys, and children get the parent's new key via `ParentKey`;
  - bump `Version`.
- Phase 3: re-check the scope of every touched row and roll back fully on any failure.
- Returns a `FormDiff` with localized labels.
- Done when a scratch program shows:
  - an allowed write applied;
  - a masked field refused;
  - an out-of-scope row refused;
  - a stale version giving a conflict;
  - a failing third change rolling back the first two.

## N5 Commands (C)
- Files: `Crm/Commands/*.cs`, `CrmApp` registration, `acl.json` `actions`.
- `lookupPostalCode`: a static table of about 30 PL codes → city.
- `checkDuplicates`: contacts with the same e-mail or phone **among rows visible to the user only**, returned as
  warnings with links.
- `normalizePhone`: to the +48 format.
- `notifyOwner`: on save, through the existing `Outbox` (undoable).
- Done when each command runs from a scratch program under anna, ewa and marta, with marta refused.

## N4 Form validator (C)
- File: `Core/Forms/FormValidator.cs`.
- Parts:
  - every part resolves through `Relation` / `Children`;
  - depth 1 and at most 3 parts.
- Fields:
  - every field is readable; masked or hidden fields become read-only or are removed, with a reason;
  - a field required for a create is not allowed by the role → refuse.
- Expressions: type-checked via N2, and refs only to fields in the form.
- Commands: they exist and are granted.
- Limits: 40 fields, 8 sections, 5 commands, 50 rows per sub-list. Reasons in PL/EN.
- Output: a *filtered spec per role* plus `fieldStates`.
- Done when the demo spec is valid for ewa, refused with reasons for marta, and shown to piotr with `mobilePhone`
  read-only.

## N7 Renderer (D)
- Files: `frontends/js/forms-dialog.js`, `forms-fields.js`, `forms.css`, `i18n.js` keys.
- A native `<dialog>` with:
  - sections in 1–2 columns;
  - field types text, number, date, enum (select), bool;
  - a sub-list table for `many` parts (add, remove, edit row).
- Live rules through `forms-expr.js`: visible, required, read-only, compute, validate.
- Inline errors, command buttons and on-change commands (debounced).
- Diff confirmation before submit, and a conflict screen (mine vs theirs, choose per field, resubmit).
- Paste-and-fill box (calls `/fill`, marks suggested fields until accepted). The whole dialog works in PL/EN.
- Opened from row ⋯, the banner and the menu via the hooks in `anchors-render.js`.
- Until N2 lands, use a stub that evaluates everything as visible and valid.
- Done when `node --check` passes on `.mjs` copies, and with N6 running the demo form opens, reacts and saves.

## N6 Engine + endpoints (lead)
- Files: `Core/Forms/FormEngine.cs`, `FormStore.cs` (like `TileStore`, `<views dir>/forms.json`),
  `Server/FormsApi.cs`, `CrmApp.cs`, `AnchorsApi.cs` (rowForms / bannerForms / menu forms),
  `Crm/starter-forms.json`.
- Load:
  - the aggregate for `rowId` through `SecureDataSource.Open` per part;
  - values masked as the ACL says;
  - `_version` per row.
- Evaluate and submit:
  - the server recomputes `compute` and ignores client values for computed fields;
  - a changed read-only field gives 422;
  - validations run, then on-save commands, then the `WriteSet` goes to `SecureDataSource.Write`.
- Starter forms:
  - "Kontakt z adresem" (edit; ⋯ on customers rows);
  - "Szybkie dodanie klienta" (create; banner on customers).
- Done when a curl walk-through as ewa passes: load, change the postal code, evaluate (city filled), preview (diff),
  submit, and submit again with the old version (409).

## N8 Copilot + paste-and-fill (A)
- Files: `Copilot/FormPlan.cs` (prompt and JSON schema), OpenCode/Claude `IFormPlanner` + `IFormFiller`,
  `RuleBasedPlanner` (demo sentences).
- The endpoint `POST /api/copilot/form` is added by A inside `FormsApi.cs` (owned by A for this node only).
- The place is fixed by the server, as with anchors.
- Fill returns suggestions only and never writes. Values go through the validator rules on the client and the server.
- Done when, live through opencode:
  - "edytuj kontakt z adresem, adres do faktur tylko dla firm" builds a valid form;
  - "szybkie dodanie klienta z kontaktem, NIP wymagany dla firm" builds a valid form;
  - a pasted e-mail signature fills the contact and address suggestions; both PL and EN.

## N9 Robust write (B)
- Files: `UnitOfWork.cs`, `Core/Forms/Audit.cs` (+ `<views dir>/audit.json`), `FormsApi.cs` (`GET /api/audit?entity&id`).
- Conflicts field by field: a change that touched different fields is merged automatically, and the same field gives
  409 with mine and theirs.
- Sub-list add, remove and update in one write set.
- Audit entries record who, when, form, and the field-level old → new values, with masked values never stored in clear.
- Done when, through curl, ewa and michal (both sales) edit the same contact:
  - with different fields, both saves land;
  - with the same field, the second save gets a 409;
  - the audit shows the entries.

## N10 Steps (C) and N10u Steps UI (D)
- C (`Core/Forms/Steps.cs`, validator rules):
  - steps reference existing sections;
  - `visibleWhen` per step;
  - validation per step plus everything at submit;
  - starter wizard "Zmiana adresu": new address → valid from → if the city changes, `notifyOwner`.
- D (`forms-steps.js`): step bar, Back/Next with per-step validation, a summary with the diff, then submit.
- Done when the wizard runs end to end in the browser.

## N11 Reviews (report only)
- **N11a (A)** attacks B's and the lead's write path:
  - writes outside scope;
  - masked or hidden fields smuggled into values;
  - forged `_id` (another customer's contact) and forged versions;
  - computed values sent by the client;
  - read-only changes;
  - creates with a foreign `ParentKey`;
  - commands outside the ACL;
  - `checkDuplicates` leaking invisible rows;
  - marta, piotr and EN.
- **N11b (B)** attacks A's code:
  - expression edge cases (null, deep or huge ASTs, type errors, C# vs JS divergence);
  - the copilot smuggling a place or unknown commands;
  - paste-and-fill writing without Save, or injection in the pasted text.
- Both run the demo script live and return ranked defects with reproductions.

## N12 Fixes and docs (lead)
- Fix or reassign the defects.
- Rewrite `docs/FORMS-PLAN.md` to this 4-agent version with a status section.
- Update README (Forms section), CONCEPT and PITCH (the demo now includes editing).
- Add LOG.md entries and commit.

## Ownership (no concurrent edits)
- `SecureDataSource.cs`, `UnitOfWork.cs`: B.
- `acl.json`, `Entities.cs`, `CrmModel.cs`, `CrmSeed.cs`: C.
- `forms-expr.js`, `Expr*.cs`: A.
- `forms-*.js` (except expr): D.
- `FormsApi.cs`:
  - lead in N6;
  - A in N8 (the copilot endpoint only);
  - B in N9 (audit only);
  - these nodes run at the same time, so A and B **add separate files** (`FormsCopilotApi.cs`,
    `FormsAuditApi.cs`) mapped from `AliveServer.cs`, and the lead merges.
- `RuleBasedPlanner.cs`: A. `AnchorsApi.cs`: lead.

## Verification (end to end)
1. `dotnet build Alive.slnx` and `dotnet test tests/Alive.Tests` pass (107) after every node.
2. Demo script, live with `run` (opencode) and with `-Planner rules`, in the browser:
   1. Ewa, customers, ⋯ "Edytuj kontakt z adresem":
      - the postal code fills the city;
      - "billing same as correspondence" hides the billing section;
      - a duplicate e-mail gives a warning with a link;
      - Save shows the diff, and the change appears in the audit.
   2. Ewa pastes a signature; the suggestions are accepted, then saved.
   3. Jan builds a form at ✨ on the customers banner with the copilot: "szybkie dodanie klienta… NIP wymagany dla
      firm".
   4. Ewa and Michał edit the same contact: different fields both land; the same field gives a conflict screen.
   5. Marta is refused with a reason. Piotr sees `mobilePhone` masked and read-only.
   6. Everything again in EN.
   7. The "Zmiana adresu" wizard runs end to end.
3. The N11 reports have no open critical or high defects.


## Status (2026-12-16)

All nodes done. Commits: N0 `a3b5bb0`, N1 `2256525`, N3 `be9e2e5`, N2 `ea11d5a`, N4 `ea7dda3`, N5 `e9560a8`,
N6 `6c46ae0`, N7 `50f096c`, N9 `672d8ad`, N10 `15571fa`, N8 `73fb031`, N10u `2f1d5f5`, N12 (fixes and docs) last.

Changes of plan:
- N4 (validator) moved from C to A, because A was free after N2 and C was on N5; review independence kept (B reviewed it).
- Demo step 5: Piotr (IT manager) sees no customers, so Jan (sales manager) shows the masked private phone.
- "Billing same as correspondence" is not a model field: the billing section shows for companies (`root.kind eq company`).
- Merge: the server keeps what it showed each user per row and version (`VersionSnapshots` in FormEngine); a stale
  submit merges against that snapshot: same-field changes give 409, others merge. A client `_original` is ignored.

Live checks: lead over HTTP (load, lookup, preview, submit, conflict, forged ids, NIP, roles, create); D in headless
Edge with real clicks (edit, duplicate warning, create, read-only, masked phone, EN, wizard, conflict "mine");
A (copilot via opencode: 14–79 s per form plan, 3–5 s per fill); B (merge and audit with ewa and barbara).

Reviews (N11a by A on the write path, N11b by B on expressions/validator/copilot): no data leak and no write outside
scope. Fixed in N12: a huge spec overflowed the stack (validator now refuses over-limit or null lists before walking);
computed fields recomputed until stable (order could let a client value through); on-save commands only after a
submit and with ids and values read by the server; wrong types of `_id`/`_version`/`_delete` and case-duplicate keys
gave 500 (now 422, values bound case-sensitively); a picked part (billing) could be created twice; text capped at
1000 characters; data shape checked per part; sub-lists capped at 50 rows; menu sections must exist; a pick on a
non-visible field is refused; the picked field is read-only on existing rows; malformed model output tries the next
model instead of 500.

Follow-up (same day): merge base held by the server instead of the client's `_original`; `upper`/`lower` and number
text identical in C# and JS (only U+0000–U+024F case-mapped, except ı and ƛ; numbers laid out by the ECMAScript rules:
328 numbers and the 166 interpreter cases equal); paste-and-fill normalizes and checks suggestions against the
field's rules (NIP digits, postal code, +48 phone, lower-case e-mail; failing values dropped); the wand builds forms
with a progress indicator (D).

Open: the Claude planner's form and fill paths compiled but were not run live (no API credentials on this machine);
the audit stores values in the writer's language; snapshots are in memory (a restart makes a stale submit strict).
