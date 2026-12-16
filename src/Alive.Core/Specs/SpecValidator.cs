using System.Text.Json;
using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Metadata;

namespace Alive.Core.Specs;

/// <summary>
/// Checks an untrusted spec against the schema and the user's ACL. It explains every refusal
/// in user-facing language (Polish), so the user learns why and what is possible instead of
/// getting a silently empty view. The data layer enforces the same rules again on its own.
/// </summary>
public sealed partial class SpecValidator(DataSchema schema, AccessPolicy acl)
{
    public const int MaxLimit = 500;
    public const int MaxFilters = 10;

    public static readonly string[] Components = ["table", "summary"];

    public ViewSpec Validate(JsonElement raw, UserContext ctx)
    {
        ViewSpec? spec;
        try
        {
            spec = raw.Deserialize<ViewSpec>(ViewSpec.Json);
        }
        catch (JsonException e)
        {
            throw new SpecRejectedException([$"niepoprawny format specyfikacji: {Short(e.Message)}"]);
        }
        if (spec is null) throw new SpecRejectedException(["pusta specyfikacja"]);
        Validate(spec, ctx);
        return spec;
    }

    public void Validate(ViewSpec spec, UserContext ctx)
    {
        var reasons = new List<string>();

        if (string.IsNullOrWhiteSpace(spec.Title) || spec.Title.Length > 80)
            reasons.Add("tytuł musi mieć od 1 do 80 znaków");
        if (!Components.Contains(spec.Component))
            reasons.Add($"nieznany komponent '{spec.Component}' (dostępne: {string.Join(", ", Components)})");
        if (spec.Limit is < 1 or > MaxLimit)
            reasons.Add($"limit musi być od 1 do {MaxLimit}");

        var entity = schema.Find(spec.Entity);
        if (entity is null)
        {
            reasons.Add($"nieznane źródło danych '{spec.Entity}'");
            throw new SpecRejectedException(reasons);
        }
        if (!acl.CanRead(ctx.Role, entity.Name))
        {
            reasons.Add($"rola '{RoleLabel(ctx)}' nie ma dostępu do źródła '{entity.Label}'");
            throw new SpecRejectedException(reasons);
        }

        if (spec.Columns.Count == 0) reasons.Add("widok musi mieć co najmniej jedną kolumnę");
        if (spec.Columns.Count > 30) reasons.Add("za dużo kolumn (maks. 30)");
        foreach (var c in spec.Columns.Distinct())
            Readable(entity, c, ctx, reasons, "kolumna");

        if (spec.Filters.Count > MaxFilters) reasons.Add($"za dużo filtrów (maks. {MaxFilters})");
        foreach (var f in spec.Filters) CheckFilter(entity, f, spec, ctx, reasons);

        if (spec.GroupBy is { } g)
        {
            var field = Readable(entity, g, ctx, reasons, "grupowanie");
            if (field is not null)
            {
                if (!field.Field.IsTextual)
                    reasons.Add("grupować można tylko po polu tekstowym lub wyliczeniowym");
                if (acl.Column(ctx.Role, field) == ColumnRule.Masked)
                    reasons.Add($"nie można grupować po polu '{field.Field.Label}': dla roli '{RoleLabel(ctx)}' jest ukryte ({field.Field.Sensitivity})");
            }
        }
        if (spec.Component == "summary" && spec.GroupBy is null)
            reasons.Add("podsumowanie wymaga pola 'groupBy'");

        if (spec.Sort is { } s)
        {
            if (s.Direction is not ("asc" or "desc")) reasons.Add("kierunek sortowania to 'asc' albo 'desc'");
            var field = Readable(entity, s.Field, ctx, reasons, "sortowanie");
            if (field is not null && acl.Column(ctx.Role, field) == ColumnRule.Masked)
                reasons.Add($"nie można sortować po polu '{field.Field.Label}': dla roli '{RoleLabel(ctx)}' jest ukryte");
        }

        foreach (var (name, p) in spec.Parameters)
        {
            if (!ParamName().IsMatch(name)) reasons.Add($"niepoprawna nazwa parametru '{name}'");
            if (p.Type != "dateRange") reasons.Add($"parametr '{name}': nieznany typ '{p.Type}'");
            if (!DateRange.Defaults.Contains(p.Default))
                reasons.Add($"parametr '{name}': domyślna wartość to {string.Join(", ", DateRange.Defaults)}");
            if (p.Label is { Length: > 60 }) reasons.Add($"parametr '{name}': etykieta za długa");
        }

        if (reasons.Count > 0) throw new SpecRejectedException(reasons);
    }

