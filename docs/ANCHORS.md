# Anchors: build where the need is (research and design)

Iteration of 2026-12-16. Question: how should "✨+ anywhere" work, so that what the user asks for is built
*in the context of the place where they clicked* (a row, a column, a screen, the menu), and lives there?

## What others do, and what we take from it

| Product | Mechanism | Lesson for Alive |
|---|---|---|
| Salesforce Lightning record pages | components get `recordId` / `objectApiName` from the page; the docs say not to let admins type the record id; visibility rules by record values, user and device | **context is injected by the place, never typed**; a "shows when" rule per anchored item; keep rules few (they advise separate pages over many rules) |
| Shopify admin UI extensions | a fixed catalog of named **targets** per page, e.g. `admin.order-details.block.render` (inline block) vs `admin.order-details.action.render` (More actions menu), plus a `should-render` target | **anchors are a closed, named catalog**, and each target fixes the *kind* of thing: a block shows, an action does |
| Dynamics 365 Copilot | record summary moved from the side pane into an **insights banner at the top of the record** (2025 wave 2) | output **in place** beats a chat pane; the side pane stays for questions |
| Power Apps component framework | field controls bound to a column, dataset controls for rows, grid customizer with cell renderers; one customizer per grid; renderers are UI-only, they must not change values used for sorting or filtering | a column badge is **display-only**; anything that should sort or filter must be part of the query |
| Airtable field agents / Notion AI autofill | an AI prompt per row, referencing the row's fields; preview on the first record that has the fields; regenerate on edit; costs credits per row | the cell-level idea is right, but **an LLM per row** is slow, costly and can differ cell to cell. Alive should let the LLM compose **one deterministic rule** that then runs for every row, under the ACL |

