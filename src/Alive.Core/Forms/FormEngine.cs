using System.Text.Json;
using System.Text.Json.Nodes;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Metadata;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Core.Forms;

/// <summary>A loaded aggregate: the form as the role may see it, its values and per-path field states.</summary>
public sealed record FormLoad(FormSpec Form, JsonObject Values, IReadOnlyDictionary<string, FieldState> States, DateOnly Today);

/// <summary>Server-side evaluation: values with computed fields recomputed, per-path UI states, errors.</summary>
public sealed record FormEvaluation(JsonObject Values, IReadOnlyDictionary<string, PathState> States, IReadOnlyList<FormError> Errors);

public sealed record PathState(bool Visible, bool Required, bool ReadOnly);

/// <summary>
/// Runs forms (N6 of docs/FORMS-PLAN.md). Loads the aggregate through the secure data layer (ViewEngine, so masking
/// and row scopes apply), re-evaluates every rule on the server, turns the submitted values into a write set (only
/// changed, editable, visible fields of rows that belong to the loaded aggregate) and writes it as one unit of work.
/// The client is never trusted: computed values are recomputed, read-only changes are refused, foreign ids refused.
/// </summary>
public sealed class FormEngine(SecureDataSource data, ViewEngine views, FormValidator validator, ICommandCatalog commands, TimeProvider clock)
{
    private readonly VersionSnapshots snapshots = new();

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
    private DataSchema Schema => data.Schema;

    // ---------- validation ----------

    /// <summary>The form as this role may use it; throws <see cref="FormRefusedException"/> with reasons when it may not.</summary>
    public FormValidationResult Check(FormSpec spec, UserContext ctx)
    {
        var result = validator.Validate(spec, ctx);
        if (!result.Ok) throw new FormRefusedException(result.Reasons);
        return result;
    }

    // ---------- load ----------

    public FormLoad Load(FormSpec spec, int? rowId, UserContext ctx)
    {
        var checkedForm = Check(spec, ctx);
        var form = checkedForm.Filtered;
        var values = Read(form, rowId, ctx);
        if (form.Mode == FormModes.Create || rowId is null) ApplyDefaults(form, values);
        Recompute(form, values);
        return new FormLoad(form, values, checkedForm.States, Today);
    }

    /// <summary>The current values of the aggregate, read under the user's ACL (masked values come masked).</summary>
    private JsonObject Read(FormSpec form, int? rowId, UserContext ctx)
    {
        var values = new JsonObject();
        var root = Schema.Get(form.Root.Entity);
        if (form.Mode == FormModes.Create || rowId is null)
        {
            if (form.Mode == FormModes.Edit) throw new FormValidationException([new("root", L(ctx, "brak wiersza do edycji", "no row to edit"))]);
            values["root"] = new JsonObject();
            foreach (var p in form.Parts) values[p.Name] = p.Kind == PartKinds.Many ? new JsonArray() : new JsonObject();
            return values;
        }

        var rootRows = Rows(root, FieldsOf(form, "root"), [Filter("id", rowId.Value)], ctx);
        if (rootRows.Count == 0) throw new NotFoundException($"{root.Name} #{rowId}");
        values["root"] = rootRows[0];

        foreach (var part in form.Parts)
        {
            var (entity, filter) = PartSource(root, part, rowId.Value, ctx);
            var rows = entity is null ? [] : Rows(entity, FieldsOf(form, part.Name, part.Pick?.Field), filter, ctx);
            if (part.Pick is { } pick)
                rows = rows.Where(r => r[pick.Field] is { } v && JsonNode.DeepEquals(v, JsonNode.Parse(pick.Value.GetRawText()))).ToList();
            if (part.Kind == PartKinds.Many) values[part.Name] = new JsonArray(rows.Select(r => (JsonNode)r).ToArray());
            else values[part.Name] = rows.FirstOrDefault() ?? new JsonObject();
        }
        return values;
    }

