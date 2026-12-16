using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Alive.Core.Access;
using Alive.Core.Planning;

namespace Alive.Copilot;

/// <summary>
/// The copilot: asks Claude for a view plan constrained by structured output to a JSON Schema
/// built from the user's catalog slice, then converts the plan into a spec. The model never
/// sees columns the role cannot read, never writes queries or code, and its output still goes
/// through the validator and the secure data layer.
/// </summary>
public sealed class ClaudePlanner(AnthropicClient client, string model = ClaudePlanner.DefaultModel) : IViewPlanner
{
    public const string DefaultModel = "claude-opus-5-5";

    public string Name => $"claude:{model}";

    public async Task<JsonElement> PlanAsync(string intent, UserContext ctx, CatalogView catalog, CancellationToken ct = default)
    {
        var schema = catalog.JsonSchema();
        var request = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 4096,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Low,
                Format = new BetaJsonOutputFormat
                {
                    Schema = schema.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
                },
            },
            System = SystemPrompt(ctx, catalog),
            Messages = [new BetaUserMessageParam { Content = intent }],
        };

        BetaMessage response;
        try
        {
            response = await client.Beta.Messages.Create(request, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new PlannerException($"copilot niedostępny: {e.Message}", e);
        }

        if (response.StopReason == "refusal")
            throw new PlannerException("copilot odmówił złożenia widoku");
        var text = string.Concat(response.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        if (string.IsNullOrWhiteSpace(text)) throw new PlannerException("copilot nie zwrócił planu");

        JsonObject plan;
        try { plan = JsonNode.Parse(text)?.AsObject() ?? throw new PlannerException("pusty plan"); }
        catch (JsonException e) { throw new PlannerException("copilot zwrócił niepoprawny JSON", e); }
        return PlanToSpec(plan);
    }

    /// <summary>
    /// Converts the flat structured-output plan into a spec. Structured output keeps the
    /// plan's shape simple (filter values travel as JSON text); this step does not check
    /// anything: that is the validator's job.
    /// </summary>
    public static JsonElement PlanToSpec(JsonObject plan)
    {
        if (plan["refusal"] is JsonValue r && r.TryGetValue<string>(out var refusal) && !string.IsNullOrWhiteSpace(refusal))
            throw new PlannerException(refusal);

        var filters = new JsonArray();
        var usesRange = false;
        foreach (var f in plan["filters"]?.AsArray() ?? [])
        {
            if (f is null) continue;
            JsonNode? value;
            try { value = JsonNode.Parse(f["valueJson"]?.GetValue<string>() ?? "null"); }
            catch (JsonException) { value = f["valueJson"]?.GetValue<string>(); }
            if (value is JsonObject o && o["param"] is not null) usesRange = true;
            filters.Add(new JsonObject { ["field"] = f["field"]?.DeepClone(), ["op"] = f["op"]?.DeepClone(), ["value"] = value });
        }

        var spec = new JsonObject
        {
            ["title"] = plan["title"]?.DeepClone(),
            ["component"] = plan["component"]?.DeepClone(),
            ["entity"] = plan["entity"]?.DeepClone(),
            ["columns"] = plan["columns"]?.DeepClone(),
            ["filters"] = filters,
            ["limit"] = plan["limit"]?.DeepClone() ?? 100,
        };
        if (plan["groupBy"] is JsonValue g && g.TryGetValue<string>(out var group)) spec["groupBy"] = group;
        if (plan["sortField"] is JsonValue s && s.TryGetValue<string>(out var sort))
            spec["sort"] = new JsonObject { ["field"] = sort, ["direction"] = plan["sortDirection"]?.DeepClone() ?? "asc" };
        if (usesRange)
        {
            var def = plan["dateRangeDefault"] is JsonValue d && d.TryGetValue<string>(out var dv) ? dv : "today";
            spec["parameters"] = new JsonObject { ["range"] = new JsonObject { ["type"] = "dateRange", ["label"] = "Okres", ["default"] = def } };
        }
        return JsonSerializer.SerializeToElement(spec);
    }

    private static string SystemPrompt(UserContext ctx, CatalogView catalog) => $$"""
        You compose read-only views for a running micro-CRM application, only from the catalog below.
        You never write SQL or code; you return a view plan as JSON matching the given schema.
        The user has the role '{{catalog.RoleLabel}}'. The catalog already contains only what this role may read;
        if the request needs anything else, set "refusal" to a short explanation in Polish and still fill the other fields.
        Masked fields may be shown as columns but never used in filters, groupBy or sorting; if the user asks to filter by one,
        set "refusal" explaining that the field is not visible for their role and offer a view without that distinction.

        Spec rules:
        - component "table" lists rows; "summary" counts rows per value of groupBy (a text or enum field).
        - field paths use dots for relations, e.g. employee.fullName or employee.department.name.
        - filter ops: text eq/contains/in, enum eq/in (values from the catalog), number eq/gt/gte/lt/lte,
          date eq/gte/lte, bool eq; "period" with op "overlaps" for entities with a period.
        - date values: "YYYY-MM-DD", "$today", "$monthStart", "$monthEnd" or {"param":"range"};
          "$me" is the current user's employee id (e.g. employee.id eq "$me" for "my" views).
        - "who is absent today / this month" means a period overlaps filter with {"param":"range"} and dateRangeDefault today / thisMonth.
        - limit at most 500. Title in Polish, short.

        Catalog:
        {{catalog.Describe()}}
        """;
}
