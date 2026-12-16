using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Alive.Core.Access;
using Alive.Core.Forms;
using Alive.Core.Planning;

namespace Alive.Copilot;

/// <summary>
/// The copilot: asks Claude for a view plan constrained by structured output to a JSON Schema
/// built from the user's catalog slice, then converts the plan into a spec. The model never
/// sees columns the role cannot read, never writes queries or code, and its output still goes
/// through the validator and the secure data layer.
/// </summary>
public sealed class ClaudePlanner(AnthropicClient client, string model = ClaudePlanner.DefaultModel)
    : IViewPlanner, ITilePlanner, IAnchorPlanner, IFormPlanner, IFormFieldFiller
{
    public const string DefaultModel = "claude-opus-5-5";

    public string Name => $"claude:{model}";

    public Task<JsonElement> PlanAsync(string intent, UserContext ctx, CatalogView catalog, CancellationToken ct = default) =>
        AskAsync(intent, PlanPrompt.System(catalog, ctx.English), catalog.JsonSchema(), PlanToSpec, ct);

    public Task<JsonElement> PlanTileAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, CancellationToken ct = default) =>
        AskAsync(intent, TilePlan.System(catalog, actions, ctx.English), TilePlan.Schema(catalog, actions), TilePlan.ToTile, ct);

    public Task<JsonElement> PlanAnchorAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, AnchorPlanContext place, CancellationToken ct = default) =>
        AskAsync(intent, AnchorPlan.System(catalog, actions, place, ctx.English), AnchorPlan.Schema(catalog, actions),
            plan => AnchorPlan.ToAnchoredTile(plan, place), ct);

    public Task<JsonElement> PlanFormAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<CommandInfo> commands, FormPlanContext place, CancellationToken ct = default) =>
        AskAsync(intent, FormPlan.System(catalog, commands, place, ctx.English), FormPlan.Schema(catalog, commands),
            plan => FormPlan.ToFormSpec(plan, place), ct);

    /// <summary>Paste-and-fill without field types: every field is offered as text.</summary>
    public Task<IReadOnlyDictionary<string, string>> FillAsync(string text, FormSpec form, UserContext ctx, CancellationToken ct = default) =>
        FillAsync(text, form.Sections.SelectMany(s => s.Fields.Select(f => new FillField($"{s.Part}.{f.Field}", f.Label ?? f.Field, "text", null))).ToList(), form, ctx, ct);

    public async Task<IReadOnlyDictionary<string, string>> FillAsync(string text, IReadOnlyList<FillField> fields, FormSpec form,
        UserContext ctx, CancellationToken ct = default)
    {
        if (fields.Count == 0) return new Dictionary<string, string>();
        // The pasted text is the whole user message, fenced as data; the instructions are in the system prompt only.
        var json = await AskAsync($"<pasted>\n{text}\n</pasted>", FormPlan.FillSystem(fields, ctx.English), FormPlan.FillSchema(fields),
            FormPlan.ToSuggestions, ct);
        return FormPlan.ReadSuggestions(json);
    }

    private async Task<JsonElement> AskAsync(string intent, string system, JsonObject schema,
        Func<JsonObject, JsonElement> convert, CancellationToken ct)
    {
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
            System = system,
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
        try { return convert(plan); }
        catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or KeyNotFoundException)
        { throw new PlannerException("the model's answer does not fit the schema: " + e.Message); }
    }

    /// <summary>
    /// Converts the flat structured-output plan into a spec. Structured output keeps the
    /// plan's shape simple (filter values travel as JSON text); this step does not check
    /// anything: that is the validator's job.
    /// </summary>
    public static JsonElement PlanToSpec(JsonObject plan)
    {
        if (plan["refusal"] is JsonValue r && r.TryGetValue<string>(out var refusal) && !string.IsNullOrWhiteSpace(refusal))
            throw new PlannerRefusedException(refusal);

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
}
