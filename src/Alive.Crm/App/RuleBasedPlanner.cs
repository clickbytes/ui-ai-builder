using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Planning;

namespace Alive.Crm.App;

/// <summary>
/// Deterministic keyword planner for demos and tests, with no network. It only recognises
/// keywords; the copilot (LLM) replaces it when configured. Its output is untrusted like any other.
/// </summary>
public sealed partial class RuleBasedPlanner : IViewPlanner, ITilePlanner
{
    public string Name => "rules";

    public Task<JsonElement> PlanAsync(string intent, UserContext ctx, CatalogView catalog, CancellationToken ct = default)
    {
        var t = Normalize(intent);
        var entity =
            Has(t, "niewykorzyst", "saldo", "zostalo", "pozostal") ? "leaveBalances" :
            Has(t, "urlop", "nieobecn", "l4", "chorob", "macierz", "rodziciel") ? "absences" :
            Has(t, "wyplat", "list plac", "lista plac", "netto", "pensj") ? "payslips" :
            Has(t, "umow", "wynagrodz", "b2b", "zleceni") ? "contracts" :
            Has(t, "szans", "deal", "lejek", "sprzedaz", "etap", "negocjac", "ofert") ? "deals" :
            Has(t, "klien") ? "customers" : "employees";

        var filters = new JsonArray();
        JsonObject? parameters = null;
        var summary = Has(t, "ile ", "policz", "wedlug", "podsumow", "liczba");

        switch (entity)
        {
            case "absences":
                var types = new (string Key, string Value)[]
                {
                    ("wypoczyn", "annual"), ("macierz", "maternity"), ("rodziciel", "parental"),
                    ("chorob", "sick"), ("l4", "sick"), ("bezplat", "unpaid"), ("okolicz", "occasional"),
                }.Where(x => t.Contains(x.Key)).Select(x => x.Value).Distinct().ToArray();
                if (types.Length > 0) filters.Add(Filter("type", "in", new JsonArray(types.Select(v => (JsonNode)v).ToArray())));
                if (Has(t, "wniosk", "do zatwierdz", "oczekuj")) filters.Add(Filter("status", "eq", "requested"));
                var range = Has(t, "miesiac") ? "thisMonth" : Has(t, "30 dni", "ostatni") ? "last30Days" : "today";
                parameters = new JsonObject { ["range"] = new JsonObject { ["type"] = "dateRange", ["label"] = "Okres", ["default"] = range } };
                filters.Add(Filter("period", "overlaps", new JsonObject { ["param"] = "range" }));
                break;
            case "deals":
                foreach (var (key, stage) in new[] { ("negocjac", "negotiation"), ("ofert", "proposal"), ("wygran", "won"), ("przegran", "lost") })
                    if (t.Contains(key)) filters.Add(Filter("stage", "eq", stage));
                if (Number().Match(t) is { Success: true } m && Has(t, "powyzej", "ponad", "wiecej niz"))
                    filters.Add(Filter("value", "gt", decimal.Parse(m.Value, CultureInfo.InvariantCulture)));
                break;
            case "leaveBalances":
                if (Number().Match(t) is { Success: true } days)
                    filters.Add(Filter("remainingDays", "gt", int.Parse(days.Value, CultureInfo.InvariantCulture)));
                break;
            case "contracts":
                foreach (var (key, kind) in new[] { ("b2b", "b2b"), ("zleceni", "mandate"), ("o prace", "employment") })
                    if (t.Contains(key)) filters.Add(Filter("kind", "eq", kind));
                break;
        }
        if (Has(t, "moje", "moich", "mnie", "moj ") && entity is "absences" or "payslips" or "contracts")
            filters.Add(Filter("employee.id", "eq", "$me"));

        var department = Has(t, " it", "it ") ? "IT" : Has(t, "dzial sprzedaz") ? "Sprzedaż" : null;
        var departmentPath = entity switch
        {
            "employees" => "department.name",
            "absences" or "payslips" or "contracts" or "leaveBalances" => "employee.department.name",
            "deals" or "customers" => "owner.department.name",
            _ => null,
        };
        if (department is not null && departmentPath is not null) filters.Add(Filter(departmentPath, "eq", department));

        var fields = catalog.Entities.FirstOrDefault(e => e.Name == entity)?.Fields.Select(f => f.Path).ToList() ?? [];
        string[] preferred = entity switch
        {
            "leaveBalances" => ["employee.fullName", "employee.department.name", "remainingDays", "usedDays", "plannedDays"],
            "absences" => ["employee.fullName", "employee.department.name", "type", "from", "to", "status"],
            "payslips" => ["employee.fullName", "month", "gross", "net"],
            "contracts" => ["employee.fullName", "kind", "from", "grossSalary"],
            "deals" => ["title", "customer.name", "stage", "value", "expectedClose", "owner.fullName"],
            "customers" => ["name", "city", "industry", "owner.fullName"],
            _ => ["fullName", "department.name", "position", "email"],
        };
        var columns = preferred.Where(fields.Contains).ToList();
        if (columns.Count == 0) columns = ["id"];

        var groupBy = entity switch { "absences" => "type", "deals" => "stage", "contracts" => "kind", _ => "department.name" };
        if (entity is "absences" or "payslips" or "contracts" && groupBy == "department.name") groupBy = "employee.department.name";

        var spec = new JsonObject
        {
            ["title"] = Title(intent),
            ["component"] = summary ? "summary" : "table",
            ["entity"] = entity,
            ["columns"] = new JsonArray(columns.Select(c => (JsonNode)c).ToArray()),
            ["filters"] = filters,
            ["limit"] = 100,
        };
        if (summary) spec["groupBy"] = groupBy;
        else if (columns.Contains("from")) spec["sort"] = new JsonObject { ["field"] = "from", ["direction"] = "asc" };
        if (parameters is not null) spec["parameters"] = parameters;
        return Task.FromResult(JsonSerializer.SerializeToElement(spec));
    }