    private void CheckFilter(EntityMeta entity, FilterSpec f, ViewSpec spec, UserContext ctx, List<string> reasons)
    {
        if (f.Field == "period")
        {
            if (entity.Period is null) { reasons.Add($"źródło '{entity.Label}' nie ma okresu od–do"); return; }
            if (f.Op != "overlaps") { reasons.Add("dla 'period' jedyny operator to 'overlaps'"); return; }
            foreach (var n in new[] { entity.Period.From, entity.Period.To })
                Readable(entity, n, ctx, reasons, "okres");
            if (DateValue.TryParam(f.Value, out var pn)) { RequireParam(spec, pn!, reasons); return; }
            if (f.Value.ValueKind == JsonValueKind.Object
                && f.Value.EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(["from", "to"])
                && DateValue.TryParse(f.Value.GetProperty("from"), out var from)
                && DateValue.TryParse(f.Value.GetProperty("to"), out var to))
            {
                foreach (var d in new[] { from, to })
                    if (d is DateValue.Param p) RequireParam(spec, p.Name, reasons);
                return;
            }
            reasons.Add("'period overlaps' wymaga {\"param\": nazwa} albo {\"from\": data, \"to\": data}");
            return;
        }

        var field = Readable(entity, f.Field, ctx, reasons, "filtr");
        if (field is null) return;
        if (acl.Column(ctx.Role, field) == ColumnRule.Masked)
        {
            reasons.Add($"pole '{field.Field.Label}' jest dla roli '{RoleLabel(ctx)}' niewidoczne ({field.Field.Sensitivity}); " +
                        "mogę pokazać wszystkie pozycje bez rozróżnienia");
            return;
        }

        var meta = field.Field;
        var label = meta.Label;
        switch (meta.Type)
        {
            case FieldType.Text:
                if (f.Op is "eq" or "contains") { if (!IsString(f.Value, 200)) reasons.Add($"'{label}': wartość musi być tekstem (maks. 200 znaków)"); }
                else if (f.Op == "in") { if (!IsStringArray(f.Value, 50, null)) reasons.Add($"'{label}': 'in' wymaga listy 1–50 tekstów"); }
                else reasons.Add(BadOp(label, f.Op, "eq, contains, in"));
                break;
            case FieldType.Enum:
                var allowed = meta.Values!.Select(v => v.Value).ToHashSet();
                if (f.Op == "eq") { if (!(IsString(f.Value, 200) && allowed.Contains(f.Value.GetString()!))) reasons.Add(BadEnum(label, allowed)); }
                else if (f.Op == "in") { if (!IsStringArray(f.Value, 50, allowed)) reasons.Add(BadEnum(label, allowed)); }
                else reasons.Add(BadOp(label, f.Op, "eq, in"));
                break;
            case FieldType.Number:
                if (f.Op is not ("eq" or "gt" or "gte" or "lt" or "lte")) reasons.Add(BadOp(label, f.Op, "eq, gt, gte, lt, lte"));
                else if (f.Value.ValueKind != JsonValueKind.Number && UserToken(f.Value) is null) reasons.Add($"'{label}': wartość musi być liczbą (albo \"$me\", \"$myDepartment\")");
                break;
            case FieldType.Date:
                if (f.Op is not ("eq" or "gte" or "lte")) reasons.Add(BadOp(label, f.Op, "eq, gte, lte"));
                else if (!DateValue.TryParse(f.Value, out var d)) reasons.Add($"'{label}': data w formacie RRRR-MM-DD, $today, $monthStart, $monthEnd albo {{\"param\": nazwa}}");
                else if (d is DateValue.Param p) RequireParam(spec, p.Name, reasons);
                break;
            case FieldType.Bool:
                if (f.Op != "eq") reasons.Add(BadOp(label, f.Op, "eq"));
                else if (f.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) reasons.Add($"'{label}': wartość true albo false");
                break;
        }
    }

    /// <summary>Resolves a field and checks the role may see it. Adds a reason and returns null otherwise.</summary>
    private ResolvedField? Readable(EntityMeta entity, string path, UserContext ctx, List<string> reasons, string where)
    {
        var field = schema.Resolve(entity, path);
        if (field is null)
        {
            reasons.Add($"{where}: nieznane pole '{path}' w źródle '{entity.Label}'");
            return null;
        }
        if (acl.Column(ctx.Role, field) == ColumnRule.Hidden)
        {
            reasons.Add($"{where}: pole '{field.Field.Label}' nie jest dostępne dla roli '{RoleLabel(ctx)}'");
            return null;
        }
        return field;
    }

    private static void RequireParam(ViewSpec spec, string name, List<string> reasons)
    {
        if (!spec.Parameters.ContainsKey(name)) reasons.Add($"niezadeklarowany parametr '{name}'");
    }

    private string RoleLabel(UserContext ctx) => acl.Role(ctx.Role)?.Label ?? ctx.Role;

    /// <summary>
    /// Number tokens bound to the user: <c>"$me"</c> (employee id) and <c>"$myDepartment"</c> (department id).
    /// Returns the token or null.
    /// </summary>
    public static string? UserToken(JsonElement e) =>
        e.ValueKind == JsonValueKind.String && e.GetString() is "$me" or "$myDepartment" ? e.GetString() : null;

    private static bool IsString(JsonElement e, int max) =>
        e.ValueKind == JsonValueKind.String && e.GetString()!.Length <= max;

    private static bool IsStringArray(JsonElement e, int max, HashSet<string>? allowed) =>
        e.ValueKind == JsonValueKind.Array
        && e.GetArrayLength() is >= 1 and var n && n <= max
        && e.EnumerateArray().All(x => IsString(x, 200) && (allowed is null || allowed.Contains(x.GetString()!)));

    private static string BadOp(string label, string op, string allowed) =>
        $"'{label}': nieznany operator '{op}' (dozwolone: {allowed})";

    private static string BadEnum(string label, IEnumerable<string> allowed) =>
        $"'{label}': dozwolone wartości to {string.Join(", ", allowed)}";

    private static string Short(string message) => message.Length > 200 ? message[..200] + "…" : message;

    [GeneratedRegex("^[a-z][a-zA-Z0-9]{0,30}$")]
    private static partial Regex ParamName();
}