    /// <summary>The part's entity and the filter that selects its rows for the root row.</summary>
    private (EntityMeta? Entity, List<FilterSpec> Filter) PartSource(EntityMeta root, FormPart part, int rootId, UserContext ctx)
    {
        if (root.Child(part.Via) is { } child)
        {
            var target = Schema.Get(child.Target);
            // The child's relation back to the root, e.g. contacts.customer for customers.contacts (FK CustomerId).
            var back = target.Relations.FirstOrDefault(r => r.Target == root.Name && r.Navigation + "Id" == child.ForeignKey)
                ?? throw new InvalidOperationException($"{root.Name}.{child.Name}: no relation back from {target.Name}");
            return (target, [Filter($"{back.Name}.id", rootId)]);
        }
        if (root.Relation(part.Via) is { } rel)
        {
            var target = Schema.Get(rel.Target);
            // N:1: the related row's id is read through the relation.
            var idRows = Rows(root, [$"{rel.Name}.id"], [Filter("id", rootId)], ctx);
            return idRows.Count > 0 && idRows[0][$"{rel.Name}.id"] is { } id ? (target, [Filter("id", id.GetValue<int>())]) : (null, []);
        }
        return (null, []);
    }

    private List<JsonObject> Rows(EntityMeta entity, IReadOnlyList<string> fields, List<FilterSpec> filters, UserContext ctx)
    {
        var spec = new ViewSpec
        {
            Title = entity.Name, Component = "table", Entity = entity.Name,
            Columns = fields.Distinct().ToList(), Filters = filters, Sort = new SortSpec { Field = "id" },
            Limit = FormLimits.SubListRows,
        };
        var result = views.Execute(spec, ctx);
        var list = new List<JsonObject>();
        foreach (var row in result.Rows)
        {
            var o = new JsonObject();
            foreach (var (k, v) in row)
            {
                if (k == ViewEngine.KeyColumn) continue;
                o[k] = v is null ? null : JsonSerializer.SerializeToNode(v, v.GetType());
            }
            var id = Convert.ToInt32(row[ViewEngine.KeyColumn]);
            o[FormValueKeys.Id] = id;
            o["id"] = id;
            if (data.VersionOf(entity.Name, id, ctx) is { } version)
            {
                o[FormValueKeys.Version] = version;
                snapshots.Put(ctx.UserId, entity.Name, id, version, o);
            }
            list.Add(o);
        }
        return list;
    }

    private static FilterSpec Filter(string field, int id) => new() { Field = field, Op = "eq", Value = JsonSerializer.SerializeToElement(id) };

    private static List<string> FieldsOf(FormSpec form, string part, string? extra = null)
    {
        var fields = form.Sections.Where(s => s.Part == part).SelectMany(s => s.Fields).Select(f => f.Field).ToList();
        if (extra is not null) fields.Add(extra);
        return fields.Count == 0 ? ["id"] : fields;
    }

    // ---------- rules ----------

    private void ApplyDefaults(FormSpec form, JsonObject values)
    {
        foreach (var s in form.Sections)
            foreach (var f in s.Fields.Where(f => f.Default is not null))
            {
                if (s.Part != "root" && form.Parts.FirstOrDefault(p => p.Name == s.Part)?.Kind == PartKinds.Many) continue;
                var row = values[s.Part] as JsonObject;
                if (row is null || row[f.Field] is not null) continue;
                row[f.Field] = Eval(f.Default!.Value, values, null, 0) is { } v ? JsonSerializer.SerializeToNode(v) : null;
            }
    }

    /// <summary>Overwrites every computed field with the server's value (the client's value is ignored).</summary>
    private void Recompute(FormSpec form, JsonObject values)
    {
        // Computes may depend on each other in any order (the validator refuses loops), so repeat until nothing changes:
        // a computed field never keeps a value the client sent.
        var computes = form.Sections.SelectMany(s => s.Fields.Where(f => f.Compute is not null).Select(f => (s, f))).ToList();
        for (var pass = 0; pass <= computes.Count; pass++)
        {
            var changed = false;
            foreach (var (s, f) in computes)
                foreach (var (row, part, index) in RowsOf(form, values, s.Part))
                {
                    var next = Eval(f.Compute!.Value, values, part, index) is { } v ? JsonSerializer.SerializeToNode(v) : null;
                    if (JsonNode.DeepEquals(next, row[f.Field])) continue;
                    row[f.Field] = next;
                    changed = true;
                }
            if (!changed) return;
        }
    }

