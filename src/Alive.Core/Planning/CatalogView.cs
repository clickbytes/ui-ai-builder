using System.Text;
using System.Text.Json.Nodes;
using Alive.Core.Access;
using Alive.Core.Metadata;
using Alive.Core.Specs;

namespace Alive.Core.Planning;

public sealed record CatalogField(
    string Path, string Label, string Type, IReadOnlyList<EnumValue>? Values, bool Masked, string? Sensitivity);

public sealed record CatalogEntity(
    string Name, string Label, string Description, bool HasPeriod, IReadOnlyList<CatalogField> Fields);

/// <summary>
/// The slice of the data model one user may compose views from: readable entities, their
/// non-hidden fields (own and one relation deep) and which of them are masked. The copilot
/// sees only this, so it does not even learn the names of columns the role cannot read.
/// </summary>
public sealed record CatalogView(string Role, string RoleLabel, IReadOnlyList<CatalogEntity> Entities)
{
    /// <summary>Labels, enum labels, sensitivity notes and descriptions in the user's language (see <see cref="Localizer"/>).</summary>
    public static CatalogView For(DataSchema schema, AccessPolicy acl, UserContext ctx)
    {
        string T(string polish) => schema.Text.L(polish, ctx);
        var entities = new List<CatalogEntity>();
        foreach (var e in schema.Entities.OrderBy(e => e.Name))
        {
            if (!acl.CanRead(ctx.Role, e.Name)) continue;
            var fields = new List<CatalogField>();
            void AddField(string path)
            {
                var r = schema.Resolve(e, path)!;
                var rule = acl.Column(ctx.Role, r);
                if (rule == ColumnRule.Hidden) return;
                var label = r.Hops.Count == 0 ? T(r.Field.Label) : $"{T(r.Hops[^1].Relation.Label)}: {T(r.Field.Label)}";
                var values = r.Field.Values?.Select(v => new EnumValue(v.Value, T(v.Label))).ToList();
                fields.Add(new CatalogField(path, label, r.Field.Type.ToString().ToLowerInvariant(),
                    values, rule == ColumnRule.Masked, r.Field.Sensitivity is null ? null : T(r.Field.Sensitivity)));
            }
            // Own fields and fields up to two relations away (absence -> employee -> department).
            void Walk(EntityMeta entity, string prefix, int depth)
            {
                foreach (var f in entity.Fields) AddField(prefix + f.Name);
                if (depth == 2) return;
                foreach (var rel in entity.Relations)
                    if (schema.Find(rel.Target) is { } target && acl.CanRead(ctx.Role, target.Name))
                        Walk(target, $"{prefix}{rel.Name}.", depth + 1);
            }
            Walk(e, "", 0);
            entities.Add(new CatalogEntity(e.Name, T(e.Label), T(e.Description), e.Period is not null, fields));
        }
        return new CatalogView(ctx.Role, T(acl.Role(ctx.Role)?.Label ?? ctx.Role), entities);
    }

    /// <summary>Plain-text description of the catalog for an LLM prompt.</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        foreach (var e in Entities)
        {
            sb.AppendLine($"- {e.Name} ({e.Label}): {e.Description}{(e.HasPeriod ? " Has a from-to period: filter {\"field\":\"period\",\"op\":\"overlaps\",\"value\":{\"param\":\"range\"}}." : "")}");
            foreach (var f in e.Fields)
            {
                var values = f.Values is { Count: > 0 } ? " values: " + string.Join(", ", f.Values.Select(v => $"{v.Value}={v.Label}")) : "";
                var masked = f.Masked ? " MASKED for this role: may be shown but never filtered, grouped or sorted by" : "";
                sb.AppendLine($"    {f.Path} [{f.Type}] {f.Label}{values}{masked}");
            }
        }
        return sb.ToString();
    }

    /// <summary>JSON Schema of a spec restricted to this catalog, for structured output.</summary>
    public JsonObject JsonSchema()
    {
        var entityNames = new JsonArray(Entities.Select(e => (JsonNode)e.Name).ToArray());
        var fieldNames = new JsonArray(Entities.SelectMany(e => e.Fields.Select(f => f.Path))
            .Append("period").Distinct().Order().Select(p => (JsonNode)p).ToArray());

        JsonObject Str() => new() { ["type"] = "string" };
        JsonObject Enum(params string[] values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };

        var filter = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["field"] = new JsonObject { ["type"] = "string", ["enum"] = fieldNames.DeepClone() },
                ["op"] = Enum("eq", "in", "contains", "gt", "gte", "lt", "lte", "overlaps"),
                ["valueJson"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The filter value as JSON text: \"x\", [\"a\",\"b\"], 5, true, \"2026-01-31\", \"$today\", {\"param\":\"range\"} or {\"from\":..,\"to\":..}",
                },
            },
            ["required"] = new JsonArray("field", "op", "valueJson"),
            ["additionalProperties"] = false,
        };

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = Str(),
                ["component"] = Enum(SpecValidator.Components),
                ["entity"] = new JsonObject { ["type"] = "string", ["enum"] = entityNames },
                ["columns"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = fieldNames.DeepClone() } },
                ["filters"] = new JsonObject { ["type"] = "array", ["items"] = filter },
                ["groupBy"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                ["sortField"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                ["sortDirection"] = Enum("asc", "desc"),
                ["limit"] = new JsonObject { ["type"] = "integer" },
                ["dateRangeDefault"] = new JsonObject
                {
                    ["type"] = new JsonArray("string", "null"),
                    ["description"] = "If a filter uses {\"param\":\"range\"}: today, thisMonth or last30Days.",
                },
                ["refusal"] = new JsonObject
                {
                    ["type"] = new JsonArray("string", "null"),
                    ["description"] = "If the request cannot be built from this catalog, a short explanation in Polish; otherwise null.",
                },
            },
            ["required"] = new JsonArray("title", "component", "entity", "columns", "filters", "groupBy", "sortField", "sortDirection", "limit", "dateRangeDefault", "refusal"),
            ["additionalProperties"] = false,
        };
    }
}
