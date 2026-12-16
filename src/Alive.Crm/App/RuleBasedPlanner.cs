using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Planning;
using Alive.Core.Text;

namespace Alive.Crm.App;

/// <summary>
/// Deterministic keyword planner for demos and tests, with no network. It only recognises
/// keywords; the copilot (LLM) replaces it when configured. Its output is untrusted like any other.
/// </summary>
public sealed partial class RuleBasedPlanner : IViewPlanner, ITilePlanner, IAnchorPlanner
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

    // ---------- anchors: the place decides the shape, the sentence decides the content ----------

    /// <summary>
    /// The anchored item for a place (row panel, row action, column badge, banner, selection action, menu item). The
    /// server has fixed the place; the keywords choose what goes in it. Offline and deterministic; the result is a tile
    /// spec like any other and goes through the tile validator.
    /// </summary>
    public async Task<JsonElement> PlanAnchorAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, AnchorPlanContext place, CancellationToken ct = default)
    {
        var t = Normalize(intent);
        var tile = place.Target switch
        {
            AnchorTargets.Column => ColumnTile(intent, t, ctx, catalog, place),
            AnchorTargets.RowDetail => RowDetailTile(intent, t, ctx, place),
            AnchorTargets.RowAction => RowActionTile(intent, t, ctx, place, single: true),
            AnchorTargets.Selection => RowActionTile(intent, t, ctx, place, single: false),
            AnchorTargets.Banner => await BannerTile(intent, t, ctx, catalog, actions, place, ct),
            AnchorTargets.Menu => await MenuTile(intent, ctx, catalog, actions, ct),
            _ => throw Refused(ctx, "To miejsce nie przyjmuje elementów.", "This place does not take items."),
        };
        tile["anchor"] = new JsonObject
        {
            ["target"] = place.Target,
            ["screen"] = place.Screen,
            ["field"] = place.Field,
        };
        return JsonSerializer.SerializeToElement(tile);
    }

    /// <summary>A badge rule over the column's values: dates (overdue, this week), numbers (above or below N), enum values.</summary>
    private static JsonObject ColumnTile(string intent, string t, UserContext ctx, CatalogView catalog, AnchorPlanContext place)
    {
        var field = FieldOf(catalog, place) ?? throw Refused(ctx,
            $"Pole '{place.Field}' nie należy do tego widoku.", $"The field '{place.Field}' is not part of this view.");
        if (field.Masked) throw Refused(ctx,
            $"Pole '{field.Label}' jest dla Twojej roli zamaskowane i nie może nieść odznak.",
            $"The field '{field.Label}' is masked for your role and cannot carry badges.");

        var name = field.Path;
        var cases = new JsonArray();
        switch (field.Type)
        {
            case "date":
                var overdue = Has(t, "termin", "czerwon", "overdue", "przeterm");
                var week = Has(t, "tydzie", "tygodn", "week");
                if (!overdue && !week) throw Refused(ctx,
                    "Dla daty napisz np. „na czerwono po terminie” albo „na żółto w tym tygodniu”.",
                    "For a date say e.g. \"red when overdue\" or \"yellow this week\".");
                if (overdue)
                    cases.Add(Case("bad", "po terminie", "overdue", OpenStage(place), Filter(name, "lte", "$today")));
                if (week && overdue)
                    cases.Add(Case("warn", "w tym tygodniu", "this week", OpenStage(place), Filter(name, "lte", "$weekEnd")));
                else if (week)
                    cases.Add(Case("warn", "w tym tygodniu", "this week", OpenStage(place),
                        Filter(name, "gte", "$today"), Filter(name, "lte", "$weekEnd")));
                break;

            case "number":
                var threshold = Threshold().Match(t);
                if (!threshold.Success) throw Refused(ctx,
                    "Podaj próg, np. „powyżej 50000”.", "Give a threshold, e.g. \"above 50000\".");
                var amount = decimal.Parse(threshold.Groups[2].Value.Replace(" ", ""), CultureInfo.InvariantCulture);
                var above = IsAbove(threshold.Groups[1].Value);
                cases.Add(Case(Tone(t, "info"),
                    above ? $"powyżej {amount}" : $"poniżej {amount}",
                    above ? $"above {amount}" : $"below {amount}",
                    null,
                    Filter(name, above ? "gt" : "lt", amount)));
                break;

            case "enum":
                // One case per named value; a clause such as "wygrane na zielono" colours the values it names.
                var each = Has(t, "kazd", "each");
                var seen = new HashSet<string>();
                foreach (var clause in t.Split(',', ';'))
                {
                    var tone = Tone(clause, "info");
                    foreach (var value in field.Values ?? [])
                    {
                        if (!each && !Mentions(clause, value.Label)) continue;
                        if (!seen.Add(value.Value)) continue;
                        cases.Add(Case(tone, value.Label, null, null, Filter(name, "eq", value.Value)));
                    }
                }
                break;

            default:
                throw Refused(ctx,
                    "Na tym polu nie zbuduję odznaki. Wybierz kolumnę z datą, liczbą albo wartościami.",
                    "I cannot build a badge on this field. Pick a column with dates, numbers or values.");
        }
        if (cases.Count == 0) throw Refused(ctx,
            "Nie rozpoznałem wartości kolumny. Podaj ich nazwy, np. „wygrane na zielono”.",
            "I did not recognise the column's values. Name them, e.g. \"won in green\".");

        return Tile(Title(intent), field.Type == "date" ? "clock" : "chart",
            JsonNode.Parse(place.ScreenView.GetRawText())!.AsObject(),
            new JsonObject { ["kind"] = "badge" },
            new JsonArray(), 0,
            new JsonObject { ["cases"] = cases });
    }

    /// <summary>
    /// A panel under one row: a sensor bound to the row through <c>$row</c>. Employees: leave balance, absences or the
    /// deals they own; deals: a countdown to the close, with a reminder. Other lists: the row's own card.
    /// </summary>
    private static JsonObject RowDetailTile(string intent, string t, UserContext ctx, AnchorPlanContext place)
    {
        var title = Title(intent);
        var remind = Has(t, "przypomn", "remind", "mail", "wyslij", "powiadom");
        switch (place.Entity)
        {
            case "employees" when Has(t, "urlop", "saldo", "leave"):
                return Tile(title, "calendar",
                    View(title, "leaveBalances", ["employee.id", "employee.fullName", "remainingDays", "usedDays", "plannedDays"],
                        Filter("employee.id", "eq", "$row")),
                    new JsonObject { ["kind"] = "list", ["labelField"] = "remainingDays" },
                    remind ? new JsonArray(LeaveMail(ctx, "employee")) : new JsonArray(), remind ? 1 : 0);

            case "employees" when Has(t, "nieobecn", "absence"):
                return Tile(title, "calendar",
                    View(title, "absences", ["employee.id", "employee.fullName", "type", "from", "to", "days", "status"],
                        Filter("employee.id", "eq", "$row")),
                    new JsonObject { ["kind"] = "counter", ["unit"] = "nieobecności", ["unitEn"] = "absences" },
                    remind ? new JsonArray(AbsenceMail(ctx)) : new JsonArray(), remind ? 1 : 0);

            case "employees" when Has(t, "szans", "deal"):
                return Tile(title, "money",
                    View(title, "deals", ["title", "customer.name", "stage", "value", "expectedClose"],
                        Filter("owner.id", "eq", "$row")),
                    new JsonObject { ["kind"] = "counter", ["unit"] = "szans", ["unitEn"] = "deals" },
                    new JsonArray(), 0);

            case "deals":
                var toMe = Has(t, " mi ", " mnie ", " me ");
                var dealActions = remind ? new JsonArray(toMe ? Reminder(ctx, DealReminder(ctx)) : DealMail(ctx)) : new JsonArray();
                return Tile(title, "clock",
                    View(title, "deals", ["title", "customer.name", "stage", "value", "expectedClose", "owner.id", "owner.fullName"],
                        Filter("id", "eq", "$row")),
                    new JsonObject { ["kind"] = "countdown", ["dateField"] = "expectedClose" },
                    dealActions, remind ? 1 : 0);

            default:
                var columns = Columns(place);
                if (columns.Count == 0) throw Refused(ctx,
                    "Ten ekran nie ma kolumn do pokazania w panelu.", "This screen has no columns to show in a panel.");
                return Tile(title, "chart",
                    View(title, place.Entity, columns.Take(6), Filter("id", "eq", "$row")),
                    new JsonObject { ["kind"] = "list", ["labelField"] = columns[0] },
                    new JsonArray(), 0);
        }
    }

    /// <summary>
    /// One action for one row (<c>$row</c>) or for the ticked rows (<c>$rows</c>). Employees: the reminder e-mail goes
    /// to the person through leaveBalances (the e-mail action cannot target the employees entity itself); deals: to the
    /// owner. "mi" / "mnie" asks for a reminder for the user instead, on the row itself.
    /// </summary>
    private static JsonObject RowActionTile(string intent, string t, UserContext ctx, AnchorPlanContext place, bool single)
    {
        var toMe = Has(t, " mi ", " mnie ", " me ");
        string entity;
        string[] columns;
        JsonObject action;
        switch (place.Entity, toMe)
        {
            case ("employees", false):
                entity = "leaveBalances";
                columns = ["employee.id", "employee.fullName", "remainingDays", "usedDays", "plannedDays"];
                action = LeaveMail(ctx, "employee");
                break;
            case ("employees", true):
                entity = "employees";
                columns = ["fullName", "department.name", "email"];
                action = Reminder(ctx, EmployeeReminder(ctx));
                break;
            case ("deals", false):
                entity = "deals";
                columns = ["title", "owner.id", "owner.fullName", "expectedClose", "stage"];
                action = DealMail(ctx);
                break;
            case ("deals", true):
                entity = "deals";
                columns = ["title", "customer.name", "expectedClose", "owner.fullName"];
                action = Reminder(ctx, DealReminder(ctx));
                break;
            default:
                throw Refused(ctx,
                    "Akcje wiersza są tu dostępne dla pracowników i szans sprzedaży.",
                    "Row actions are available here for employees and deals.");
        }

        var title = Title(intent);
        var token = single ? "$row" : "$rows";
        var filterField = entity == "leaveBalances" ? "employee.id" : "id";
        return Tile(title, "mail",
            View(title, entity, columns, Filter(filterField, single ? "eq" : "in", token)),
            new JsonObject { ["kind"] = "action" },
            new JsonArray(action), 1);
    }

    /// <summary>A banner: a counter over the screen's own list, narrowed by the screen's filters and the sentence.</summary>
    private async Task<JsonObject> BannerTile(string intent, string t, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, AnchorPlanContext place, CancellationToken ct)
    {
        var planned = JsonNode.Parse((await PlanTileAsync(intent, ctx, catalog, actions, ct)).GetRawText())!.AsObject()["view"]!.AsObject();
        var screen = JsonNode.Parse(place.ScreenView.GetRawText())!.AsObject();

        var filters = new JsonArray();
        foreach (var f in screen["filters"]?.AsArray() ?? []) if (f is not null) filters.Add(f.DeepClone());
        if (planned["entity"]?.GetValue<string>() == place.Entity)
            foreach (var f in planned["filters"]?.AsArray() ?? []) if (f is not null) filters.Add(f.DeepClone());
        foreach (var f in Narrowing(t, place)) filters.Add(f);

        var view = new JsonObject
        {
            ["title"] = Title(intent),
            ["component"] = "table",
            ["entity"] = place.Entity,
            ["columns"] = new JsonArray(Columns(place).Select(c => (JsonNode)c).ToArray()),
            ["filters"] = filters,
        };
        if (screen["parameters"] is JsonObject { Count: > 0 } parameters) view["parameters"] = parameters.DeepClone();

        var (unit, unitEn) = place.Entity switch
        {
            "absences" when place.Screen == "absences-requests" => ("wniosków", "requests"),
            "absences" => ("nieobecności", "absences"),
            "deals" => ("szans", "deals"),
            _ => ("pozycji", "items"),
        };
        return Tile(Title(intent), "chart", view,
            new JsonObject { ["kind"] = "counter", ["unit"] = unit, ["unitEn"] = unitEn },
            new JsonArray(), 0);
    }

    /// <summary>A menu item: a plain saved view, as the tile planner makes it, with no actions.</summary>
    private async Task<JsonObject> MenuTile(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, CancellationToken ct)
    {
        var tile = JsonNode.Parse((await PlanTileAsync(intent, ctx, catalog, actions, ct)).GetRawText())!.AsObject();
        tile["actions"] = new JsonArray();
        tile["autonomy"] = 0;
        return tile;
    }

    /// <summary>The conditions a banner adds to the screen's list, from the sentence (only the screen's own entity).</summary>
    private static IEnumerable<JsonObject> Narrowing(string t, AnchorPlanContext place)
    {
        switch (place.Entity)
        {
            case "absences":
                var threshold = Threshold().Match(t);
                if (threshold.Success)
                    yield return Filter("days", IsAbove(threshold.Groups[1].Value) ? "gt" : "lt",
                        decimal.Parse(threshold.Groups[2].Value.Replace(" ", ""), CultureInfo.InvariantCulture));
                break;
            case "deals":
                if (Has(t, "po terminie", "overdue", "przeterm"))
                {
                    yield return Filter("expectedClose", "lte", "$today");
                    yield return Filter("stage", "in", new JsonArray("lead", "proposal", "negotiation"));
                }
                if (Has(t, "negocjac", "negotiation")) yield return Filter("stage", "eq", "negotiation");
                if (Has(t, "w tym miesiac", "this month"))
                {
                    yield return Filter("expectedClose", "gte", "$monthStart");
                    yield return Filter("expectedClose", "lte", "$monthEnd");
                }
                break;
        }
    }

    // ----- helpers of the anchor shapes -----

    private static JsonObject Tile(string title, string icon, JsonObject view, JsonObject face, JsonArray actions, int autonomy,
        JsonObject? badge = null)
    {
        var tile = new JsonObject
        {
            ["title"] = title,
            ["icon"] = icon,
            ["view"] = view,
            ["rule"] = new JsonObject { ["minRows"] = 1 },
            ["face"] = face,
            ["actions"] = actions,
            ["autonomy"] = autonomy,
        };
        if (badge is not null) tile["badge"] = badge;
        return tile;
    }

    private static JsonObject View(string title, string entity, IEnumerable<string> columns, params JsonObject[] filters) => new()
    {
        ["title"] = title,
        ["component"] = "table",
        ["entity"] = entity,
        ["columns"] = new JsonArray(columns.Distinct().Select(c => (JsonNode)c).ToArray()),
        ["filters"] = new JsonArray(filters.Select(f => (JsonNode)f).ToArray()),
    };

    /// <summary>A badge case. The texts are in Polish and English; an enum value's label is already in the user's language.</summary>
    private static JsonObject Case(string tone, string text, string? textEn, JsonObject? stage, params JsonObject[] when)
    {
        var conditions = new JsonArray();
        if (stage is not null) conditions.Add(stage);
        foreach (var c in when) conditions.Add(c);
        var item = new JsonObject
        {
            ["tone"] = tone,
            ["text"] = text.Length > BadgeValidator.MaxTextLength ? text[..BadgeValidator.MaxTextLength] : text,
            ["when"] = conditions,
        };
        if (textEn is not null) item["textEn"] = textEn;
        return item;
    }

    /// <summary>On a deal's column the badge speaks about open deals only: won and lost deals are not overdue.</summary>
    private static JsonObject? OpenStage(AnchorPlanContext place) =>
        place.Entity == "deals" && Columns(place).Contains("stage")
            ? Filter("stage", "in", new JsonArray("lead", "proposal", "negotiation"))
            : null;

    private static CatalogField? FieldOf(CatalogView catalog, AnchorPlanContext place) =>
        catalog.Entities.FirstOrDefault(e => e.Name == place.Entity)?.Fields.FirstOrDefault(f => f.Path == place.Field);

    private static List<string> Columns(AnchorPlanContext place) =>
        place.ScreenView.ValueKind == JsonValueKind.Object && place.ScreenView.TryGetProperty("columns", out var columns)
            ? columns.EnumerateArray().Select(c => c.GetString()!).ToList()
            : [];

    /// <summary>Whether the clause names the value: its first six letters, so that "wygrane" names "wygrana".</summary>
    private static bool Mentions(string clause, string label)
    {
        var stem = Normalize(label).Trim();
        stem = stem[..Math.Min(6, stem.Length)];
        return stem.Length > 0 && clause.Contains(stem);
    }

    private static string Tone(string clause, string fallback) =>
        Has(clause, "zielon", " green ") ? "ok"
        : Has(clause, "czerwon", " red ") ? "bad"
        : Has(clause, "zolt", " yellow ") ? "warn"
        : fallback;

    private static bool IsAbove(string keyword) =>
        keyword is "powyzej" or "ponad" or "wiecej niz" or "dluzej niz" or "above" or "over" or "more than";

    private static PlannerRefusedException Refused(UserContext ctx, string pl, string en) => new(Localizer.Pick(ctx, pl, en));

    /// <summary>A mail to the person a row reaches through <paramref name="to"/>, the reminder used for the leave balance.</summary>
    private static JsonObject LeaveMail(UserContext ctx, string to) => Mail(ctx, to,
        ("Wyślij przypomnienie", "Send a reminder"),
        ("Urlop do wykorzystania", "Leave to use"),
        ("Dzień dobry {{employee.fullName}},\nzostało Ci {{remainingDays}} dni urlopu. Zaplanuj je proszę.",
         "Hello {{employee.fullName}},\nyou have {{remainingDays}} days of leave left. Please plan them."));

    private static JsonObject AbsenceMail(UserContext ctx) => Mail(ctx, "employee",
        ("Wyślij przypomnienie", "Send a reminder"),
        ("Nieobecności do zaplanowania", "Absences to plan"),
        ("Dzień dobry {{employee.fullName}},\nprzypominam o zaplanowaniu nieobecności.",
         "Hello {{employee.fullName}},\na reminder to plan your absences."));

    private static JsonObject DealMail(UserContext ctx) => Mail(ctx, "owner",
        ("Wyślij przypomnienie", "Send a reminder"),
        ("Przypomnienie o szansie", "Reminder about a deal"),
        ("Dzień dobry {{owner.fullName}},\nprzypominam o szansie: {{title}}.",
         "Hello {{owner.fullName}},\na reminder about the deal: {{title}}."));

    private static JsonObject Mail(UserContext ctx, string to, (string Pl, string En) label,
        (string Pl, string En) subject, (string Pl, string En) body) => new()
    {
        ["action"] = "sendEmail",
        ["label"] = label.Pl,
        ["labelEn"] = label.En,
        ["params"] = new JsonObject
        {
            ["to"] = to,
            ["subject"] = Localizer.Pick(ctx, subject.Pl, subject.En),
            ["body"] = Localizer.Pick(ctx, body.Pl, body.En),
        },
    };

    /// <summary>A reminder for the user about the row (createReminder: no recipient, the user is the recipient).</summary>
    private static JsonObject Reminder(UserContext ctx, (string Subject, string Body) text) => new()
    {
        ["action"] = "createReminder",
        ["label"] = "Przypomnij mi",
        ["labelEn"] = "Remind me",
        ["params"] = new JsonObject { ["subject"] = text.Subject, ["body"] = text.Body },
    };

    private static (string Subject, string Body) EmployeeReminder(UserContext ctx) => (
        Localizer.Pick(ctx, "Sprawdź: {{fullName}}", "Check: {{fullName}}"),
        Localizer.Pick(ctx, "Sprawdź urlop i plany tej osoby.", "Check this person's leave and plans."));

    private static (string Subject, string Body) DealReminder(UserContext ctx) => (
        Localizer.Pick(ctx, "Szansa: {{title}}", "Deal: {{title}}"),
        Localizer.Pick(ctx, "Termin zamknięcia: {{expectedClose}}.", "Planned close: {{expectedClose}}."));

    private static JsonObject Filter(string field, string op, JsonNode? value) =>
        new() { ["field"] = field, ["op"] = op, ["value"] = value };

    [GeneratedRegex(@"(powyzej|ponad|wiecej niz|dluzej niz|above|over|more than|ponizej|mniej niz|below|less than)\s*(\d+(?: \d{3})*)")]
    private static partial Regex Threshold();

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
