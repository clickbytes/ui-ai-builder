using System.Collections.Concurrent;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Core.Metadata;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Tiles;
using Alive.Crm.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Alive.Server;

/// <summary>
/// Lookups, record cards and quick-create forms (docs/DIALOGS-PLAN.md, D1 and D4). Everything is generic: it is read
/// from the data model (display fields, relations, lookup fields) and goes through the ViewEngine, so row scopes,
/// hidden and masked columns apply as on any screen. Nothing here writes: quick-create forms are ordinary forms,
/// submitted through /api/forms/{id}/submit with the usual server-side rules.
/// </summary>
internal static class RecordsApi
{
    private const int RelatedRows = 10, LookupMax = 50;

    public static void Map(RouteGroupBuilder api, CrmApp crm, QuickForms quick, Func<HttpContext, UserContext> user)
    {
        var schema = crm.Data.Schema;

        EntityMeta Readable(string name, UserContext ctx)
        {
            var e = schema.Find(name) ?? throw new NotFoundException($"entity {name}");
            if (!crm.Acl.CanRead(ctx.Role, e.Name)) throw new AccessDeniedException($"role '{ctx.Role}' may not read '{e.Name}'");
            return e;
        }

        bool Visible(EntityMeta e, string path, UserContext ctx) =>
            schema.Resolve(e, path) is { } r && crm.Acl.Column(ctx.Role, r) != ColumnRule.Hidden;

        List<Dictionary<string, object?>> Rows(EntityMeta e, IEnumerable<string> columns, List<FilterSpec> filters, UserContext ctx, int limit = LookupMax)
        {
            var cols = columns.Where(c => Visible(e, c, ctx)).Distinct().ToList();
            if (cols.Count == 0) cols.Add("id");
            var spec = new ViewSpec
            {
                Title = e.Name, Component = "table", Entity = e.Name, Columns = cols, Filters = filters,
                Sort = new SortSpec { Field = "id" }, Limit = Math.Clamp(limit, 1, SpecValidator.MaxLimit),
            };
            return crm.Engine.Execute(spec, ctx).Rows.ToList();
        }

        static FilterSpec Eq(string field, object value) => new() { Field = field, Op = "eq", Value = JsonSerializer.SerializeToElement(value) };
        static int IdOf(Dictionary<string, object?> row) => Convert.ToInt32(row[ViewEngine.KeyColumn]);

        // An enum value as its label in the user's language; anything else as it comes (masked values come masked).
        object? Shown(EntityMeta owner, string path, object? value, UserContext ctx) =>
            value is string s && schema.Resolve(owner, path) is { Field: { Type: FieldType.Enum } f }
                ? f.Values?.FirstOrDefault(v => v.Value == s) is { } ev ? schema.Text.L(ev.Label, ctx) : s
                : value;

        string Label(EntityMeta e, UserContext ctx) => schema.Text.L(e.Label, ctx);

        // ---------- D1: lookup ----------

        api.MapGet("/lookup/{entity}", (string entity, string? q, string? ids, int? limit, HttpContext http) =>
        {
            var ctx = user(http);
            var e = Readable(entity, ctx);
            var display = e.DisplayField;
            var columns = new List<string> { display };
            if (e.Detail is { } d) columns.Add(d);
            List<Dictionary<string, object?>> rows;
            if (!string.IsNullOrWhiteSpace(ids))
            {
                rows = [];
                foreach (var part in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(20))
                    if (int.TryParse(part, out var id)) rows.AddRange(Rows(e, columns, [Eq("id", id)], ctx, 1));
            }
            else
            {
                var filters = new List<FilterSpec>();
                var text = q?.Trim() ?? "";
                if (text.Length > 100) text = text[..100];
                if (text.Length > 0 && e.Field(display) is { IsTextual: true })
                    filters.Add(new FilterSpec { Field = display, Op = "contains", Value = JsonSerializer.SerializeToElement(text) });
                rows = Rows(e, columns, filters, ctx, Math.Clamp(limit ?? 20, 1, LookupMax));
            }
            return new
            {
                entity = e.Name, label = Label(e, ctx),
                items = rows.Select(r => new
                {
                    id = IdOf(r),
                    label = Shown(e, display, r.GetValueOrDefault(display), ctx)?.ToString() ?? $"#{IdOf(r)}",
                    detail = e.Detail is { } dd ? Shown(e, dd, r.GetValueOrDefault(dd), ctx)?.ToString() : null,
                }),
            };
        });

        // ---------- D4: record card ----------

        // The relations into this entity the role may read: (related entity, its relation to us, its lookup back).
        IEnumerable<(EntityMeta Entity, RelationMeta Relation, FieldMeta? Back)> Incoming(EntityMeta e, UserContext ctx) =>
            from t in schema.Entities
            where crm.Acl.CanRead(ctx.Role, t.Name)
            from r in t.Relations
            where r.Target == e.Name
            select (t, r, t.Fields.FirstOrDefault(f => f.Lookup == e.Name && f.Property == r.Navigation + "Id"));

        bool CanAdd(EntityMeta t, FieldMeta? back, UserContext ctx) =>
            back is not null && crm.Acl.Scope(ctx.Role, t.Name, Operation.Create) != RowScope.None;

        api.MapGet("/records/{entity}/{id:int}", (string entity, int id, HttpContext http) =>
        {
            var ctx = user(http);
            var e = Readable(entity, ctx);
            var fields = e.Fields.Where(f => f.Name != "id" && f.Lookup is null && Visible(e, f.Name, ctx)).ToList();
            var parents = e.Relations.Where(r => schema.Find(r.Target) is { } t && crm.Acl.CanRead(ctx.Role, t.Name)).ToList();
            var columns = fields.Select(f => f.Name)
                .Concat(parents.SelectMany(r => new[] { $"{r.Name}.id", $"{r.Name}.{schema.Get(r.Target).DisplayField}" }))
                .Append(e.DisplayField);
            var row = Rows(e, columns, [Eq("id", id)], ctx, 1).FirstOrDefault() ?? throw new NotFoundException($"{e.Name} #{id}");

            var related = new List<object>();
            foreach (var (t, r, back) in Incoming(e, ctx))
            {
                var cols = t.Fields.Where(f => f.Name != "id" && f.Lookup is null && !f.Internal && Visible(t, f.Name, ctx))
                    .OrderBy(f => f.Name == t.DisplayField ? 0 : 1).Take(4).ToList();
                var rows = Rows(t, cols.Select(f => f.Name), [Eq($"{r.Name}.id", id)], ctx, SpecValidator.MaxLimit);
                var twoWays = t.Relations.Count(x => x.Target == e.Name) > 1;
                related.Add(new
                {
                    name = $"{t.Name}.{r.Name}",
                    label = twoWays ? $"{Label(t, ctx)} ({schema.Text.L(r.Label, ctx)})" : Label(t, ctx),
                    entity = t.Name,
                    columns = cols.Select(f => new { name = f.Name, label = schema.Text.L(f.Label, ctx) }),
                    rows = rows.Take(RelatedRows).Select(x => new
                    {
                        id = IdOf(x),
                        values = cols.ToDictionary(f => f.Name, f => Shown(t, f.Name, x.GetValueOrDefault(f.Name), ctx)),
                    }),
                    total = rows.Count,
                    canAdd = CanAdd(t, back, ctx),
                });
            }

            return new
            {
                entity = e.Name, entityLabel = Label(e, ctx), id,
                title = Shown(e, e.DisplayField, row.GetValueOrDefault(e.DisplayField), ctx)?.ToString() ?? $"#{id}",
                fields = fields.Select(f => new { name = f.Name, label = schema.Text.L(f.Label, ctx), value = Shown(e, f.Name, row.GetValueOrDefault(f.Name), ctx) }),
                parents = parents.Where(r => row.GetValueOrDefault($"{r.Name}.id") is not null).Select(r => new
                {
                    relation = r.Name, label = schema.Text.L(r.Label, ctx), entity = r.Target,
                    id = Convert.ToInt32(row[$"{r.Name}.id"]),
                    title = row.GetValueOrDefault($"{r.Name}.{schema.Get(r.Target).DisplayField}")?.ToString(),
                }),
                related,
            };
        });

        // A quick-create form for one related entity, its lookup back fixed to this record (the server evaluates the
        // read-only default, whatever the client sends; the unit of work re-checks the row and the role's scope).
        api.MapPost("/records/{entity}/{id:int}/related/{name}/form", (string entity, int id, string name, HttpContext http) =>
        {
            var ctx = user(http);
            var e = Readable(entity, ctx);
            var (t, r, back) = Incoming(e, ctx).FirstOrDefault(x => $"{x.Entity.Name}.{x.Relation.Name}" == name);
            if (t is null) throw new NotFoundException($"related {name}");
            if (!CanAdd(t, back, ctx))
                throw new BusinessRuleException(TilesApi.Pick(ctx, $"tu nie można dodać: {Label(t, ctx)}", $"you cannot add {Label(t, ctx)} here"));
            // The record must be visible to the user (and the form then shows its name in the lookup).
            if (Rows(e, ["id"], [Eq("id", id)], ctx, 1).Count == 0) throw new NotFoundException($"{e.Name} #{id}");
            var spec = QuickForms.Create(schema, t, back!, id);
            var form = quick.For(ctx, $"{t.Name}.{r.Name}#{id}", spec);
            crm.Forms.Check(form.Spec, ctx);  // refused for this role: 422 with the reasons
            return new { formId = form.Id };
        });
    }
}

