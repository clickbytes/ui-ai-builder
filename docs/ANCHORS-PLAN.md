# Anchors: work plan as a dependency graph

Plan for building `docs/ANCHORS.md`. Every node is done by exactly one agent. The team is the lead plus four
agents (W1–W4). The lead owns the contract, server integration, the final review and the commits. No new
tests while the prototype is being built (user's decision): a node is done when the solution builds, the
existing suite still passes, and the node's live check works.

## Graph

```mermaid
graph TD
  N0["N0 Contract<br/>lead"] --> N1["N1 $row binding<br/>W1"]
  N0 --> N2["N2 Badge rules<br/>W2"]
  N0 --> N3["N3 CRM anchor targets<br/>W3"]
  N0 --> N4["N4 Wand UI shell<br/>W4"]
  N1 --> N5["N5 Anchor copilot<br/>W1"]
  N2 --> N5
  N3 --> N5
  N1 --> N6["N6 Server endpoints<br/>lead"]
  N2 --> N6
  N3 --> N6
  N4 --> N7["N7 In-place rendering<br/>W4"]
  N6 --> N7
  N6 --> N8["N8 Selection, menu, showWhen<br/>W2"]
  N5 --> N9["N9 Live review<br/>W3"]
  N7 --> N9
  N8 --> N9
  N9 --> N10["N10 Fixes, docs, commit<br/>lead"]
```

Waves: **1** = N0 · **2** = N1, N2, N3, N4 (parallel) · **3** = N5, N6, then N7, N8 · **4** = N9 · **5** = N10.

## Nodes

| Node | Agent | Goal | Owns (files) | Needs | Done when |
|---|---|---|---|---|---|
| **N0 Contract** | lead | `Anchor` on `TileSpec` (target, screen, field, showWhen), `BadgeRule`, the `IAnchorTargets` interface, `$row`/`$rows` tokens, the HTTP contract in `docs/ANCHORS.md` | `Core/Tiles/TileSpec.cs`, `Core/Anchors/Contract.cs`, `docs/ANCHORS.md` | – | builds; the contract is committed before wave 2 starts |
| **N1 `$row` binding** | W1 | the server binds the anchored row: it reopens it through `SecureDataSource` for the user (404 when not visible), turns `$row`/`$rows` into id filters on the relation to the row's entity, and the validator and engine accept the tokens only when the anchor is bound | `Core/Anchors/AnchorBinder.cs`, edits to `SpecValidator.cs` and `ViewEngine.cs` | N0 | an absence tile under Ewa's row returns only her rows; a row outside the scope gives 404; a token without an anchor is refused |
| **N2 Badge rules** | W2 | `BadgeValidator` (the field must be visible, not masked; at most 3 rules; filter ops as in views) and `BadgeEvaluator` (first matching rule over the visible row values gives a tone and text) | `Core/Anchors/Badge*.cs` | N0 | "deal overdue" over the deals screen rows gives `bad` on the right rows; a masked field is refused |
| **N3 CRM anchor targets** | W3 | the catalog of places per built-in screen (which slots, which fields may carry badges, which relation joins a row tile to the row), suggestions by target and field type in PL/EN, stable screen ids plus a drift check, demo starter anchors (Employees row panel, Deals close-date badge) | `Crm/App/AnchorTargets.cs`, `Crm/starter-anchors.json`, `BuiltInScreens.cs` (ids only) | N0 | every built-in screen lists its targets; starter anchors validate for their users |
| **N4 Wand UI shell** | W4 | the ✨ wand on row hover, in column header menus, by the screen title and at menu sections; the "✨ Dobuduj / Build here" switch; the dialog with the context chip and suggestion chips; PL/EN | `frontends/js/anchors-*.js`, `anchors.css` | N0 | `node --check` passes; the wand opens with the right context on every list screen (checked against the contract) |
| **N5 Anchor copilot** | W1 | one prompt and plan schema per target kind (row tile, row action, badge rule, banner), the context (screen, row label, field) placed in the prompt, the rules planner covering the demo sentences, opencode and Claude | `Copilot/AnchorPlan.cs`, edits to `RuleBasedPlanner.cs` | N1, N2, N3 | live through opencode: "jej urlopy w tym roku" on Ewa's row and "na czerwono po terminie" on close date produce valid drafts |
| **N6 Server endpoints** | lead | `POST /api/copilot/anchor`, `GET /api/screens/{id}/anchors` (badges computed in the same request as the list), `POST …/rows/{rowId}/anchors/{tileId}/run` (lazy row panel), save, delete, limits per slot (3) | `Server/AnchorsApi.cs` | N1, N2, N3 | curl walk-through of the demo script returns the documented shapes |
| **N7 In-place rendering** | W4 | lists render anchored items: badges in cells, a row panel loaded on expand, a row ⋯ action with preview and send, a banner of mini-tiles; drafts appear in place with a dashed "szkic" outline and Add/Discard | `frontends/js/anchors-render.js`, `screens.js` (hooks only) | N4, N6 | in the browser, the demo script runs end to end in PL and EN |
| **N8 Selection, menu, showWhen** | W2 | the toolbar for ticked rows (one-off action, nothing saved unless asked), the `menu` target (saved view as a menu item), `showWhen` conditions (at most 3) | `Core/Anchors/ShowWhen.cs`, `Server/AnchorsApi.cs` (selection/menu section, after N6) | N6 | ticking 4 people gives one preview with 4 effects; a showWhen panel shows only on matching rows |
| **N9 Live review** | W3 (not the author of N1, N5 or N8) | runs the app with opencode and follows the demo script; tries to break the binding (forged rowId, row outside scope, masked badge field, token without anchor); reports defects with steps to reproduce | report only; changes no code | N5, N7, N8 | a written report: what works, defects ranked by severity |
| **N10 Fixes, docs, commit** | lead | fixes the defects from N9 (or assigns them back to the owning agent), updates README/CONCEPT/PITCH (the demo now starts in a list), LOG.md, commits | as needed | N9 | demo script passes live; existing tests pass; committed |

## Coordination rules

- **No two agents edit one file at the same time.** Shared files get one owner per wave:
  - `SpecValidator.cs` and `ViewEngine.cs` belong to W1 in wave 2;
  - `AnchorsApi.cs` belongs to the lead in N6, then to W2 in N8;
  - `screens.js` belongs to W4.
- **Separate build folders:** `dotnet build --artifacts-path .artifacts/<agent>`.
- **Agents do not commit.** The lead reviews each node's result before the nodes that depend on it start.
- **N9 is an independent check.** It is run by an agent that wrote none of the security code (N1, N5, N8).
- **Blocked nodes:** if a node is blocked, its agent moves on to an independent task from its own list, or reports back. It never edits another agent's files.

## Demo script (the target of N7 and N9)

1. Anna opens *Pracownicy* and hovers over Ewa's row. She clicks ✨ and the dialog shows the context chip "wiersz: Ewa Szymańska". She types "jej urlopy w tym roku i przypomnij o saldzie". A draft panel appears under the row. She clicks **Dodaj**, then **Podgląd**, then **Wyślij**, then **Cofnij**.
2. Jan opens *Szanse* and clicks ✨ in the menu of the *Termin zamknięcia* column. He types "na czerwono po terminie, na żółto w tym tygodniu". Every row lights up, and he clicks **Dodaj**.
3. Piotr does the same on *Nieobecności* with the masked *Typ* column. He gets a refusal with an explanation.
4. Switch to EN: the same anchors and texts appear in English.

## Status (2026-12-16)

All nodes N0–N10 done: lead + four Haiku agents (W1 binding and copilot, W2 badges and selection/menu/showWhen,
W3 CRM places and the independent live review, W4 frontend). Commits `e37ac58` … this one.

N9 review: no critical findings (no data leak, no action outside its scope across the attack list).
Fixed in N10: row-panel actions could not run (H1); the slot limit could be bypassed by saving drafts (M1);
opencode badges ignored closed deal stages (M3, prompt); the masked-column refusal had no reason (M4, now 422
with an explanation); a dead opencode cost the timeout once per fallback model (M5, one deadline per answer);
a missing anchor gave 500 (L1); row-bound tiles on board routes gave 403 (L2, now 404); starter anchors were
skipped after a draft (L3); English role labels in refusals (L6).

Open: the copilot never proposes `showWhen` (M2; the server side works); row-action row ids are sensor ids and
unknown ones are skipped with a note rather than 404 (L4); outbox ids are sequential (L5); drafts have no
expiry (L8); the frontend has not been clicked through in a browser.