    private static IEnumerable<(JsonObject Row, string? ManyPart, int Index)> RowsOf(FormSpec form, JsonObject values, string part)
    {
        var many = part != "root" && form.Parts.FirstOrDefault(p => p.Name == part)?.Kind == PartKinds.Many;
        if (!many)
        {
            if (values[part] is JsonObject o) yield return (o, null, 0);
            yield break;
        }
        if (values[part] is not JsonArray arr) yield break;
        var i = 0;
        foreach (var node in arr.Take(FormLimits.SubListRows))
        {
            if (node is not JsonObject r) continue;
            if (BoolKey(r, FormValueKeys.Delete, part)) continue;
            yield return (r, part, i++);
        }
    }

    private object? Eval(JsonElement exprJson, JsonObject values, string? rowPart, int rowIndex)
    {
        var (expr, errors) = ExprParser.Parse(exprJson);
        if (expr is null || errors.Count > 0) return null;
        var fv = FormValues.FromPayload(JsonSerializer.SerializeToElement(values));
        return ExprEval.Evaluate(expr, fv, new ExprEnv(Today, rowPart, rowIndex));
    }

    private bool EvalBool(JsonElement? exprJson, JsonObject values, string? rowPart, int rowIndex, bool whenMissing) =>
        exprJson is not { } e ? whenMissing : Eval(e, values, rowPart, rowIndex) is true;

    /// <summary>Evaluates visibility, requirement, read-only state, validations and checks on the server.</summary>
    public FormEvaluation Evaluate(FormSpec spec, int? rowId, JsonObject submitted, UserContext ctx)
    {
        var checkedForm = Check(spec, ctx);
        var form = checkedForm.Filtered;
        var values = (JsonObject)submitted.DeepClone();
        Recompute(form, values);
        var (states, errors) = Rules(form, checkedForm.States, values, ctx);
        return new FormEvaluation(values, states, errors);
    }

    private (Dictionary<string, PathState> States, List<FormError> Errors) Rules(
        FormSpec form, IReadOnlyDictionary<string, FieldState> fieldStates, JsonObject values, UserContext ctx)
    {
        var states = new Dictionary<string, PathState>(StringComparer.Ordinal);
        var errors = new List<FormError>();
        foreach (var s in form.Sections)
        {
            var sectionVisible = EvalBool(s.VisibleWhen, values, null, 0, true) && StepVisible(form, s.Id, values);
            foreach (var (row, manyPart, index) in RowsOf(form, values, s.Part))
                foreach (var f in s.Fields)
                {
                    var path = manyPart is null ? $"{s.Part}.{f.Field}" : $"{s.Part}[{index}].{f.Field}";
                    var visible = sectionVisible && EvalBool(f.VisibleWhen, values, manyPart, index, true);
                    var required = visible && EvalBool(f.RequiredWhen, values, manyPart, index, false);
                    var fs = fieldStates.GetValueOrDefault($"{s.Part}.{f.Field}");
                    var readOnly = f.ReadOnly || f.Compute is not null || fs?.ReadOnly == true
                        || EvalBool(f.ReadOnlyWhen, values, manyPart, index, false);
                    states[path] = new PathState(visible, required, readOnly);
                    if (!visible) continue;
                    var value = row[f.Field];
                    var empty = value is null || (value is JsonValue jv && jv.TryGetValue<string>(out var str) && str.Length == 0);
                    if (required && empty) { errors.Add(new(path, L(ctx, "pole wymagane", "required field"))); continue; }
                    if (empty) continue;
                    foreach (var v in f.Validate)
                    {
                        var ok = v.Rule is { } rule
                            ? ExprRules.Matches(rule, ExprEval.FromJson(JsonSerializer.SerializeToElement(value)))
                            : EvalBool(v.Expr, values, manyPart, index, true);
                        if (!ok)
                        {
                            errors.Add(new(path, (ctx.English ? v.MessageEn : null) ?? v.Message
                                ?? (v.Rule is { } r ? ExprRules.Message(r, ctx) : L(ctx, "niepoprawna wartość", "invalid value"))));
                            break;
                        }
                    }
                }
        }
        foreach (var c in form.Checks)
            if (!EvalBool(c.Expr, values, null, 0, true))
                errors.Add(new("form", (ctx.English ? c.MessageEn : null) ?? c.Message));
        return (states, errors);
    }

