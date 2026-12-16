# Tiles: mini-apps on the user's board (contract)

Lead-owned contract for the tile layer. C# types: `src/Alive.Core/Tiles/TileSpec.cs`.

## Anatomy

A tile = **sensor** (a view spec: which rows it watches, through the secure data layer) →
**rule** (needs attention when rows ≥ `minRows`) → **actions** (from the action catalog, ACL-bound) →
**face** (how it looks on the board). A person always clicks; the AI composes but never executes.

## Tile spec (JSON, camelCase)

```json
{
  "title": "Niewykorzystany urlop",
  "titleEn": "Unused leave",
  "icon": "mail",
  "view": { "title": "Niewykorzystany urlop", "component": "table", "entity": "leaveBalances",
            "columns": ["employee.id", "employee.fullName", "employee.email", "remainingDays"],
            "filters": [{ "field": "remainingDays", "op": "gt", "value": 10 }],
            "sort": { "field": "remainingDays", "direction": "desc" } },
  "rule": { "minRows": 1 },
  "face": { "kind": "sentence", "template": "{{count}} osób ma ponad 10 dni urlopu do wykorzystania", "unit": "osób" },
  "actions": [
    { "action": "sendEmail", "label": "Wyślij przypomnienie",
      "params": { "to": "employee",
                  "subject": "Niewykorzystany urlop",
                  "body": "Dzień dobry {{employee.fullName}},\nzostało Ci {{remainingDays}} dni urlopu. Zaplanuj je proszę." } }
  ],
  "autonomy": 1
}
```

- `icon`: `mail | calendar | chart | alert | clock | people | money | check`.
- `face.kind`: `counter` (count + unit) · `sentence` (`template` with `{{count}}`; summary sensors also `{{top}}`) ·
  `bars` (summary sensor: top groups with counts) · `countdown` (days until the earliest `dateField`) ·
  `list` (first 3 values of `labelField`).
- `autonomy`: 0 shows · 1 proposes per row · 2 batch with one confirmation. Nothing runs automatically.

## Action catalog (application-owned, `src/Alive.Crm/Actions/`)

| Action | Params | Targets | ACL |
|---|---|---|---|
| `sendEmail` | `to` (relation path to an employee, e.g. `employee`, `owner`; or `me`), `subject`, `body` (templates) | the employee of each chosen row; the view must include `<to>.id` | role `actions.sendEmail` = recipient scope (`Self`, `Department`, `All`) |
| `decideAbsence` | `approve`: `"true"` or `"false"` | rows of `absences` with status `requested` | role `actions.decideAbsence` + absence update grant (as today) |
| `createReminder` | `subject`, `body` (templates), optional `dateField` | a reminder for the user themself, per row | role `actions.createReminder` (always `Self`) |

Template placeholders `{{path}}` may name only columns of the sensor view that are **visible** to the role
(not masked, not hidden). Unknown or masked placeholders are a validation error.

## Effects, outbox, log

- Every send goes to the **outbox** with `sendAfter = now + 60 s`; until then the creator can **undo**. After that it
  counts as sent (no SMTP in the prototype).
- Every execution writes an **action log** entry: when, who, tile, action, number of effects, summary.
- Execution never trusts the client with rows: the server re-runs the sensor, takes the chosen `_id`s from its own
  result, builds the effects again and runs them.

## HTTP API (all calls: `X-User`, and `X-Lang: pl|en`, default `pl`)

| Call | Body | Answer |
|---|---|---|
| `GET /api/tiles` | | `[{id, title, icon, state, face, actions:[{index, action, label}], autonomy}]` (`state`: `draft`/`saved`; `face` is a TileFaceValue) |
| `GET /api/tiles/{id}` | | `{tile:{id,title,icon,state,uses}, spec, result, face, manifest, recipe:[lines], log:[entries]}` |
| `POST /api/tiles/{id}/run` | `{args?}` | same as GET detail (date-range args as for views) |
| `POST /api/tiles/{id}/actions/{index}/preview` | `{rowIds:[...]}` | `{effects:[{rowId, kind, summary, details}]}` |
| `POST /api/tiles/{id}/actions/{index}/execute` | `{rowIds:[...]}` | `{executed, outboxIds, undoUntil, messages}` |
| `POST /api/copilot/tile` | `{intent}` | draft: same shape as GET detail; or 422 `{reasons}` |
| `POST /api/tiles/{id}/save` | `{title?}` | `{tile}` |
| `DELETE /api/tiles/{id}` | | 204 |
| `GET /api/outbox` | | my messages `[{id, toName, toEmail, subject, body, kind, status, createdAt, sendAfter}]`, `status`: `queued`/`sent`/`cancelled` |
| `POST /api/outbox/{id}/undo` | | `{id, status}`; 409 when already sent |
| `GET /api/actions/log` | | my action log entries, newest first |

TileFaceValue: `{kind, count, attention, text?, bars?:[{label,count}], daysLeft?, items?}`.
Manifest: `{reads:[...], can:[...], cannotSee:[...]}`, sentences in the user's language.
Recipe: plain-language lines generated from the spec (deterministic, not by an LLM).

## Starter tiles

`src/Alive.Crm/starter-tiles.json`: `[{"login": "anna", "tiles": [TileSpec, ...]}, ...]`. Each user gets theirs as
saved tiles on first start (so they can delete or rename them like their own).
