using System.Text.Json;
using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Metadata;
using Alive.Core.Text;

namespace Alive.Core.Specs;

/// <summary>
/// Checks an untrusted spec against the schema and the user's ACL. It explains every refusal
/// in the user's language (Polish, or English when the user chose it), so the user learns why and
/// what is possible instead of getting a silently empty view. The data layer enforces the same rules again on its own.
/// </summary>
public sealed partial class SpecValidator(DataSchema schema, AccessPolicy acl)
{
    public const int MaxLimit = 500;
    public const int MaxFilters = 10;

    public static readonly string[] Components = ["table", "summary"];

    /// <summary>English words for the places a field can be refused in (the Polish words are the keys).</summary>
    private static readonly Dictionary<string, string> WhereEn = new(StringComparer.Ordinal)
    {
        ["kolumna"] = "column",
        ["grupowanie"] = "grouping",
        ["sortowanie"] = "sorting",
        ["filtr"] = "filter",
        ["okres"] = "period",
    };

    public ViewSpec Validate(JsonElement raw, UserContext ctx)
    {
        ViewSpec? spec;
        try
        {
            spec = raw.Deserialize<ViewSpec>(ViewSpec.Json);
        }
        catch (JsonException e)
        {
            throw new SpecRejectedException([Localizer.Pick(ctx,
                $"niepoprawny format specyfikacji: {Short(e.Message)}",
                $"invalid specification format: {Short(e.Message)}")]);
        }
        if (spec is null) throw new SpecRejectedException([Localizer.Pick(ctx, "pusta specyfikacja", "empty specification")]);
        Validate(spec, ctx);
        return spec;
    }

    public void Validate(ViewSpec spec, UserContext ctx)
    {
        var reasons = new List<string>();

        if (string.IsNullOrWhiteSpace(spec.Title) || spec.Title.Length > 80)
            reasons.Add(Localizer.Pick(ctx, "tytuł musi mieć od 1 do 80 znaków", "the title must be 1 to 80 characters long"));
        if (!Components.Contains(spec.Component))
            reasons.Add(Localizer.Pick(ctx,
                $"nieznany komponent '{spec.Component}' (dostępne: {string.Join(", ", Components)})",
                $"unknown component '{spec.Component}' (available: {string.Join(", ", Components)})"));
        if (spec.Limit is < 1 or > MaxLimit)
            reasons.Add(Localizer.Pick(ctx, $"limit musi być od 1 do {MaxLimit}", $"the limit must be from 1 to {MaxLimit}"));

        var entity = schema.Find(spec.Entity);
        if (entity is null)
        {
            reasons.Add(Localizer.Pick(ctx, $"nieznane źródło danych '{spec.Entity}'", $"unknown data source '{spec.Entity}'"));
            throw new SpecRejectedException(reasons);
        }
        if (!acl.CanRead(ctx.Role, entity.Name))
        {
            reasons.Add(Localizer.Pick(ctx,
                $"rola '{RoleLabel(ctx)}' nie ma dostępu do źródła '{Label(entity.Label, ctx)}'",
                $"role '{RoleLabel(ctx)}' has no access to the source '{Label(entity.Label, ctx)}'"));
            throw new SpecRejectedException(reasons);
        }

        if (spec.Columns.Count == 0)
            reasons.Add(Localizer.Pick(ctx, "widok musi mieć co najmniej jedną kolumnę", "the view needs at least one column"));
        if (spec.Columns.Count > 30)
            reasons.Add(Localizer.Pick(ctx, "za dużo kolumn (maks. 30)", "too many columns (max. 30)"));
        foreach (var c in spec.Columns.Distinct())
            Readable(entity, c, ctx, reasons, "kolumna");

        if (spec.Filters.Count > MaxFilters)
            reasons.Add(Localizer.Pick(ctx, $"za dużo filtrów (maks. {MaxFilters})", $"too many filters (max. {MaxFilters})"));
        foreach (var f in spec.Filters) CheckFilter(entity, f, spec, ctx, reasons);

        if (spec.GroupBy is { } g)
        {
            var field = Readable(entity, g, ctx, reasons, "grupowanie");
            if (field is not null)
            {
                if (!field.Field.IsTextual)
                    reasons.Add(Localizer.Pick(ctx,
                        "grupować można tylko po polu tekstowym lub wyliczeniowym",
                        "grouping is possible only by a text or enum field"));
                if (acl.Column(ctx.Role, field) == ColumnRule.Masked)
                    reasons.Add(Localizer.Pick(ctx,
                        $"nie można grupować po polu '{Label(field.Field.Label, ctx)}': dla roli '{RoleLabel(ctx)}' jest ukryte ({Sensitivity(field.Field, ctx)})",
                        $"cannot group by the field '{Label(field.Field.Label, ctx)}': it is hidden for role '{RoleLabel(ctx)}' ({Sensitivity(field.Field, ctx)})"));
            }
        }
        if (spec.Component == "summary" && spec.GroupBy is null)
            reasons.Add(Localizer.Pick(ctx, "podsumowanie wymaga pola 'groupBy'", "a summary needs the 'groupBy' field"));

        if (spec.Sort is { } s)
        {
            if (s.Direction is not ("asc" or "desc"))
                reasons.Add(Localizer.Pick(ctx, "kierunek sortowania to 'asc' albo 'desc'", "the sort direction is 'asc' or 'desc'"));
            var field = Readable(entity, s.Field, ctx, reasons, "sortowanie");
            if (field is not null && acl.Column(ctx.Role, field) == ColumnRule.Masked)
                reasons.Add(Localizer.Pick(ctx,
                    $"nie można sortować po polu '{Label(field.Field.Label, ctx)}': dla roli '{RoleLabel(ctx)}' jest ukryte",
                    $"cannot sort by the field '{Label(field.Field.Label, ctx)}': it is hidden for role '{RoleLabel(ctx)}'"));
        }

        foreach (var (name, p) in spec.Parameters)
        {
            if (!ParamName().IsMatch(name))
                reasons.Add(Localizer.Pick(ctx, $"niepoprawna nazwa parametru '{name}'", $"invalid parameter name '{name}'"));
            if (p.Type != "dateRange")
                reasons.Add(Localizer.Pick(ctx, $"parametr '{name}': nieznany typ '{p.Type}'", $"parameter '{name}': unknown type '{p.Type}'"));
            if (!DateRange.Defaults.Contains(p.Default))
                reasons.Add(Localizer.Pick(ctx,
                    $"parametr '{name}': domyślna wartość to {string.Join(", ", DateRange.Defaults)}",
                    $"parameter '{name}': the default value is {string.Join(", ", DateRange.Defaults)}"));
            if (p.Label is { Length: > 60 })
                reasons.Add(Localizer.Pick(ctx, $"parametr '{name}': etykieta za długa", $"parameter '{name}': the label is too long"));
        }

        if (reasons.Count > 0) throw new SpecRejectedException(reasons);
    }