/// <summary>
/// Forms generated by the server (quick-create from a record card): kept in memory per user, never listed, always
/// "saved" so they can be submitted. Ids live above <see cref="FirstId"/>, apart from the stored forms.
/// </summary>
internal sealed class QuickForms
{
    public const int FirstId = 1_000_000;
    private const int PerUser = 200;
    private readonly ConcurrentDictionary<int, SavedForm> _forms = new();
    private readonly ConcurrentDictionary<(int User, string Key), int> _keys = new();
    private int _next = FirstId;

    public SavedForm? Find(int id, UserContext ctx) =>
        _forms.TryGetValue(id, out var f) && f.OwnerUserId == ctx.UserId ? f : null;

    public SavedForm For(UserContext ctx, string key, FormSpec spec)
    {
        if (_keys.TryGetValue((ctx.UserId, key), out var known) && _forms.TryGetValue(known, out var existing))
        {
            var fresh = existing with { Spec = spec };
            _forms[known] = fresh;
            return fresh;
        }
        if (_keys.Count(k => k.Key.User == ctx.UserId) >= PerUser)
            foreach (var old in _keys.Where(k => k.Key.User == ctx.UserId).OrderBy(k => k.Value).Take(PerUser / 2).ToList())
            {
                _keys.TryRemove(old.Key, out _);
                _forms.TryRemove(old.Value, out _);
            }
        var id = Interlocked.Increment(ref _next);
        var form = new SavedForm(id, ctx.UserId, spec, TileState.Saved, DateTimeOffset.UtcNow, 0);
        _forms[id] = form;
        _keys[(ctx.UserId, key)] = id;
        return form;
    }

