# Forms: work plan as a dependency graph (Haiku and Sonnet agents)

Plan for `docs/FORMS.md`. Each node is done by exactly one agent. The lead owns the contract, server
integration, review of every node and the commits. No new tests while prototyping (user's decision): a node is
done when the solution builds, the existing suite passes and the node's live check works.

## Team and why each model

| Agent | Model | Why this model | Nodes |
|---|---|---|---|
| **S1** | Sonnet | the expression language must behave **identically** in C# and JS, and the copilot needs judgement: one author for both interpreters | N2, then N8 |
| **S2** | Sonnet | the transactional multi-entity write under ACL with version checks is the riskiest code | N3, then N9 |
| **R** | Sonnet (fresh agent) | independent review: wrote none of the code it attacks | N11 |
| **H1** | Haiku | well-specified data work | N1, then N5 |
| **H2** | Haiku | validator against a fixed contract | N4, then N10 |
| **H3** | Haiku | frontend against a fixed contract (did the tile and anchor UIs) | N7 |
| lead | – | contract, endpoints, integration, review, commits | N0, N6, N12 |

## Graph

```mermaid
graph TD
  N0["N0 Contract<br/>lead"] --> N1["N1 Contact + Address model<br/>H1 Haiku"]
  N0 --> N2["N2 Expression language C# + JS<br/>S1 Sonnet"]
  N0 --> N3["N3 Unit of work: atomic write under ACL<br/>S2 Sonnet"]
  N1 --> N3
  N1 --> N4["N4 Form validator<br/>H2 Haiku"]
  N2 --> N4
  N1 --> N5["N5 Command catalog<br/>H1 Haiku"]
  N3 --> N6["N6 Form engine + endpoints + anchors<br/>lead"]
  N4 --> N6
  N5 --> N6
  N0 --> N7["N7 Form popup renderer<br/>H3 Haiku"]
  N2 --> N7
  N6 --> N8["N8 Form copilot + paste-and-fill<br/>S1 Sonnet"]
  N6 --> N9["N9 Conflicts, diff, audit, sub-lists<br/>S2 Sonnet"]
  N6 --> N10["N10 Steps (wizard)<br/>H2 Haiku"]
  N7 --> N10
  N8 --> N11["N11 Independent review<br/>R Sonnet"]
  N9 --> N11
  N10 --> N11
  N7 --> N11
  N11 --> N12["N12 Fixes, docs, commit<br/>lead"]
```

Waves:
1. N0
2. N1, N2, N7 (N7 starts on the contract and plugs in N2's JS interpreter when it lands)
3. N3, N4, N5
4. N6
5. N8, N9, N10 (parallel)
6. N11
7. N12

## Nodes

| Node | Agent | Goal | Owns | Needs | Done when |
|---|---|---|---|---|---|
| **N0 Contract** | lead | `FormSpec` (aggregate parts, layout, fields, rules, commands, steps), expression AST (JSON), `ICommandDefinition`, `FormSubmission`/`FormDiff`, HTTP contract | `Core/Forms/Contract.cs`, `docs/FORMS.md` (contract section) | – | builds; committed before wave 2 |
| **N1 Model** | H1 | `Contact`, `Address` (owner: customer or contact; kind), `Version` on writable entities; metadata with PL/EN labels, relations customer↔contacts↔addresses; seed (several contacts and addresses per customer, a duplicate e-mail on purpose); ACL (sales: own customers' contacts R/C/U; hr: none; admin: all; masked personal phone for managers) | `Crm/Domain/*`, `Crm/Data/*`, `acl.json`, `CrmModel.English` | N0 | builds; existing tests pass; the drift check is clean |
| **N2 Expressions** | S1 | the expression language from N0. Literals, field refs (`contact.email`, `address.postalCode`), `and/or/not`, comparisons, `isEmpty`, `concat`, `upper`, `len`, date `today`/`addDays`, named validators. A type-checker over the model, plus two interpreters with the same semantics: **C#** (`Core/Forms/Expr*.cs`) and **JS** (`frontends/js/forms-expr.js`). Null handling, PL/EN error texts | `Core/Forms/Expr*.cs`, `frontends/js/forms-expr.js` | N0 | builds; a scratch program and a node script run the same 30 sample expressions in both and print equal results (not committed) |
| **N3 Unit of work** | S2 | `SecureDataSource.Write(aggregate changes, ctx)` does create and update across entities in one atomic step on the in-memory context. Each changed field is checked against update/create scope and column rules: masked is read-only, hidden is refused. Row scope is checked before and after. Version check gives a conflict. Returns the applied `FormDiff`. Rollback on any failure | `Core/Data/UnitOfWork.cs`, `SecureDataSource.cs`, `Crm/Data/InMemoryCrmContext.cs` (transaction hooks) | N0, N1 | builds; a scratch program shows: allowed write applied, masked field refused, out-of-scope row refused, stale version conflict, partial failure rolls back |
| **N4 Form validator** | H2 | checks that parts resolve through model relations (depth 1, at most 3 parts), fields readable, write fields allowed for the role (else read-only or refused), rules type-check (N2), commands exist and are granted, limits; PL/EN reasons | `Core/Forms/FormValidator.cs` | N1, N2 | builds; the demo form spec validates for a sales user and is refused with reasons for an employee |
| **N5 Commands** | H1 | `lookupPostalCode` (static PL table of 30 codes to city), `checkDuplicates` (contact e-mail or phone across visible rows only), `normalizePhone` (+48 format), `notifyOwner` (outbox, like tile e-mails); ACL grants in `acl.json` `actions` | `Crm/Commands/*.cs`, `acl.json` (actions only) | N1 | builds; each command callable from a scratch program under a user context |
| **N6 Form engine + endpoints** | lead | load an aggregate for a row, evaluate rules server-side, run commands, submit through N3; `GET /api/forms/{id}/load?rowId`, `POST /api/forms/{id}/evaluate`, `/submit`, `/commands/{name}`; forms as anchored items (row ⋯, list header) and on the board; starter form "Kontakt z adresem" | `Server/FormsApi.cs`, `Crm/App/CrmApp.cs`, `Crm/starter-forms.json` | N3, N4, N5 | curl walk-through: load, edit, evaluate, submit, conflict |
| **N7 Renderer** | H3 | native `<dialog>` form: sections, 1–2 columns, field types (text, number, date, enum, lookup), sub-list for 1:N, live rules through N2's JS interpreter, inline validation, command buttons and on-change triggers, the diff confirmation before save, conflict screen, PL/EN; opened from row ⋯ and from tiles | `frontends/js/forms-*.js`, `forms.css` | N0, N2 (JS) | syntax check passes; with N6 running, the demo form opens, reacts and saves |
| **N8 Copilot + paste-and-fill** | S1 | (a) a sentence at a place gives a FormSpec ("edit contact with address, billing address only for companies"): prompt and schema for opencode, Claude and the rules planner; (b) paste text gives suggested values for the open form's fields, each marked as a suggestion, never saved without Save | `Copilot/FormPlan.cs`, `Copilot/FillPlan.cs`, `RuleBasedPlanner.cs` (forms) | N6 | live through opencode: both demo sentences, and a pasted signature filling contact and address |
| **N9 Robust write** | S2 | conflict resolution UI data (theirs vs mine per field), audit log entries (who changed what, field-level), sub-list add, remove and update in the unit of work, limits per sub-list | `Core/Data/UnitOfWork.cs`, `Core/Forms/Audit.cs`, `Server/FormsApi.cs` (after N6) | N6 | scratch and curl: two users edit the same contact, the second gets a field-level conflict; audit shows both |
| **N10 Steps** | H2 | `steps` in FormSpec: ordered steps with `visibleWhen`; branching by rules; submit at the end; demo "Zmiana adresu": new address → from when → if the city changes, notify the owner | `Core/Forms/Steps.cs`, `frontends/js/forms-steps.js` | N6, N7 | the demo wizard runs end to end in the browser |
| **N11 Review** | R | try to break it: writes outside scope, masked fields smuggled into the submission, forged versions, client-computed values trusted, commands outside ACL, paste-and-fill writing without Save, expression edge cases (null, huge input), PL/EN; run the demo script | report only | N7–N10 | ranked defects with reproduction |
| **N12 Fixes, docs** | lead | fix or reassign defects, update README/CONCEPT/PITCH, LOG, commit | as needed | N11 | demo script passes live; existing tests pass |

## Coordination rules

- **Shared files, one owner per wave:**
  - `SecureDataSource.cs` belongs to S2;
  - `acl.json` belongs to H1 (entities in N1, `actions` in N5);
  - `FormsApi.cs` belongs to the lead in N6, then to S2 in N9;
  - `RuleBasedPlanner.cs` belongs to S1 in N8.
- **Builds:** each agent builds with its own `--artifacts-path .artifacts/<agent>`. Agents do not commit.
- **Independent review:** R is a fresh Sonnet agent. It sees the code and docs, not the authors' reasoning.
- **No dead ends:** if a node is blocked, its agent continues its own next node where possible, or reports back.

## Demo script

1. Ewa (sales) opens *Klienci*, ⋯ on a customer → "Edytuj kontakt z adresem":
   - she changes the postal code, and the city fills in from the lookup;
   - she ticks "billing same as correspondence", and the billing section hides;
   - she types an e-mail that already exists, and a duplicate warning appears with a link;
   - on Save she sees the diff (contact 2 fields, address 3 fields), and the change is recorded in the audit.
2. Ewa pastes an e-mail signature, and the contact and address are filled as suggestions. She accepts them and saves.
3. Jan builds a form at ✨ on the customers list: "szybkie dodanie klienta z kontaktem i adresem, NIP wymagany dla firm".
4. Concurrency: Michał and Ewa edit the same contact. The second save gets a field-level conflict.
5. Marta (employee) tries to open the form and is refused with a reason. A manager sees the personal phone masked and read-only.
6. Everything again in EN.
