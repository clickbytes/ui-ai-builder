# Alive: how it should work to sell well

Iteration of 2026-12-16 (5-minute timebox). Hypotheses, not validated with buyers.

## One line

**"Your application grows the screens and helpers your people need, in their own words, inside their permissions."**
(PL: *Aplikacja, która w trakcie pracy dorabia sobie ekrany i pomocników, słowami użytkownika i w granicach jego uprawnień.*)

## Who buys and why

| Buyer | Pain today | What Alive changes |
|---|---|---|
| CIO / head of IT in a mid-size company with in-house CRM, HR or ERP | a backlog of "one more report / one more screen" tickets, each days or weeks | the user builds it in a minute; IT reviews only what proved useful (promotion by PR) |
| Data protection officer / security | **every Excel export is data leaving the system**, outside any ACL or audit | the need behind the export becomes a tile inside the system, under the same ACL, with an audit log |
| Line managers (HR, sales, team leads) | waiting for IT, copying data around, reminders by hand | mini-apps that watch, propose and act after one click |

**Wedge: "the anti-export".** Every Excel export is a missing tile. Count exports before and after: a number a buyer understands.

## The demo (7 minutes, three wow moments)

1. **Same sentence, three worlds (1 min).** "Show people on annual and maternity leave" as HR, as a manager, as an employee.
   Three different, correct answers. Point: *the AI cannot leak what the role cannot see.*
2. **A refusal that builds trust (1 min).** The manager asks to filter by the masked type. The answer explains why
   and offers what is possible. Point: *it does not lie with an empty list.*
3. **A tile that acts (2 min).** HR: "remind people who have more than 10 days of leave left". The tile shows
   its **permission manifest** ("reads leave balances; may email employees; you confirm every send"), a preview of
   the 5 emails, **Send**, a 60-second **Undo**, and an entry in the **action log**.
4. **Flip the tile (30 s).** The back shows the recipe in plain language; "change the threshold to 5 days" by talking.
5. **From user to product (1 min).** The tile used by many people becomes a pull request: the developer sees a small,
   reviewable spec, not generated code. Point: *IT keeps control and the backlog shrinks.*
6. **PL/EN switch and a local model (30 s).** The same in English; with a locally hosted model (not set up yet; the default opencode models are remote): *data does not leave the company.*
7. **Close with numbers (1 min)**: see Proof points.

**Update (anchors):** open the demo in a list the buyer recognises, not on the board: ✨ on Ewa's row
("her leave and remind her"), ✨ on the close-date column ("red when overdue"). "Ask where you work."

**Update (forms):** after the ✨ moments, edit something real: ⋯ on a customer → "Kontakt z adresem"; type a postal
code and the city fills in, type an e-mail that exists and the duplicate shows up, Save shows exactly what changes in
two tables. Then paste an e-mail signature into "Wklej i wypełnij". "Business logic, without a developer, inside the ACL."

## What must look good (demo build priorities)

1. **Speed:** an answer in under 5 s (now 3–8 s); show progress ("I am reading the leave data you can see…").
2. **Tile faces**, not tables: counter, sentence, countdown, team coverage heatmap, sparkline. Tables only inside dialogs.
3. **No empty or broken states:** realistic seeded data relative to today, starter tiles for every role, a "demo date" control.
4. **Permission manifest and action log** visible in the UI: security sells when people can see it.
5. **PL/EN** across UI, field labels, refusals and copilot answers.
6. **One sales-specific story:** sales manager tiles (pipeline at risk, deals closing this week, "nudge the owner"),
   because sales buyers recognise their own day.

## Proof points to measure (research = sales material)

| Claim | Measure | Today |
|---|---|---|
| The copilot understands people | % of a test set of sentences (per role) giving the expected spec | 5 live sentences, all reasonable; no test set yet |
| It cannot leak | security scenarios across the three layers, incl. validator bypass | 107 tests pass |
| It is fast | median seconds from sentence to tile | 3–8 s (opencode, free remote model) |
| It saves IT time | time to a new screen: ticket vs tile | not measured (needs a pilot) |
| It replaces exports | exports per user per week before and after | not measured (needs a pilot) |

## Differentiation (to be checked against the market)

| | Alive | Low-code builders (Retool, Power Apps) | Copilots in office suites | BI (Looker, Power BI) |
|---|---|---|---|---|
| Who builds | the end user, in the running app | a builder or developer | the end user | an analyst |
| Bounded by the app's own ACL, per row and column | yes, enforced in the data layer | depends on setup | depends on the connector | yes, for reads |
| Can act (email, approve) | yes, from a catalog, human-confirmed, audited | yes, built by developers | partly | no |
| Path into the product | spec promoted by PR | separate app | none | separate reports |
| Runs with a local model | possible, not set up yet | n/a | no | n/a |

## Packaging hypothesis

**An SDK for existing .NET applications**: describe the model (or generate it from EF Core), map roles to the ACL,
register actions, add the tile board. "Live tiles in your app in a day." On-premises with a local model as the
privacy argument; per-seat licence; IT keeps the promotion pipeline.

## Objections and answers

| Objection | Answer built into the product |
|---|---|
| "AI will do something stupid" | the AI composes, a person clicks; preview, undo, limits, log |
| "AI will show data it should not" | the copilot only sees the role's slice; the data layer enforces the ACL even if the validator is bypassed |
| "Our data cannot go to the cloud" | needs a locally hosted model: not set up yet (today's opencode models are remote) |
| "This will become shadow IT" | every tile is a reviewable spec; popular ones go through a PR into the product |
| "Inference from dates reveals maternity leave" | known open problem; field-set sensitivity rules are on the roadmap: say it before the buyer finds it |

## What this changes in the research plan

1. Build the **action layer** (catalog, manifest, preview, undo, log) before Blazor: it is the strongest demo moment.
2. Add a **test set of sentences** now: it is both the research measure and the main sales number.
3. Add **leave balances** and **sales-manager tiles**: the two stories buyers recognise.
4. Keep everything runnable offline with the `rules` planner or a locally hosted model; the demo must not depend on a cloud key.
