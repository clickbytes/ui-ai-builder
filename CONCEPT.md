# Concept: live views in a running application

## Question

Can a user of a running business application create, at runtime and with an AI copilot, a
view that nobody programmed (for example "people on annual and maternity leave"), save it on
their own account, and use it like any built-in screen, **without a ticket, a developer or a
deployment**? And is the user's ACL a sufficient boundary for that?

## Hypothesis

Yes, if the copilot never produces code or queries. It produces a **spec** (JSON data) limited
to what the user's role may read, and that spec passes two independent checks: a validator
that explains refusals, and a data layer that enforces the ACL whatever reaches it.

## Model

```
sentence ─► copilot (untrusted) ─► spec (JSON) ─► validator ─► engine ─► secure data layer ─► adapter ─► data
               ▲                                  (schema +     (expression   (row scope,          (in-memory
               │                                   ACL, Polish   trees, no     column masking,      "DbContext",
         catalog slice of the role                 reasons)      strings)      write checks)        later EF Core)
                                                                    │
                                                    view store: draft → saved (per user) → export to PR → built-in screen
```

- **Schema** (`DataSchema`): entities, fields with types, relations, owner and department paths, periods.
- **ACL** (`acl.json`, data): per role and entity a row scope for read, create and update
  (`None`, `Self`, `Department`, `All`) and a rule per column (`Visible`, `Masked`, `Hidden`).
  `Masked` replaces the value with a mask value except on the user's own rows.
- **Catalog slice** (`CatalogView`): the part of the schema one user may compose from. The copilot
  sees only this, also as the JSON Schema of its structured output, so it does not learn the names
  of columns the role cannot read.
- **Spec** (`ViewSpec`): entity, columns, filters, group-by, sort, limit, date-range parameters,
  component (`table` or `summary`). Unknown properties are rejected.
- **Built-in screens are specs too.** The normal application and the user's live views run
  through the same engine; a live view that proves useful is exported as C# and added by a PR.

## Three layers of defence

| Layer | Blocks | Tests |
|---|---|---|
| Spec format | unknown properties, components, entities, fields, operators, enum values, limits | `SecurityScenarios.Specs_outside_the_catalog_are_rejected` |
| Validator | entities and columns outside the ACL; filters, grouping and sorting on masked fields, **with an explanation** | `LiveViewScenarios`, `HttpScenarios.Refusal_explains...` |
| Secure data layer | rows outside the scope, hidden columns, masked values, writes outside the scope, even when the validator is bypassed | `SecurityScenarios.Bypassing_the_validator_*`, `OperationScenarios` |

## Decisions

1. **No SQL for now.** An adapter (`IDataSource`) serves seeded lists like a DbContext. The engine
   builds `IQueryable` expression trees, so an EF Core adapter can later run the same trees as SQL.
   Without a database the secure data layer plays the role of security-barrier views, and it is
   the only path to data.
2. **Masked fields need a validator rule.** Masking in the data layer protects values but not
   meaning: a filter on a masked type silently returns nothing, which reads as "nobody is on leave".
   The validator refuses such filters and offers a view without the distinction. (Carried over
   from the TypeScript prototype, where this was found by a failing test.)
3. **Views are private to their owner.** Another user's view id answers 404, even for an admin.
4. **Screens have a minimum scope.** A screen is offered only when the role's read scope reaches
   its `MinScope`, e.g. the payroll list needs `All`; a manager who sees only their own payslips does
   not get it, though a live view of their own payslips is allowed.
5. **The copilot uses structured output** (`output_config.format` with a JSON Schema built from the
   catalog slice), not forced tool use, which current models reject. The plan is flat (filter values
   as JSON text) and converted to a spec; the conversion checks nothing, the validator does.
6. **The default copilot is the local `opencode` CLI, with remotely hosted models** with free models tried in order (user's decision,
   2026-12-16). The Claude API planner stays as an option (`claude-opus-5-5`, low effort, refusal fallback on).
   Both share one prompt (`PlanPrompt`) and one plan format.
7. **A planner may refuse, and its refusal is an answer**, not a failure: the plan's `refusal` field becomes a
   422 with the model's explanation, like a validator refusal. Only an unreachable or unparseable model is a 502.
8. **User-bound tokens** in specs: `$me` (employee id) and `$myDepartment` (department id), so "my views" and
   "my department" need no ids from the user and stay correct for whoever runs the view.

## Findings so far

- The same sentence gives three different views (HR, manager, employee) from the same spec;
  only the ACL differs.
- A manager asking for "annual and maternity leave" gets a refusal that explains why and what is
  possible, not an empty list.
- Bypassing the validator gains nothing: hidden columns throw, rows outside the scope never appear,
  masked values stay masked, filters on them find nothing.

## Open problems

- **Inference through other columns.** A manager cannot see the absence type but sees `from`, `to`
  and `days`; a 140-day absence is almost surely maternity or parental leave. Possible rules: mark
  sets of fields that are sensitive together, coarsen dates for some roles, or show only "absent
  until X". This is a policy question for HR, not only a code question.
- **Authentication is simulated** (`X-User` header). A real deployment needs real sign-in and the
  user context must come only from it.
- **The copilot is not yet measured.** First live runs through opencode (`deepseek-v4.1-flash-free`,
  3–8 s per answer): HR leave view correct; the manager's masked-type request refused by the model itself with
  an explanation and an offer; "my department today" correct with `$myDepartment`; a sales summary over 40k
  by stage correct; an employee asking for everyone's payslips got only her own (row scope). Five sentences
  are not a measurement; a test set is the next step. The Claude API planner has not been run here.
- **ACL changes do not migrate views.** A saved view is re-validated on every run and refused if the
  ACL no longer allows it; nothing rewrites it.
- **Write views.** Live views are read-only; actions come only from built-in screens.

## Next steps

1. Run the Claude planner and build a test set of sentences with expected specs per role
   (e.g. 100–200) to measure: valid spec rate, correct entity and filters, refusal quality.
2. Field-set sensitivity in the ACL (the inference problem).
3. Blazor frontend as the second choice in the launcher.
4. EF Core adapter over a real database with the same tests.
5. Sharing a view with a role or team, with the receiver's ACL applied.