    private bool StepVisible(FormSpec form, string sectionId, JsonObject values)
    {
        if (form.Steps is not { Count: > 0 } steps) return true;
        var step = steps.FirstOrDefault(st => st.Sections.Contains(sectionId));
        return step is null || EvalBool(step.VisibleWhen, values, null, 0, true);
    }

    // ---------- write ----------

    /// <summary>The diff the submit would make (nothing written).</summary>
    public FormDiff Preview(FormSpec spec, int? rowId, JsonObject submitted, UserContext ctx) =>
        data.Write(Plan(spec, rowId, submitted, ctx), ctx, dryRun: true).Diff;

    /// <summary>Validates on the server and writes the aggregate as one unit of work.</summary>
    public (WriteResult Result, int? RootId) Submit(FormSpec spec, int? rowId, JsonObject submitted, UserContext ctx)
    {
        var set = Plan(spec, rowId, submitted, ctx);
        var result = data.Write(set, ctx, form: spec.Title);   // N9 (B): the form's title goes to the audit
        var rootId = spec.Mode == FormModes.Create ? (result.CreatedIds.TryGetValue(0, out var id) ? id : null) : rowId;
        return (result, rootId);
    }

    /// <summary>
    /// Turns submitted values into a write set: re-evaluates every rule (422 on errors), refuses changes to read-only
    /// fields and ids that are not part of the loaded aggregate, drops invisible fields, keeps only changed values.
    /// </summary>
    private WriteSet Plan(FormSpec spec, int? rowId, JsonObject submitted, UserContext ctx)
    {
        var checkedForm = Check(spec, ctx);
        var form = checkedForm.Filtered;
        var create = form.Mode == FormModes.Create;
        var current = Read(form, create ? null : rowId, ctx);
        var values = (JsonObject)submitted.DeepClone();
        Recompute(form, values);
        var (states, errors) = Rules(form, checkedForm.States, values, ctx);
        var root = Schema.Get(form.Root.Entity);
        var changes = new List<RowChange>();

        // Fields of a part that the user may write: visible, not read-only (computed ones are written with the server value).
        // snapshot: what THIS user was shown for the row at the version they submit (held by the server since their load).
        Dictionary<string, JsonElement> Fields(string part, JsonObject row, JsonObject? old, string? manyPart, int index, bool isNew,
            Dictionary<string, JsonElement>? originals = null, JsonObject? snapshot = null)
        {
            var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var s in form.Sections.Where(s => s.Part == part))
                foreach (var f in s.Fields)
                {
                    var path = manyPart is null ? $"{part}.{f.Field}" : $"{part}[{index}].{f.Field}";
                    var st = states.GetValueOrDefault(path);
                    var value = row[f.Field];
                    // Field-level merge: changes are judged against the values the server showed this user at the version they
                    // loaded (never against a client's claim), and passed on as RowChange.Original so the unit of work can merge
                    // a stale version field by field. Without a snapshot the version check stays strict.
                    var loaded = isNew ? null : snapshot;
                    var before = loaded is not null && loaded.ContainsKey(f.Field) ? loaded[f.Field] : old?[f.Field];
                    var changed = !JsonNode.DeepEquals(value, before);
                    if (st is null || !st.Visible) continue;
                    // The field that picks the row (e.g. kind = billing, isPrimary) cannot be changed on an existing row.
                    var pickField = part != "root" && form.Parts.FirstOrDefault(p => p.Name == part)?.Pick?.Field == f.Field;
                    if (pickField && !isNew)
                    {
                        if (changed) errors.Add(new(path, L(ctx, "tego pola nie można zmienić", "this field cannot be changed")));
                        continue;
                    }
                    if (f.Compute is null && st.ReadOnly)
                    {
                        // A read-only field of a new row gets the form's default, evaluated here, whatever the client sent.
                        if (isNew && f.Default is { } d)
                        {
                            if (Eval(d, values, manyPart, index) is { } dv) result[f.Field] = JsonSerializer.SerializeToElement(dv);
                            continue;
                        }
                        if (changed && !(isNew && value is null))
                            errors.Add(new(path, L(ctx, "tego pola nie można zmienić", "this field cannot be changed")));
                        continue;
                    }
                    if (!isNew && !changed) continue;
                    if (isNew && value is null) continue;
                    if (value is JsonValue tv && tv.TryGetValue<string>(out var text) && text.Length > MaxText)
                    {
                        errors.Add(new(path, L(ctx, $"najwyżej {MaxText} znaków", $"at most {MaxText} characters")));
                        continue;
                    }
                    result[f.Field] = JsonSerializer.SerializeToElement(value);
                    if (loaded is not null && !isNew && originals is not null) originals[f.Field] = JsonSerializer.SerializeToElement(before);
                }
            return result;
        }