Sources: [Salesforce: record page components](https://developer.salesforce.com/docs/atlas.en-us.lightning.meta/lightning/components_config_for_app_builder_record_home.htm),
[Salesforce: dynamic forms](https://admin.salesforce.com/blog/2019/break-up-your-record-details-with-dynamic-forms),
[Shopify: order targets](https://shopify.dev/docs/api/admin-extensions/latest/targets/orders),
[Shopify: block extension API](https://shopify.dev/docs/api/admin-extensions/2026-04/target-apis/core-apis/block-extension-api),
[Dynamics 365: summarize records](https://learn.microsoft.com/en-us/dynamics365/sales/copilot-summarize-records),
[Power Apps: grid customizer](https://learn.microsoft.com/en-us/power-apps/developer/component-framework/customize-editable-grid-control),
[Power Apps: field and dataset controls](https://learn.microsoft.com/powerapps/developer/component-framework/add-custom-controls-to-a-field-or-entity),
[Airtable: AI in fields](https://support.airtable.com/docs/using-airtable-ai-in-fields),
[Notion: AI for databases](https://www.notion.com/help/autofill).

**The position this gives Alive:** Shopify-style named targets + Salesforce-style injected context +
Dynamics-style in-place output + the *composition* of Airtable/Notion without an LLM per cell. The LLM
writes a small spec once; the engine runs it everywhere, inside the user's permissions.

## The model: a closed catalog of anchor targets

An anchor target = a **place** (screen + slot) × a **kind of output**. The application declares the targets
(like Shopify); the copilot cannot invent places.

| Target | Where it shows | Context injected | What may be built | Example |
|---|---|---|---|---|
| `board` | the tile board (today) | none | a tile | "unused leave" |
| `screen.{id}.banner` | strip of mini-tiles above a list | the screen's entity and its fixed filters | a tile whose sensor *narrows* the screen's view | on *Requests*: "waiting more than 3 days" |
| `screen.{id}.row.detail` | an expandable panel under a row | the row's entity and `$row` (its id) | a tile whose sensor is joined to the row | on *Employees*, row Ewa: "her absences this year" |
| `screen.{id}.row.action` | the row's ⋯ menu | `$row` | one action with a preview, no face | "send this person the onboarding checklist" |
| `screen.{id}.column.{field}` | a badge in each cell of a column | the row's visible values | a **badge rule**: conditions → colour + short text | at *Close date*: red "overdue" when before today and not won |
| `screen.{id}.selection` | toolbar when rows are ticked | the chosen `$rows` | a one-off action, nothing saved unless asked | tick 4 people → "invite them to training" |
| `menu.{section}` | a new menu item | the section | a saved view (today's live views) | "my overdue deals" |

Rules that follow from the research:
1. **Context is bound by the server, not trusted from the client.** The client says "row 42 of screen
   *employees*"; the server re-opens row 42 through the secure data layer for this user (404 if not visible)
   and only then binds `$row`. Same for the screen's fixed filters: taken from the screen definition, not from
   the request.
2. **The target fixes the shape.** A column target can only produce a badge rule; a row action only an action.
   This keeps the copilot's job small (fewer ways to be wrong) and the UI predictable.
3. **Badges are display-only** (Power Apps lesson). A badge never changes what the list sorts or filters by.
   If the user wants "only overdue", that is a banner tile or a view, not a badge.
4. **One deterministic rule, not an LLM per row** (Airtable/Notion lesson). Badge rules use the same filter
   ops as views, evaluated over the row values the user already sees (masked fields cannot be inputs: the
   validator refuses them, as for filters).
5. **"Shows when"** (Salesforce lesson): an anchored item may carry a condition on the row (e.g. the row detail
   panel only for status *requested*). Few rules; a validator limit (at most 3 conditions).
6. **Personal by default.** Anchored items belong to the user who made them, like tiles. Sharing a recipe is a
   later step (the receiver runs it under *their* ACL).

## The ✨ wand: interaction

1. **Where the wand appears.** On hover: at the end of a row, in a column header's menu, next to a screen
   title, at a menu section. A toolbar switch **"✨ Dobuduj / Build here"** shows all anchor points at once
   (like an app builder's edit mode, but for end users); outside that mode only hover shows them, so the
   normal app stays clean.
2. **The dialog starts with the context as a chip**, so the user sees what the copilot sees:
   *"Lista: Pracownicy › wiersz: Ewa Szymańska"* or *"Kolumna: Termin zamknięcia"*. The chip can be removed
   (fall back to the screen, then the board).
3. **Suggestions by target and field type** (no typing needed for the demo):
   - date column → "odliczanie", "po terminie na czerwono", "w tym tygodniu";
   - number column → "powyżej progu", "top 10 %";
   - employee row → "jego nieobecności", "saldo urlopu", "przypomnij mu…";
   - deal row → "historia etapów", "przypomnij opiekunowi".
4. **Preview in place.** The draft appears *where it will live* with a dashed outline and "szkic":
   the badge in every visible cell, the panel under the row, the mini-tile in the banner. **Dodaj / Add** keeps
   it, **Odrzuć / Discard** removes it. No separate preview screen.
5. **The manifest names the place**: "lives on *Employees*, in each row; reads only that row's absences;
   may email that person after your confirmation".

## Contract changes (small, on top of tiles)

```json
"anchor": { "target": "screen.row.detail", "screen": "employees", "field": null, "showWhen": [] }
```

- `TileSpec.Anchor` (null = board). `target`: `board | screen.banner | screen.row.detail | screen.row.action |
  screen.column | screen.selection | menu`.
- Token `$row`: the anchored row's id, usable as a filter value on the relation that points to the row's entity
  (`employee.id eq $row` for absences under an employee row). Resolved and checked by the server per request.
- New spec kind for column targets: `BadgeRule { field, rules: [{ when: [filters], tone: ok|warn|bad|info, text }] }`,
  first matching rule wins; evaluated over the visible row values.
- `POST /api/copilot/anchor` `{ intent, anchor: { target, screen, field?, rowId?, rowIds? } }`;
  `GET /api/screens/{id}/anchors` returns the user's anchored items for a screen (badges, banners, row panels,
  row actions), so a list renders in one round trip; `POST /api/screens/{id}/rows/{rowId}/anchors/{tileId}/run`
  runs a row panel lazily on expand.

## Effort and order (demo first)

1. **Row detail + row action on *Employees* and *Deals*** (strongest demo moment: "about this person").
2. **Column badge on dates** ("overdue" in red): visual, quick to understand, no LLM per cell.
3. **Screen banner** (re-uses tiles almost as they are).
4. Selection toolbar, menu target, "shows when".

Risks: anchors drift when a screen changes (screen ids and fields must be stable; the drift check of the
schema extends to screens); clutter (limit per slot: 3 badges per column, 3 banners per screen); performance
(badges are evaluated in the same request as the list; row panels lazily).

## Sales angle

"Ask where you work": the demo moves from the board to the list the buyer recognises. Click ✨ on Ewa's row,
"her leave this year and remind her", the panel appears under her row, preview, send. Then ✨ on the close-date
column, "red when overdue", every row lights up. Two clicks, no screen designer, no developer, same ACL.

## HTTP contract (N0, binding for all nodes)

C# types: `src/Alive.Core/Anchors/Contract.cs`; `TileSpec.Anchor`, `TileSpec.Badge`; faces `badge` and `action`;
`UserContext.Rows` (bound rows). Headers as everywhere: `X-User`, `X-Lang`.

| Call | Body | Answer |
|---|---|---|
| `GET /api/screens/{id}/anchors` | | `{ slots:[{target, field?, suggestions:[...]}], banner:[TileCard], columns:{ "<field>": [{tileId, title, badges:[{rowId, tone, text}]}] }, rowDetails:[{tileId, title, icon, showWhen, rows:[rowId]}], rowActions:[{tileId, title, label, showWhen, rows:[rowId]}], selectionActions:[{tileId, title, label}] }` badges and `rows` are for the screen's default run (no `?args=`). `rows` = the screen rows the item applies to: all of them without `showWhen`, else those where every condition holds (conditions are filters on columns of the screen's view, max 3) |
| `POST /api/screens/{id}/anchors/badges` | `{args?}` | `{ columns:{...} }` as above, for a re-run with date args |
| `POST /api/screens/{id}/rows/{rowId}/anchors/{tileId}/run` | `{args?}` | tile detail as `GET /api/tiles/{id}` (sensor bound to the row; 404 when the row is not visible or not in the item's `showWhen`) |
| `POST /api/screens/{id}/rows/{rowId}/anchors/{tileId}/actions/{index}/preview` / `execute` | `{rowIds?}` | as for tiles; for row actions rowIds defaults to the anchored row |
| `POST /api/copilot/anchor` | `{intent, anchor:{target, screen, field?, rowId?, rowIds?, section?}}` (menu: `section`, kept as the item's section) | draft: `{tile:{id,title,state:"draft",...}, spec, preview}`; `preview` by target: row detail = tile detail; column = `{badges:[...]}` over the screen rows; row action = `{effects:[...]}` for the row; banner = TileCard; 422 `{reasons}` |
| `POST /api/tiles/{id}/save`, `DELETE /api/tiles/{id}` | | as for tiles (anchored tiles are tiles) |
| `POST /api/screens/{id}/selection/preview` / `/selection/execute` | `{tileId, rowIds}` (1–50 visible rows) | action 0 of a saved or draft `screen.selection` tile on this screen, over the ticked rows its sensor reads (`$rows`); execute of a draft removes it |
| `GET /api/menu/anchors` | | `{ slots:[{target:"menu", suggestions}], items:[{tileId, title, icon, section}] }`; `section` = the item's `anchor.field`, the menu group (1–40 chars, max 3 per section); opening an item is `GET /api/tiles/{id}` |

TileCard = an element of `GET /api/tiles`. Anchored tiles do **not** appear on the board (`GET /api/tiles` lists
only tiles with no anchor or target `board`). Limits: 3 items per slot (per column, per banner, per row slot).