    /// <summary>
    /// Create form for <paramref name="t"/>: the lookup back to the parent read-only with the parent's id as default,
    /// then the other fields (internal ones left out, computed ones from <see cref="FieldMeta.Compute"/>). The naming
    /// field, enums and the period's dates are required, so a new row never lacks them.
    /// </summary>
    private static readonly UserContext English = new(0, "", "", "", 0, 0, "en");

    public static FormSpec Create(DataSchema schema, EntityMeta t, FieldMeta back, int parentId)
    {
        static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
        var yes = Json("""{"lit":true}""");
        var fields = new List<FormField>
        {
            new() { Field = back.Name, ReadOnly = true, Default = Json($$"""{"lit":{{parentId}}}""") },
        };
        foreach (var f in t.Fields)
        {
            if (f.Name == "id" || f == back || f.Internal || f.Property == t.KeyProperty || f.Property == t.VersionProperty) continue;
            fields.Add(new FormField
            {
                Field = f.Name,
                Compute = f.Compute is { } c ? Json(c) : null,
                RequiredWhen = f.Compute is null && (f.Name == t.DisplayField || f.Type == FieldType.Enum
                    || (t.Period is { } period && (f.Name == period.From || f.Name == period.To))) ? yes : null,
            });
        }
        var label = t.Label;
        return new FormSpec
        {
            Title = $"Nowy: {label}"[..Math.Min(80, $"Nowy: {label}".Length)],
            TitleEn = $"New: {schema.Text.L(label, English)}",
            Icon = "edit",
            Mode = FormModes.Create,
            Root = new FormRoot { Entity = t.Name },
            Sections = [new FormSection { Id = "main", Columns = fields.Count > 4 ? 2 : 1, Fields = fields }],
        };
    }
}