        JsonObject? Snapshot(string entity, int? id, int? version) =>
            id is { } i && version is { } v ? snapshots.Get(ctx.UserId, entity, i, v) : null;

        // Root.
        var rootRow = values["root"] as JsonObject ?? new JsonObject();
        var rootOld = current["root"] as JsonObject;
        if (create)
            changes.Add(new RowChange { Entity = root.Name, Fields = Fields("root", rootRow, null, null, 0, true) });
        else
        {
            var originals = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var rootVersion = IntKey(rootRow, FormValueKeys.Version, "root");
            var rootSnap = Snapshot(root.Name, rowId, rootVersion);
            var rootFields = Fields("root", rootRow, rootOld, null, 0, false, originals, rootSnap);
            changes.Add(new RowChange
            {
                Entity = root.Name, Id = rowId, Version = rootVersion,
                Fields = rootFields, Original = rootSnap is not null ? originals : null,
            });
        }

        // Parts.
        foreach (var part in form.Parts)
        {
            var entity = PartEntity(root, part);
            var child = root.Child(part.Via);
            var pickField = part.Pick?.Field;
            JsonObject? Loaded(int id) =>
                (current[part.Name] switch
                {
                    JsonArray a => a.OfType<JsonObject>(),
                    JsonObject o => [o],
                    _ => [],
                }).FirstOrDefault(r => r[FormValueKeys.Id] is JsonValue v && v.TryGetValue<int>(out var rid) && rid == id);

            // The shape must match the part: an object for "one", an array of objects for "many".
            var shapeOk = values[part.Name] switch
            {
                null => true,
                JsonArray a => part.Kind == PartKinds.Many && a.All(x => x is JsonObject) && a.Count <= FormLimits.SubListRows,
                JsonObject => part.Kind != PartKinds.Many,
                _ => false,
            };
            if (!shapeOk) { errors.Add(new(part.Name, L(ctx, "niepoprawny kształt danych", "invalid data shape"))); continue; }
            IEnumerable<(JsonObject Row, int Index)> submittedRows = values[part.Name] switch
            {
                JsonArray a => a.OfType<JsonObject>().Select((r, i) => (r, i)),
                JsonObject o => [(o, 0)],
                _ => [],
            };
            // A "one" part that already has its row (e.g. the billing address) is updated, never created a second time.
            var loadedOne = part.Kind != PartKinds.Many && current[part.Name] is JsonObject lo && lo[FormValueKeys.Id] is not null;
            var liveIndex = 0;
            foreach (var (row, _) in submittedRows)
            {
                var deleted = BoolKey(row, FormValueKeys.Delete, part.Name);
                var manyPart = part.Kind == PartKinds.Many ? part.Name : null;
                var index = deleted ? -1 : liveIndex++;
                if (IntKey(row, FormValueKeys.Id, part.Name) is { } id)
                {
                    var old = Loaded(id);
                    if (old is null)
                    {
                        errors.Add(new($"{part.Name}", L(ctx, "ten wiersz nie należy do formularza", "this row does not belong to the form")));
                        continue;
                    }
                    var version = IntKey(row, FormValueKeys.Version, part.Name);
                    if (deleted)
                    {
                        if (part.Kind != PartKinds.Many) { errors.Add(new(part.Name, L(ctx, "nie można usunąć", "cannot delete"))); continue; }
                        changes.Add(new RowChange { Entity = entity.Name, Id = id, Version = version, Delete = true });
                        continue;
                    }
                    var originals = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    var snap = Snapshot(entity.Name, id, version);
                    var fields = Fields(part.Name, row, old, manyPart, index, false, originals, snap);
                    if (fields.Count > 0)
                        changes.Add(new RowChange
                        {
                            Entity = entity.Name, Id = id, Version = version, Fields = fields,
                            Original = snap is not null ? originals : null,
                        });
                }
                else
                {
                    if (deleted) continue;
                    var fields = Fields(part.Name, row, null, manyPart, index, true);
                    if (fields.Count == 0) continue; // an untouched empty part: nothing to create
                    if (loadedOne)
                    {
                        errors.Add(new(part.Name, L(ctx, "ten wiersz już istnieje; odśwież formularz", "this row already exists; reload the form")));
                        continue;
                    }
                    if (child is null || !(part.Create || part.Kind == PartKinds.Many))
                    {
                        errors.Add(new(part.Name, L(ctx, "tu nie można dodać wiersza", "a row cannot be added here")));
                        continue;
                    }
                    if (pickField is not null && !fields.ContainsKey(pickField)) fields[pickField] = part.Pick!.Value;
                    changes.Add(new RowChange
                    {
                        Entity = entity.Name, Fields = fields, ParentKey = 0, ParentForeignKey = child.ForeignKey,
                    });
                }
            }
        }

