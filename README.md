# Alive: live views in a running micro-CRM

An experiment: a working micro-CRM (employees, absences, customers, deals, contracts, payslips)
where a user describes a missing view in a sentence, an AI copilot composes it from what the
user's role may read, and the user saves it in their own menu at runtime. Nothing is deployed.

See [CONCEPT.md](CONCEPT.md) for the question, the model, the decisions and the open problems,
and [docs/API.md](docs/API.md) for the HTTP API.

## Run

Requirements: .NET 10 SDK; for the default copilot, the `opencode` CLI on `PATH`.

```
run                         # Windows (cmd or PowerShell): build and start with alive.json
./run.sh                    # bash
run -Planner rules          # override a setting (PowerShell-style options)
./run.sh --planner rules    # the same in bash
run test                    # test suite;  run build: build only;  run help
```

`run` builds the launcher and starts it with `alive.json`, the configuration in this folder.
Command-line options override it; settings left `null` are asked at startup.

| Setting | Option | Values |
|---|---|---|
| `frontend` | `-Frontend` / `--frontend` | `js` (Blazor later) |
| `planner` | `-Planner` / `--planner` | `opencode` (local CLI, default), `rules` (offline keywords), `claude` (Claude API) |
| `openCode.models` | `-Model` / `--model id[,id]` | tried in order until one answers with a plan |
| `openCode.path` | | path to `opencode.exe` or the npm `opencode.cmd` shim; default: found on `PATH` |
| `openCode.timeoutSeconds` | | per model, default 120 |
| `claude.model` | `-Model` with `-Planner claude` | default `claude-opus-5-5`; needs `ant auth login` or `ANTHROPIC_API_KEY` |
| `urls` | `-Urls` / `--urls` | default `http://localhost:5080` |
| `viewsFile` | `-Views` / `--views` | where user views persist, relative to the config file |
| | `-Config` / `--config` | another configuration file |

The opencode copilot runs `opencode run -m <model> <prompt>` in an empty temporary folder, with the
user's catalog slice and the plan's JSON Schema in the prompt; the `.cmd` shim is resolved to
`opencode.exe` so the prompt never passes through cmd.exe quoting.

Open http://localhost:5080, pick a user, and try:

| User | Sentence | Result |
|---|---|---|
| Anna (HR) | pokaż osoby na urlopie wypoczynkowym i macierzyńskim | three people with the leave type |
| Piotr (IT manager) | the same | refused, with an explanation: the type is not visible to managers |
| Piotr | kto jest dziś nieobecny | his department, type shown as "nieobecność" |
| Marta (employee) | the same as Anna | only herself, with her own type |
| Ewa (sales) | moje szanse sprzedaży | only her deals |

Save a draft with **Zapisz w menu**; it appears under "Moje widoki" for that user only.
User views persist in `data/views.json` (see `viewsFile`).

## Tiles: mini-apps on each user's board

The start screen is **Moje kafelki / My tiles**: each user's own mini-apps. A tile watches rows (a view under
the user's ACL), shows a face (counter, sentence, bars, countdown, list) and offers actions from a catalog
(`sendEmail`, `decideAbsence`, `createReminder`), always with a preview and the user's confirmation.
Emails wait 60 s in the outbox (**Cofnij / Undo**), every run is in the action log, and each tile shows its
permission manifest and its recipe in plain language. Every user starts with tiles for their role
(`src/Alive.Crm/starter-tiles.json`); **+ Nowy kafelek** builds one from a sentence with the copilot.
The PL | EN switch covers the UI, labels, validator reasons and copilot answers. Contract: `docs/TILES.md`.

## Anchors: build where you work (✨)

Every list screen has wand points: at a row, in a column header, by the screen title, on ticked rows, at a
menu section (all visible with **✨ Dobuduj / Build here** in the top bar). The sentence said there is built
*for that place*: a panel under the row ("her leave this year and remind her"), a row ⋯ action, a badge in
each cell of a column ("red when overdue": one rule written by the copilot, evaluated for every row, not an
LLM per cell), mini-tiles above the list, a one-off action over ticked rows, or a menu item. The server fixes
the place and binds the row under the user's ACL (`$row`, `$rows`); the copilot only fills in what is built.
Design and research: `docs/ANCHORS.md`; work plan: `docs/ANCHORS-PLAN.md`.

## Forms: popups that change data across entities

A form is a popup over an aggregate: a customer with its primary contact and its addresses, edited as one thing.
It is data like views and tiles: parts (1:1 or 1:N), sections, rules in a small expression language
(visible / required / read-only when, computed values, validations: NIP, postal code, e-mail, phone), commands from a
developer-written catalog (postal code → city, duplicate check, phone format, notify the owner) and optional steps.
The browser evaluates the rules instantly (`forms-expr.js`); the server evaluates the same rules again (C#, identical
semantics) and writes everything through one unit of work: all or nothing, every field checked against the role's
ACL, a diff before saving, optimistic concurrency with field-level merge, and an audit log masked per reader.
The copilot builds a form from a sentence at a place (row ⋯, banner), and *paste and fill* turns an e-mail signature
into suggested values that the user accepts before saving. Starter forms on *Klienci*: "Kontakt z adresem" (row ⋯),
"Szybkie dodanie klienta" (above the list), "Zmiana adresu" (two-step wizard). Design: `docs/FORMS.md`; plan and
status: `docs/FORMS-PLAN.md`.

## Test

```bash
dotnet test
```

52 scenarios: the same sentence for different roles, refusals with reasons, malicious specs,
validator bypass, row scope, masked values, ACL changes, normal operations (leave requests,
approvals, deal stages, customers) and the HTTP lifecycle of a view.

## Layout

```
src/Alive.Core       schema, ACL, spec, validator, engine (expression trees), secure data layer, view store, catalog slice
src/Alive.Crm        the micro-CRM: entities, seed, in-memory "DbContext", acl.json, built-in screens, commands, rule planner
src/Alive.Copilot    LLM planners: opencode (local CLI) and Claude (structured output), shared prompt
src/Alive.Server     ASP.NET Core minimal API, static frontend hosting
src/Alive.Launcher   entry point: reads alive.json, options override, asks for the rest
alive.json, run*     launcher configuration and scripts
frontends/js         vanilla JavaScript frontend (no build, no CDN)
tests/Alive.Tests    xUnit scenarios
```