    private void CheckFilter(EntityMeta entity, FilterSpec f, ViewSpec spec, UserContext ctx, List<string> reasons)
    {
        if (f.Field == "period")
        {
            if (entity.Period is null)
            {
                reasons.Add(Localizer.Pick(ctx,
                    $"źródło '{Label(entity.Label, ctx)}' nie ma okresu od–do",
                    $"the source '{Label(entity.Label, ctx)}' has no from–to period"));
                return;
            }
            if (f.Op != "overlaps")
            {
                reasons.Add(Localizer.Pick(ctx, "dla 'period' jedyny operator to 'overlaps'", "for 'period' the only operator is 'overlaps'"));
                return;
            }
            foreach (var n in new[] { entity.Period.From, entity.Period.To })
                Readable(entity, n, ctx, reasons, "okres");
            if (DateValue.TryParam(f.Value, out var pn)) { RequireParam(spec, pn!, ctx, reasons); return; }
            if (f.Value.ValueKind == JsonValueKind.Object
                && f.Value.EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(["from", "to"])
                && DateValue.TryParse(f.Value.GetProperty("from"), out var from)
                && DateValue.TryParse(f.Value.GetProperty("to"), out var to))
            {
                foreach (var d in new[] { from, to })
                    if (d is DateValue.Param p) RequireParam(spec, p.Name, ctx, reasons);
                return;
            }
            reasons.Add(Localizer.Pick(ctx,
                "'period overlaps' wymaga {\"param\": nazwa} albo {\"from\": data, \"to\": data}",
                "'period overlaps' requires {\"param\": name} or {\"from\": date, \"to\": date}"));
            return;
        }

        var field = Readable(entity, f.Field, ctx, reasons, "filtr");
        if (field is null) return;
        if (acl.Column(ctx.Role, field) == ColumnRule.Masked)
        {
            reasons.Add(Localizer.Pick(ctx,
                $"pole '{Label(field.Field.Label, ctx)}' jest dla roli '{RoleLabel(ctx)}' niewidoczne ({Sensitivity(field.Field, ctx)}); " +
                "mogę pokazać wszystkie pozycje bez rozróżnienia",
                $"the field '{Label(field.Field.Label, ctx)}' is not visible to role '{RoleLabel(ctx)}' ({Sensitivity(field.Field, ctx)}); " +
                "I can show all items without telling them apart"));
            return;
        }

        var meta = field.Field;
        var label = Label(meta.Label, ctx);
        switch (meta.Type)
        {
            case FieldType.Text:
                if (f.Op is "eq" or "contains")
                {
                    if (!IsString(f.Value, 200))
                        reasons.Add(Localizer.Pick(ctx,
                            $"'{label}': wartość musi być tekstem (maks. 200 znaków)",
                            $"'{label}': the value must be text (max. 200 characters)"));
                }
                else if (f.Op == "in")
                {
                    if (!IsStringArray(f.Value, 50, null))
                        reasons.Add(Localizer.Pick(ctx, $"'{label}': 'in' wymaga listy 1–50 tekstów", $"'{label}': 'in' requires a list of 1–50 texts"));
                }
                else reasons.Add(BadOp(ctx, label, f.Op, "eq, contains, in"));
                break;
            case FieldType.Enum:
                var allowed = meta.Values!.Select(v => v.Value).ToHashSet();
                if (f.Op == "eq")
                {
                    if (!(IsString(f.Value, 200) && allowed.Contains(f.Value.GetString()!))) reasons.Add(BadEnum(ctx, label, allowed));
                }
                else if (f.Op == "in")
                {
                    if (!IsStringArray(f.Value, 50, allowed)) reasons.Add(BadEnum(ctx, label, allowed));
                }
                else reasons.Add(BadOp(ctx, label, f.Op, "eq, in"));
                break;
            case FieldType.Number:
                if (BoundRowsToken(f.Value) is { } token) CheckBoundRows(f, token, field, ctx, reasons);
                else if (f.Op is not ("eq" or "gt" or "gte" or "lt" or "lte")) reasons.Add(BadOp(ctx, label, f.Op, "eq, gt, gte, lt, lte"));
                else if (f.Value.ValueKind != JsonValueKind.Number && UserToken(f.Value) is null)
                    reasons.Add(Localizer.Pick(ctx,
                        $"'{label}': wartość musi być liczbą (albo \"$me\", \"$myDepartment\")",
                        $"'{label}': the value must be a number (or \"$me\", \"$myDepartment\")"));
                break;
            case FieldType.Date:
                if (f.Op is not ("eq" or "gte" or "lte")) reasons.Add(BadOp(ctx, label, f.Op, "eq, gte, lte"));
                else if (!DateValue.TryParse(f.Value, out var d))
                    reasons.Add(Localizer.Pick(ctx,
                        $"'{label}': data w formacie RRRR-MM-DD, $today, $monthStart, $monthEnd albo {{\"param\": nazwa}}",
                        $"'{label}': a date as YYYY-MM-DD, $today, $monthStart, $monthEnd or {{\"param\": name}}"));
                else if (d is DateValue.Param p) RequireParam(spec, p.Name, ctx, reasons);
                break;
            case FieldType.Bool:
                if (f.Op != "eq") reasons.Add(BadOp(ctx, label, f.Op, "eq"));
                else if (f.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    reasons.Add(Localizer.Pick(ctx, $"'{label}': wartość true albo false", $"'{label}': the value is true or false"));
                break;
        }
    }

    /// <summary>Resolves a field and checks the role may see it. Adds a reason and returns null otherwise.</summary>
    private ResolvedField? Readable(EntityMeta entity, string path, UserContext ctx, List<string> reasons, string where)
    {
        var field = schema.Resolve(entity, path);
        if (field is null)
        {
            reasons.Add($"{Where(where, ctx)}: " + Localizer.Pick(ctx,
                $"nieznane pole '{path}' w źródle '{Label(entity.Label, ctx)}'",
                $"unknown field '{path}' in the source '{Label(entity.Label, ctx)}'"));
            return null;
        }
        if (acl.Column(ctx.Role, field) == ColumnRule.Hidden)
        {
            reasons.Add($"{Where(where, ctx)}: " + Localizer.Pick(ctx,
                $"pole '{Label(field.Field.Label, ctx)}' nie jest dostępne dla roli '{RoleLabel(ctx)}'",
                $"the field '{Label(field.Field.Label, ctx)}' is not available to role '{RoleLabel(ctx)}'"));
            return null;
        }
        return field;
    }

    private static void RequireParam(ViewSpec spec, string name, UserContext ctx, List<string> reasons)
    {
        if (!spec.Parameters.ContainsKey(name))
            reasons.Add(Localizer.Pick(ctx, $"niezadeklarowany parametr '{name}'", $"undeclared parameter '{name}'"));
    }

    private string RoleLabel(UserContext ctx) => Label(acl.Role(ctx.Role)?.Label ?? ctx.Role, ctx);

    private string Label(string polish, UserContext ctx) => schema.Text.L(polish, ctx);

    private string Sensitivity(FieldMeta field, UserContext ctx) => Label(field.Sensitivity ?? "", ctx);

    private static string Where(string polishWhere, UserContext ctx) =>
        ctx.English && WhereEn.TryGetValue(polishWhere, out var en) ? en : polishWhere;

    /// <summary>
    /// Number tokens bound to the user: <c>"$me"</c> (employee id) and <c>"$myDepartment"</c> (department id).
    /// Returns the token or null.
    /// </summary>
    public static string? UserToken(JsonElement e) =>
        e.ValueKind == JsonValueKind.String && e.GetString() is "$me" or "$myDepartment" ? e.GetString() : null;

    /// <summary>
    /// Bound-row tokens: <c>"$row"</c> (the anchored row, op eq) and <c>"$rows"</c> (the ticked rows, op in).
    /// Returns the token or null. They mean something only where the server bound rows (<see cref="UserContext.Rows"/>).
    /// </summary>
    public static string? BoundRowsToken(JsonElement e) =>
        e.ValueKind == JsonValueKind.String && e.GetString() is ("$row" or "$rows") ? e.GetString() : null;

    /// <summary>True when the field is the id of <paramref name="entity"/>: the root's id, or a relation's id that reaches it.</summary>
    public static bool IdentifiesRow(ResolvedField field, string entity) =>
        field.Field.Name == "id" && field.Field.Property == field.Owner.KeyProperty && field.Owner.Name == entity;

    /// <summary>
    /// <c>"$row"</c> needs op eq and <c>"$rows"</c> op in. Both work only where rows are bound, and only on the id of the
    /// bound entity, directly or through a relation (e.g. <c>employee.id</c> on absences under an employee row).
    /// </summary>
    private void CheckBoundRows(FilterSpec f, string token, ResolvedField field, UserContext ctx, List<string> reasons)
    {
        if (ctx.Rows is not { } bound)
        {
            reasons.Add(token == "$row"
                ? Localizer.Pick(ctx, "'$row' działa tylko w miejscu powiązanym z wierszem", "'$row' only works where a row is bound")
                : Localizer.Pick(ctx, "'$rows' działa tylko w miejscu powiązanym z wierszami", "'$rows' only works where rows are bound"));
            return;
        }

        var label = Label(field.Field.Label, ctx);
        var op = token == "$row" ? "eq" : "in";
        if (f.Op != op)
        {
            reasons.Add(Localizer.Pick(ctx,
                $"'{label}': '{token}' wymaga operatora {op}",
                $"'{label}': '{token}' requires the {op} operator"));
            return;
        }
        if (!IdentifiesRow(field, bound.Entity))
        {
            var boundLabel = Label(schema.Find(bound.Entity)?.Label ?? bound.Entity, ctx);
            reasons.Add(Localizer.Pick(ctx,
                $"'{label}': pole nie wskazuje na powiązany wiersz ({boundLabel})",
                $"'{label}': the field does not point to the bound row ({boundLabel})"));
        }
    }

    private static bool IsString(JsonElement e, int max) =>
        e.ValueKind == JsonValueKind.String && e.GetString()!.Length <= max;

    private static bool IsStringArray(JsonElement e, int max, HashSet<string>? allowed) =>
        e.ValueKind == JsonValueKind.Array
        && e.GetArrayLength() is >= 1 and var n && n <= max
        && e.EnumerateArray().All(x => IsString(x, 200) && (allowed is null || allowed.Contains(x.GetString()!)));

    private static string BadOp(UserContext ctx, string label, string op, string allowed) =>
        Localizer.Pick(ctx,
            $"'{label}': nieznany operator '{op}' (dozwolone: {allowed})",
            $"'{label}': unknown operator '{op}' (allowed: {allowed})");

    private static string BadEnum(UserContext ctx, string label, IEnumerable<string> allowed) =>
        Localizer.Pick(ctx,
            $"'{label}': dozwolone wartości to {string.Join(", ", allowed)}",
            $"'{label}': the allowed values are {string.Join(", ", allowed)}");

    private static string Short(string message) => message.Length > 200 ? message[..200] + "…" : message;

    [GeneratedRegex("^[a-z][a-zA-Z0-9]{0,30}$")]
    private static partial Regex ParamName();
}