        if (errors.Count > 0) throw new FormValidationException(errors);
        return new WriteSet(changes);
    }

    private EntityMeta PartEntity(EntityMeta root, FormPart part) =>
        Schema.Get(root.Child(part.Via)?.Target ?? root.Relation(part.Via)?.Target
            ?? throw new InvalidOperationException($"unknown part '{part.Via}'"));

    // ---------- commands ----------

    /// <summary>Row ids in the values come from the server's load: a client cannot point a command at another row.</summary>
    private void ServerIds(FormSpec form, JsonObject values, int? rowId, UserContext ctx)
    {
        var loaded = form.Mode == FormModes.Edit && rowId is not null ? Read(form, rowId, ctx) : null;
        foreach (var name in form.Parts.Select(p => p.Name).Prepend("root"))
        {
            switch (values[name])
            {
                case JsonObject row:
                    var id = (loaded?[name] as JsonObject)?[FormValueKeys.Id]?.DeepClone();
                    row["id"] = id; row[FormValueKeys.Id] = id?.DeepClone();
                    break;
                case JsonArray rows:
                    var ids = (loaded?[name] as JsonArray)?.OfType<JsonObject>()
                        .Select(r => r[FormValueKeys.Id]?.ToJsonString()).ToHashSet() ?? [];
                    foreach (var r in rows.OfType<JsonObject>())
                        if (r[FormValueKeys.Id]?.ToJsonString() is not { } rid || !ids.Contains(rid)) { r["id"] = null; r[FormValueKeys.Id] = null; }
                        else r["id"] = r[FormValueKeys.Id]!.DeepClone();
                    break;
            }
        }
    }

    /// <summary>Runs a command of the form with arguments evaluated from the values; returns paths to set.</summary>
    public async Task<(Dictionary<string, JsonElement?> Set, CommandResult Result)> RunCommand(
        FormSpec spec, string name, JsonObject submitted, int? rowId, int? rowIndex, UserContext ctx, CancellationToken ct,
        bool afterSave = false)
    {
        var checkedForm = Check(spec, ctx);
        var form = checkedForm.Filtered;
        var cmd = form.Commands.FirstOrDefault(c => c.Name == name)
            ?? throw new NotFoundException($"command {name}");
        // On-save commands (e.g. notifyOwner) run only after a successful submit, never on request.
        if (cmd.On == CommandTriggers.Save && !afterSave) throw new NotFoundException($"command {name}");
        var def = commands.Find(name) ?? throw new NotFoundException($"command {name}");
        if (!commands.For(ctx, data.Acl).Contains(def))
            throw new AccessDeniedException($"role '{ctx.Role}' may not run '{name}'");
        var values = (JsonObject)submitted.DeepClone();
        ServerIds(form, values, rowId, ctx);
        Recompute(form, values);
        var manyPart = cmd.Field?.Split('.')[0] is { } p && form.Parts.Any(x => x.Name == p && x.Kind == PartKinds.Many) ? p : null;
        var args = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var (arg, e) in cmd.Args)
            args[arg] = Eval(e, values, manyPart, rowIndex ?? 0) switch
            {
                null => null,
                string str when str.Length > MaxText => JsonSerializer.SerializeToElement(str[..MaxText]),
                var v => JsonSerializer.SerializeToElement(v),
            };
        var result = await def.RunAsync(args, ctx, ct);
        var set = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var (path, resultField) in cmd.Into)
            if (result.Set.TryGetValue(resultField, out var v))
                set[manyPart is not null && path.StartsWith(manyPart + ".") ? $"{manyPart}[{rowIndex ?? 0}]{path[manyPart.Length..]}" : path] = v;
        return (set, result);
    }

    /// <summary>Runs the form's on-save commands after a successful submit (e.g. notifyOwner). Failures become warnings.</summary>
    public async Task<IReadOnlyList<string>> AfterSave(FormSpec spec, int? rootId, UserContext ctx, CancellationToken ct)
    {
        var warnings = new List<string>();
        var form = Check(spec, ctx).Filtered;
        // On-save commands read the saved data as the server has it now, not the values the client sent.
        var saved = rootId is { } id ? Read(form with { Mode = FormModes.Edit }, id, ctx) : null;
        foreach (var cmd in form.Commands.Where(c => c.On == CommandTriggers.Save))
        {
            if (saved is null) break;
            try { warnings.AddRange((await RunCommand(spec, cmd.Name, saved, rootId, null, ctx, ct, afterSave: true)).Result.Warnings); }
            catch (Exception e) when (e is AccessDeniedException or NotFoundException or InvalidOperationException) { warnings.Add(e.Message); }
        }
        return warnings;
    }

    private static string L(UserContext ctx, string pl, string en) => Localizer.Pick(ctx, pl, en);

    /// <summary>A technical key (_id, _version) as an int; anything else is a 422, never a 500.</summary>
    private static int? IntKey(JsonObject row, string key, string path)
    {
        var node = row[key];
        if (node is null) return null;
        if (node is JsonValue v && v.TryGetValue<int>(out var i)) return i;
        if (node is JsonValue d && d.TryGetValue<double>(out var x) && x == Math.Floor(x) && x is >= int.MinValue and <= int.MaxValue) return (int)x;
        throw new FormValidationException([new($"{path}.{key}", "invalid " + key)]);
    }

    private static bool BoolKey(JsonObject row, string key, string path)
    {
        var node = row[key];
        if (node is null) return false;
        if (node is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        throw new FormValidationException([new($"{path}.{key}", "invalid " + key)]);
    }

    /// <summary>Longest text a form may write into one field.</summary>
    public const int MaxText = 1000;
}

