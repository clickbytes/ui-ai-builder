using System.Globalization;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Query;
using Alive.Core.Specs;

namespace Alive.Core.Anchors;

/// <summary>
/// Computes the badges of a column anchor. For each row of the list, the first case whose conditions all hold
/// gives the row its tone and text; rows with no matching case get none. Deterministic, no model involved.
/// The values are the rows of the sensor view, already masked by the secure data layer, so a condition can only
/// use what the user sees. Field types come from the result's columns.
/// </summary>
public sealed class BadgeEvaluator
{
    public IReadOnlyList<BadgeValue> Evaluate(BadgeRule rule, ViewResult result, UserContext ctx, DateOnly today)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var column in result.Columns) types[column.Field] = column.Type;

        var badges = new List<BadgeValue>();
        foreach (var row in result.Rows)
        {
            if (row.GetValueOrDefault(ViewEngine.KeyColumn) is not int rowId) continue;
            var hit = rule.Cases.FirstOrDefault(c => AllHold(c.When, types, row, ctx, today));
            if (hit is null) continue;
            var text = ctx.English && !string.IsNullOrWhiteSpace(hit.TextEn) ? hit.TextEn : hit.Text;
            badges.Add(new BadgeValue(rowId, hit.Tone, text));
        }
        return badges;
    }

    private static bool AllHold(IReadOnlyList<FilterSpec> conditions, IReadOnlyDictionary<string, string> types,
        IReadOnlyDictionary<string, object?> row, UserContext ctx, DateOnly today) =>
        conditions.All(f => Holds(f, types, row, ctx, today));

    /// <summary>A condition on a field the row does not carry, or whose value is empty, does not hold.</summary>
    private static bool Holds(FilterSpec f, IReadOnlyDictionary<string, string> types,
        IReadOnlyDictionary<string, object?> row, UserContext ctx, DateOnly today)
    {
        if (!types.TryGetValue(f.Field, out var type)) return false;
        var value = row.GetValueOrDefault(f.Field);
        if (value is null) return false;

        switch (type)
        {
            case "date":
                return value is DateOnly date && DateHolds(f.Op, date, f.Value, today);
            case "number":
                return AsDecimal(value) is { } number && NumberHolds(f.Op, number, f.Value, ctx);
            case "text" or "enum":
                return value is string text && TextHolds(f.Op, text, f.Value);
            case "bool":
                return value is bool flag && f.Op == "eq"
                    && (f.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    && f.Value.GetBoolean() == flag;
            default:
                return false;
        }
    }

    private static bool DateHolds(string op, DateOnly value, JsonElement operand, DateOnly today)
    {
        if (!TryDate(operand, today, out var bound)) return false;
        return op switch
        {
            "eq" => value == bound,
            "gte" => value >= bound,
            "lte" => value <= bound,
            _ => false,
        };
    }

    /// <summary>A date operand: a literal <c>YYYY-MM-DD</c> or one of the tokens, resolved against today.</summary>
    private static bool TryDate(JsonElement e, DateOnly today, out DateOnly date)
    {
        date = default;
        if (e.ValueKind != JsonValueKind.String) return false;
        switch (e.GetString()!)
        {
            case "$today":
                date = today;
                return true;
            case "$monthStart":
                date = new DateOnly(today.Year, today.Month, 1);
                return true;
            case "$monthEnd":
                date = new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1);
                return true;
            case "$weekEnd":
                date = today.AddDays(7);
                return true;
            default:
                return DateOnly.TryParseExact(e.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }
    }

    private static bool NumberHolds(string op, decimal value, JsonElement operand, UserContext ctx)
    {
        var bound = NumberBound(operand, ctx);
        if (bound is not { } b) return false;
        return op switch
        {
            "eq" => value == b,
            "gt" => value > b,
            "gte" => value >= b,
            "lt" => value < b,
            "lte" => value <= b,
            _ => false,
        };
    }

    /// <summary>A number operand: a literal, or the user's own employee id or department id.</summary>
    private static decimal? NumberBound(JsonElement e, UserContext ctx)
    {
        if (e.ValueKind == JsonValueKind.Number) return e.TryGetDecimal(out var n) ? n : null;
        if (e.ValueKind != JsonValueKind.String) return null;
        return e.GetString() switch
        {
            "$me" => (decimal?)ctx.EmployeeId,
            "$myDepartment" => (decimal?)ctx.DepartmentId,
            _ => null,
        };
    }

    private static decimal? AsDecimal(object value) => value switch
    {
        decimal d => d,
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        double x when double.IsFinite(x) => (decimal)x,
        float x when float.IsFinite(x) => (decimal)x,
        _ => null,
    };

    private static bool TextHolds(string op, string value, JsonElement operand) => op switch
    {
        "eq" => operand.ValueKind == JsonValueKind.String
            && string.Equals(value, operand.GetString(), StringComparison.OrdinalIgnoreCase),
        "contains" => operand.ValueKind == JsonValueKind.String
            && value.Contains(operand.GetString()!, StringComparison.OrdinalIgnoreCase),
        "in" => operand.ValueKind == JsonValueKind.Array
            && operand.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String
                && string.Equals(value, x.GetString(), StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };
}