    /// <summary>
    /// Wraps the keyword view into a tile: a counter face, and an action when the sentence asks for one
    /// ("przypomnij", "mail", "wyślij" → sendEmail to the row's employee or owner; "zatwierdź" → decideAbsence).
    /// </summary>
    public async Task<JsonElement> PlanTileAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, CancellationToken ct = default)
    {
        var view = JsonNode.Parse((await PlanAsync(intent, ctx, catalog, ct)).GetRawText())!.AsObject();
        var t = Normalize(intent);
        var entity = view["entity"]!.GetValue<string>();
        var columns = view["columns"]!.AsArray();
        var tileActions = new JsonArray();
        var icon = entity switch { "deals" or "customers" => "money", "payslips" => "money", "employees" => "people", _ => "calendar" };

        var recipient = entity is "deals" or "customers" ? "owner" : "employee";
        if (Has(t, "przypomn", "mail", "wyslij", "powiadom") && actions.Any(a => a.Name == "sendEmail"))
        {
            if (!columns.Any(c => c?.GetValue<string>() == $"{recipient}.id")) columns.Add($"{recipient}.id");
            tileActions.Add(new JsonObject
            {
                ["action"] = "sendEmail",
                ["label"] = "Wyślij przypomnienie",
                ["params"] = new JsonObject
                {
                    ["to"] = recipient,
                    ["subject"] = view["title"]!.GetValue<string>(),
                    ["body"] = $"Dzień dobry {{{{{recipient}.fullName}}}},\nprzypominam: {view["title"]!.GetValue<string>().ToLowerInvariant()}.",
                },
            });
            icon = "mail";
            if (!columns.Any(c => c?.GetValue<string>() == $"{recipient}.fullName")) columns.Insert(0, $"{recipient}.fullName");
        }
        if (entity == "absences" && Has(t, "zatwierdz", "akceptuj") && actions.Any(a => a.Name == "decideAbsence"))
        {
            tileActions.Add(new JsonObject { ["action"] = "decideAbsence", ["label"] = "Zatwierdź", ["params"] = new JsonObject { ["approve"] = "true" } });
            icon = "check";
        }

        var summary = view["component"]!.GetValue<string>() == "summary";
        var tile = new JsonObject
        {
            ["title"] = view["title"]!.GetValue<string>(),
            ["icon"] = summary ? "chart" : icon,
            ["view"] = view,
            ["rule"] = new JsonObject { ["minRows"] = 1 },
            ["face"] = summary ? new JsonObject { ["kind"] = "bars" } : new JsonObject { ["kind"] = "counter" },
            ["actions"] = tileActions,
            ["autonomy"] = 1,
        };
        return JsonSerializer.SerializeToElement(tile);
    }

    private static JsonObject Filter(string field, string op, JsonNode? value) =>
        new() { ["field"] = field, ["op"] = op, ["value"] = value };

    private static bool Has(string text, params string[] keys) => keys.Any(text.Contains);

    private static string Title(string intent)
    {
        var s = TitlePrefix().Replace(intent.Trim(), "");
        s = s.Length == 0 ? "Widok" : char.ToUpper(s[0], CultureInfo.GetCultureInfo("pl-PL")) + s[1..];
        return s.Length > 80 ? s[..80] : s;
    }

    /// <summary>Lower case, no Polish diacritics, padded with spaces for word-ish matching.</summary>
    public static string Normalize(string s)
    {
        var lower = s.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(" ");
        foreach (var c in lower)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.Append(' ').ToString();
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();

    [GeneratedRegex(@"^(pokaż|pokaz|daj|wyświetl|wyswietl|zrób|zrob|chcę widzieć|chce widziec)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex TitlePrefix();
}
