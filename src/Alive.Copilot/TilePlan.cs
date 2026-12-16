using System.Text.Json;
using System.Text.Json.Nodes;
using Alive.Core.Planning;
using Alive.Core.Tiles;

namespace Alive.Copilot;

/// <summary>The flat tile plan an LLM fills (view plan + face + actions), its prompt, and its conversion to a tile spec.</summary>
public static class TilePlan
{
    public static string System(CatalogView catalog, IReadOnlyList<ActionInfo> actions, bool english) => $$$"""
        {{{PlanPrompt.System(catalog, english)}}}

        You now compose a TILE: a small app on the user's board. A tile = the view above (its "sensor": rows it watches)
        + a face (how it shows on the board) + optional actions the user can run on the rows after a preview.
        You never execute anything; the user always confirms.

        Face kinds: "counter" (number of rows + faceUnit), "sentence" (faceTemplate with {{count}}; for summary views also {{top}}),
        "bars" (only for component "summary"), "countdown" (faceField = a date column of the view: days until the earliest),
        "list" (faceField = a text column of the view: first values). Choose what reads best at a glance.
        icon: mail, calendar, chart, alert, clock, people, money, check.
        minRows: the tile asks for attention when the view has at least this many rows (usually 1).
        autonomy: 1 = propose an action per row (default), 2 = batch with one confirmation, 0 = only show.

        Actions available to this role (use only these; none if the request only wants to see data):
        {{{string.Join("\n", actions.Select(a => $"- {a.Name}: {a.Description} This user may target: {ScopeWords(a.Scope)}."))}}}
        Action fields: "to" for sendEmail is the relation whose employee receives the mail ("employee", "owner") or "me";
        the view must then include the column "<to>.id" (e.g. employee.id). "subject"/"body" are templates whose {{placeholders}}
        may only name columns of the view that are not masked, e.g. {{employee.fullName}}. "approve" for decideAbsence is "true" or "false".
        If part of the request is not possible (an action not listed, or recipients outside the allowed targets), leave that part out
        and still build the tile; use "refusal" only when nothing useful can be built.
        Always fill "subject" and "body" for sendEmail and createReminder. Unused action fields are null. Write titles, labels, subjects and bodies in {{{(english ? "English" : "Polish")}}}.
        """;

    private static string ScopeWords(string scope) => scope switch
    {
        "All" => "anyone in the company",
        "Department" => "people of the user's own department (e.g. owners of deals or employees in their department)",
        "Self" => "only the user themself",
        _ => scope,
    };

    /// <summary>The view plan schema of the catalog, extended with the tile fields.</summary>
    public static JsonObject Schema(CatalogView catalog, IReadOnlyList<ActionInfo> actions)
    {
        var schema = catalog.JsonSchema();
        var props = schema["properties"]!.AsObject();
        var required = schema["required"]!.AsArray();

        JsonObject Enum(IEnumerable<string> values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };
        JsonObject NullableString() => new() { ["type"] = new JsonArray("string", "null") };

        props["icon"] = Enum(TileIcons.All);
        props["faceKind"] = Enum(TileIcons.Faces);
        props["faceUnit"] = NullableString();
        props["faceTemplate"] = NullableString();
        props["faceField"] = NullableString();
        props["minRows"] = new JsonObject { ["type"] = "integer" };
        props["autonomy"] = new JsonObject { ["type"] = "integer" };
        props["actions"] = new JsonObject
        {
            ["type"] = "array",
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["action"] = actions.Count > 0 ? Enum(actions.Select(a => a.Name)) : new JsonObject { ["type"] = "string" },
                    ["label"] = new JsonObject { ["type"] = "string" },
                    ["to"] = NullableString(),
                    ["subject"] = NullableString(),
                    ["body"] = NullableString(),
                    ["approve"] = NullableString(),
                },
                ["required"] = new JsonArray("action", "label", "to", "subject", "body", "approve"),
                ["additionalProperties"] = false,
            },
        };
        foreach (var r in new[] { "icon", "faceKind", "faceUnit", "faceTemplate", "faceField", "minRows", "autonomy", "actions" })
            required.Add(r);
        return schema;
    }

    /// <summary>Converts the flat plan into a tile spec JSON. Checks nothing: that is the tile validator's job.</summary>
    public static JsonElement ToTile(JsonObject plan)
    {
        var view = ClaudePlanner.PlanToSpec(plan); // throws PlannerRefusedException on refusal
        string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        int I(JsonNode? n, int fallback) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : fallback;

        var kind = S(plan["faceKind"]) ?? "counter";
        var face = new JsonObject { ["kind"] = kind };
        if (S(plan["faceUnit"]) is { } unit) face["unit"] = unit;
        if (S(plan["faceTemplate"]) is { } template) face["template"] = template;
        if (S(plan["faceField"]) is { } field) face[kind == "countdown" ? "dateField" : "labelField"] = field;

        var actions = new JsonArray();
        foreach (var a in plan["actions"]?.AsArray() ?? [])
        {
            if (a is null || S(a["action"]) is not { } name) continue;
            var p = new JsonObject();
            // Only the parameters the action takes: small models fill every field of the flat plan.
            string[] keys = name switch
            {
                "sendEmail" => ["to", "subject", "body"],
                "createReminder" => ["subject", "body"],
                "decideAbsence" => ["approve"],
                _ => ["to", "subject", "body", "approve"],
            };
            foreach (var key in keys)
                if (S(a[key]) is { } value) p[key] = value;
            if (name is "sendEmail" or "createReminder")
            {
                // Small models sometimes leave the texts out; the tile title is a sound default the user sees in the preview.
                p["subject"] ??= S(plan["title"]) ?? name;
                p["body"] ??= S(plan["title"]) ?? name;
            }
            actions.Add(new JsonObject { ["action"] = name, ["label"] = S(a["label"]) ?? name, ["params"] = p });
        }

        var tile = new JsonObject
        {
            ["title"] = S(plan["title"]) ?? "Kafelek",
            ["icon"] = S(plan["icon"]) ?? "chart",
            ["view"] = JsonNode.Parse(view.GetRawText()),
            ["rule"] = new JsonObject { ["minRows"] = I(plan["minRows"], 1) },
            ["face"] = face,
            ["actions"] = actions,
            ["autonomy"] = I(plan["autonomy"], 1),
        };
        return JsonSerializer.SerializeToElement(tile);
    }
}
