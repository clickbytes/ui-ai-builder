using System.Text.Json;
using System.Text.Json.Nodes;
using Alive.Core.Anchors;
using Alive.Core.Planning;
using Alive.Core.Tiles;

namespace Alive.Copilot;

/// <summary>
/// The anchor plan an LLM fills for a place (row panel, row action, column badge, banner, selection action, menu view):
/// its prompt, its schema (the tile plan plus <c>badgeCases</c>) and its conversion to an anchored tile. The place
/// (target, screen, field) comes from the server; the model never sets it.
/// </summary>
public static class AnchorPlan
{
    public static string System(CatalogView catalog, IReadOnlyList<ActionInfo> actions, AnchorPlanContext place, bool english)
    {
        var tile = TilePlan.System(catalog, actions, english);
        return $$"""
            {{tile}}

            You are building AT A PLACE. The user clicked the wand at this place of the application, and what you return
            lives there, not on the board. The place is fixed by the server: you cannot choose or change its target, screen
            or field, and you return only the item for this place.

            {{Describe(place)}}
            """;
    }

    /// <summary>The tile plan schema, extended with <c>badgeCases</c> (used by column places; null elsewhere).</summary>
    public static JsonObject Schema(CatalogView catalog, IReadOnlyList<ActionInfo> actions)
    {
        var schema = TilePlan.Schema(catalog, actions);
        var props = schema["properties"]!.AsObject();
        var required = schema["required"]!.AsArray();

        var fields = catalog.Entities.SelectMany(e => e.Fields.Select(f => f.Path)).Distinct().Order().ToList();
        JsonObject TextType() => new() { ["type"] = "string" };
        JsonObject NullableText() => new() { ["type"] = new JsonArray("string", "null") };
        JsonObject Enum(IEnumerable<string> values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };

        var condition = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["field"] = Enum(fields),
                ["op"] = Enum(["eq", "in", "contains", "gt", "gte", "lt", "lte"]),
                ["valueJson"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The value as JSON text: a number, \"text\", [\"a\",\"b\"] for in, or a date \"YYYY-MM-DD\" or \"$today\", \"$monthStart\", \"$monthEnd\", \"$weekEnd\".",
                },
            },
            ["required"] = new JsonArray("field", "op", "valueJson"),
            ["additionalProperties"] = false,
        };
        var badgeCase = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["tone"] = Enum(BadgeCase.Tones),
                ["text"] = TextType(),
                ["textEn"] = NullableText(),
                ["when"] = new JsonObject { ["type"] = "array", ["items"] = condition },
            },
            ["required"] = new JsonArray("tone", "text", "textEn", "when"),
            ["additionalProperties"] = false,
        };
        props["badgeCases"] = new JsonObject
        {
            ["type"] = new JsonArray("array", "null"),
            ["items"] = badgeCase,
            ["description"] = "Column places only: 1 to 3 badge cases, first matching wins. Null elsewhere.",
        };
        required.Add("badgeCases");
        return schema;
    }

    /// <summary>
    /// Converts the flat plan into an anchored tile spec. Checks nothing about the sensor or the user's rights (that is
    /// the tile validator's job), but it sets the shape the place requires: a column gets the badge face and the screen's
    /// view, a row action or the selection exactly one action on the bound rows, a banner the screen's own list with the
    /// screen's filters. The anchor is always the place's, never the model's.
    /// </summary>
    /// <exception cref="PlannerRefusedException">The plan cannot be bound to the place (for example a row action that
    /// would not act on the row).</exception>
    public static JsonElement ToAnchoredTile(JsonObject plan, AnchorPlanContext place)
    {
        var tile = JsonNode.Parse(TilePlan.ToTile(plan).GetRawText())!.AsObject();
        var screenView = JsonNode.Parse(place.ScreenView.GetRawText())!.AsObject();

        switch (place.Target)
        {
            case AnchorTargets.Column:
                tile["face"] = new JsonObject { ["kind"] = "badge" };
                tile["badge"] = new JsonObject { ["cases"] = BadgeCases(plan["badgeCases"]) };
                tile["view"] = screenView;
                tile["actions"] = new JsonArray();
                tile["autonomy"] = 0;
                break;

            case AnchorTargets.RowAction:
            case AnchorTargets.Selection:
                tile["face"] = new JsonObject { ["kind"] = "action" };
                var first = tile["actions"]?.AsArray().FirstOrDefault();
                tile["actions"] = first is null ? new JsonArray() : new JsonArray(first.DeepClone());
                BindRows(tile, place, single: place.Target == AnchorTargets.RowAction);
                break;

            case AnchorTargets.Banner:
                // The banner narrows the screen's own list: same entity, the screen's fixed filters first.
                var view = tile["view"]!.AsObject();
                if (view["entity"]?.GetValue<string>() != place.Entity)
                    throw new PlannerRefusedException(
                        $"Pasek liczy wiersze listy '{place.Entity}' / The banner counts the rows of the list '{place.Entity}'");
                var filters = new JsonArray();
                foreach (var f in screenView["filters"]?.AsArray() ?? []) if (f is not null) filters.Add(f.DeepClone());
                foreach (var f in view["filters"]?.AsArray() ?? []) if (f is not null) filters.Add(f.DeepClone());
                view["filters"] = filters;
                view["component"] = "table";
                view.Remove("groupBy");
                if (screenView["parameters"] is JsonObject { Count: > 0 } parameters) view["parameters"] = parameters.DeepClone();
                // A banner only shows; a ribbon dialog over the list may also act on its rows.
                if (!place.Dialog) tile["autonomy"] = 0;
                break;

            case AnchorTargets.Menu:
                tile["autonomy"] = 0;
                break;
        }

        tile["anchor"] = new JsonObject
        {
            ["target"] = place.Target,
            ["screen"] = place.Screen,
            ["field"] = place.Field,
        };
        return JsonSerializer.SerializeToElement(tile);
    }

    private static string Describe(AnchorPlanContext place)
    {
        // $$ raw strings: {{...}} interpolates, a single brace is literal JSON.
        var view = place.ScreenView.GetRawText();
        var header = $$"""
            PLACE: {{place.Target}}. Screen "{{place.ScreenTitle}}" (id {{place.Screen}}) lists rows of "{{place.Entity}}".
            The screen's view (what the user sees, JSON; its columns are the values a badge can read):
            {{view}}
            """;
        var rule = place.Target switch
        {
            AnchorTargets.RowDetail => $$"""
                This is a PANEL under ONE row of "{{place.Entity}}" (the row: "{{place.RowLabel ?? "?"}}"). Build a tile about that one row.
                - The sensor must be bound to the row with a filter {"field": "<relation>.id", "op": "eq", "value": "$row"}, where
                  <relation> is a relation of the watched entity that points to "{{place.Entity}}" (for example "employee" on
                  leaveBalances or absences, "owner" on deals). When the watched entity is "{{place.Entity}}" itself, use
                  {"field": "id", "op": "eq", "value": "$row"}.
                - "$row" is the literal text; never write an id. Use only relations and fields from the catalog.
                - Face: a list, a counter or a countdown. Actions are optional (for example a reminder e-mail to that person).
                """,
            AnchorTargets.RowAction => $$"""
                This is the row menu (the three dots) of ONE row of "{{place.Entity}}" (the row: "{{place.RowLabel ?? "?"}}").
                Build EXACTLY ONE action for that row, with face "action".
                - The sensor is that row: entity "{{place.Entity}}" with {"field": "id", "op": "eq", "value": "$row"}; or, when the
                  action must reach a person through a relation, a related entity with {"field": "<relation>.id", "op": "eq", "value": "$row"}.
                  For "{{place.Entity}}" rows, an e-mail to the person must use the related entity leaveBalances (filter employee.id eq "$row",
                  to "employee"), because sendEmail cannot target the employees entity itself.
                - sendEmail: "to" is the relation that points to the person ("employee" or "owner"), and the view must include "<to>.id".
                - createReminder: a reminder for the user, no "to"; the sensor is the row itself.
                """,
            AnchorTargets.Column => $$"""
                This is a BADGE on each cell of the column "{{place.Field}}" of the screen's list. Only badgeCases matter: fill them.
                - Each row gets the tone and text of the FIRST case whose conditions all hold. A row with no matching case gets no badge.
                  Badges only display: they never filter or sort, so do not describe a filter here.
                - badgeCases: 1 to 3 cases. tone: ok, warn, bad or info. text: at most 24 characters in the user's language.
                  textEn: the same in English, or null. A case with no conditions must be the last case.
                - when: up to 3 conditions {field, op, valueJson}. field must be a column of the screen's view above. Ops by type:
                  number eq, gt, gte, lt, lte; date eq, gte, lte; enum eq, in; text eq, in, contains. valueJson is JSON text:
                  valueJson "\"$today\"" for the date token, 0 for a number, "\"lead\"" for an enum value.
                - Date tokens: "$today", "$monthStart", "$monthEnd", "$weekEnd" (today plus 7 days), or "YYYY-MM-DD".
                - Example for a date column: bad "overdue" when the column lte "$today"; warn "this week" when the column lte "$weekEnd".
                - Deadlines matter only for open items: if the view has a stage or status column with closed values
                  (e.g. won, lost, rejected, approved), add a condition to every date case that keeps only the open values
                  (e.g. stage in ["lead","proposal","negotiation"]).
                - The other fields (title, icon, entity, columns, filters, face...) are replaced by the screen's view: fill them
                  minimally with the screen's entity.
                """,
            AnchorTargets.Banner => $$"""
                This is a BANNER tile above the list of "{{place.Entity}}": a mini-tile that counts the rows of the same list,
                narrowed by your conditions.
                - The sensor is on "{{place.Entity}}" (the screen's entity). The screen's own filters are added by the server,
                  so add only the narrowing filters (for example {"field": "days", "op": "gt", "value": 3} for long absences).
                - Face: a counter (unit: what is counted, in both languages) or a sentence. No actions.
                """,
            AnchorTargets.Selection => $$"""
                This is the TOOLBAR for the rows the user has ticked ({{place.RowCount}} ticked). Build EXACTLY ONE action over those rows,
                with face "action". Nothing is saved; the user previews and confirms.
                - The sensor is "{{place.Entity}}" (or a related entity whose relation points to it) with
                  {"field": "id", "op": "in", "value": "$rows"} (value is the literal text "$rows", not a list), or
                  {"field": "<relation>.id", "op": "in", "value": "$rows"}.
                - sendEmail: "to" is the relation that points to the person, and the view must include "<to>.id".
                """,
            AnchorTargets.Menu => $$"""
                This is a MENU item in the section "{{place.Field}}" of the user's menu: a saved view. Build a plain view tile:
                a table or a summary, with a face (counter, bars or sentence). No actions.
                """,
            _ => "",
        };
        if (place.Dialog)
            // The banner, row and selection rules are reused for the ribbon's shapes; the model must speak of a ribbon button.
            rule = rule.Replace("This is a BANNER tile above the list", "This is a RIBBON BUTTON over the list")
                .Replace("a mini-tile that counts the rows of the same list,", "a report over the rows of the same list,")
                .Replace("- Face: a counter (unit: what is counted, in both languages) or a sentence. No actions.",
                    "- Face: a counter, a sentence, bars or a list. Actions are optional (for example a reminder e-mail).")
                + """

                The item opens as a DIALOG from a button on the screen's RIBBON (the command bar above the list), like a
                command of a CRM ribbon. The title is the button's label: short, 1 to 4 words, a verb or a noun
                ("Leave balance", "Remind owners"). The dialog shows the rows of the sensor and offers its actions.
                Never call the place a banner, a panel or a toolbar in a refusal: it is "this ribbon button". If the request asks to
                CREATE or EDIT records (add a contact, an address, a leave), refuse briefly and say that a FORM on the ribbon does that.
                """;
        if (place.Dialog) header = header.Replace("PLACE: " + place.Target, "PLACE: screen.ribbon (a dialog button)");
        return header + "\n" + rule;
    }

    /// <summary>The model's badge cases, as the badge rule of the tile (valueJson parsed as filter values are).</summary>
    private static JsonArray BadgeCases(JsonNode? node)
    {
        var cases = new JsonArray();
        foreach (var c in node?.AsArray() ?? [])
        {
            if (c is null) continue;
            var when = new JsonArray();
            foreach (var f in c["when"]?.AsArray() ?? [])
            {
                if (f is null) continue;
                when.Add(new JsonObject
                {
                    ["field"] = Str(f["field"]) ?? "",
                    ["op"] = Str(f["op"]) ?? "",
                    ["value"] = ParseValue(Str(f["valueJson"])),
                });
            }
            var item = new JsonObject
            {
                ["tone"] = Str(c["tone"]) ?? "info",
                ["text"] = Str(c["text"]) ?? "",
                ["when"] = when,
            };
            if (Str(c["textEn"]) is { } textEn) item["textEn"] = textEn;
            cases.Add(item);
        }
        return cases;
    }

    /// <summary>Binds the sensor to the row (<c>$row</c>) or the ticked rows (<c>$rows</c>) when the plan did not.</summary>
    private static void BindRows(JsonObject tile, AnchorPlanContext place, bool single)
    {
        var view = tile["view"]!.AsObject();
        if (view["filters"] is not JsonArray filters)
        {
            filters = new JsonArray();
            view["filters"] = filters;
        }
        var token = single ? "$row" : "$rows";
        if (filters.Any(f => f?["value"] is JsonValue v && v.TryGetValue<string>(out var s) && s == token)) return;

        if (view["entity"]?.GetValue<string>() != place.Entity)
            throw new PlannerRefusedException(
                $"Akcja musi działać na {(single ? "tym wierszu" : "zaznaczonych wierszach")} ('{token}') / The action must act on {(single ? "this row" : "the ticked rows")} ('{token}')");
        filters.Add(new JsonObject
        {
            ["field"] = "id",
            ["op"] = single ? "eq" : "in",
            ["value"] = token,
        });
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    /// <summary>A filter value as JSON text (numbers, quoted texts, arrays), or the raw text when it is not JSON.</summary>
    private static JsonNode? ParseValue(string? valueJson)
    {
        if (valueJson is null) return null;
        try { return JsonNode.Parse(valueJson); }
        catch (JsonException) { return JsonValue.Create(valueJson); }
    }
}