/// <summary>The role may not use this form (403-like refusal with reasons, answered as 422 {reasons}).</summary>
public sealed class FormRefusedException(IReadOnlyList<string> reasons) : Exception(string.Join("; ", reasons))
{
    public IReadOnlyList<string> Reasons { get; } = reasons;
}

/// <summary>
/// What each user was shown of a row at a given version, kept by the server since the user's load (bounded, oldest
/// dropped). It is the base of the field-level merge: a stale submit is merged only against what the server itself
/// showed, so a client cannot claim it saw a value it never loaded. Fields loaded by several forms are united.
/// </summary>
internal sealed class VersionSnapshots(int capacity = 20_000)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(int User, string Entity, int Id, int Version), JsonObject> _rows = [];
    private readonly Queue<(int, string, int, int)> _order = new();

    public void Put(int user, string entity, int id, int version, JsonObject row)
    {
        var key = (user, entity, id, version);
        lock (_lock)
        {
            if (!_rows.TryGetValue(key, out var snap))
            {
                snap = new JsonObject();
                _rows[key] = snap;
                _order.Enqueue(key);
                while (_order.Count > capacity && _order.TryDequeue(out var old)) _rows.Remove(old);
            }
            foreach (var (field, value) in row)
                if (!field.StartsWith('_')) snap[field] = value?.DeepClone();
        }
    }

    public JsonObject? Get(int user, string entity, int id, int version)
    {
        lock (_lock) return _rows.TryGetValue((user, entity, id, version), out var s) ? (JsonObject)s.DeepClone() : null;
    }
}
