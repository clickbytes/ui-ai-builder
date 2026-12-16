# Alive: live views in a running micro-CRM

An experiment: a working micro-CRM (employees, absences, customers, deals, contracts, payslips)
where a user describes a missing view in a sentence, an AI copilot composes it from what the
user's role may read, and the user saves it in their own menu at runtime. Nothing is deployed.

See [CONCEPT.md](CONCEPT.md) for the question, the model, the decisions and the open problems,
and [docs/API.md](docs/API.md) for the HTTP API.

## Run

Requirements: .NET 10 SDK.

```bash
dotnet run --project src/Alive.Launcher
# or non-interactively:
dotnet run --project src/Alive.Launcher -- --frontend js --planner rules --urls http://localhost:5080
```

The launcher asks for the frontend (JavaScript now, Blazor later) and the copilot:

- `rules`: deterministic keyword planner, offline (for demos and tests);
- `claude`: Claude with structured output. Sign in with `ant auth login` or set `ANTHROPIC_API_KEY`.
  Model: `--model <id>` or `ALIVE_MODEL`, default `claude-opus-5-5`.

Open http://localhost:5080, pick a user, and try:

| User | Sentence | Result |
|---|---|---|
| Anna (HR) | pokaż osoby na urlopie wypoczynkowym i macierzyńskim | three people with the leave type |
| Piotr (IT manager) | the same | refused, with an explanation: the type is not visible to managers |
| Piotr | kto jest dziś nieobecny | his department, type shown as "nieobecność" |
| Marta (employee) | the same as Anna | only herself, with her own type |
| Ewa (sales) | moje szanse sprzedaży | only her deals |

Save a draft with **Zapisz w menu**; it appears under "Moje widoki" for that user only.
User views persist in `data/views.json` next to the executable.

## Test

```bash
dotnet test
```

42 scenarios: the same sentence for different roles, refusals with reasons, malicious specs,
validator bypass, row scope, masked values, ACL changes, normal operations (leave requests,
approvals, deal stages, customers) and the HTTP lifecycle of a view.

## Layout

```
src/Alive.Core       schema, ACL, spec, validator, engine (expression trees), secure data layer, view store, catalog slice
src/Alive.Crm        the micro-CRM: entities, seed, in-memory "DbContext", acl.json, built-in screens, commands, rule planner
src/Alive.Copilot    Claude planner (structured output)
src/Alive.Server     ASP.NET Core minimal API, static frontend hosting
src/Alive.Launcher   entry point: choose frontend and copilot
frontends/js         vanilla JavaScript frontend (no build, no CDN)
tests/Alive.Tests    xUnit scenarios
```
