using System.Globalization;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Query;
using Alive.Core.Specs;

namespace Alive.Core.Anchors;

/// <summary>
/// "Shows when" (<see cref="Anchor.ShowWhen"/>): which rows of a screen an anchored row panel or row action applies to.
/// The conditions are view filters evaluated over the visible values of the screen's rows, so a condition can only
/// use a column the screen shows (the validator checks that). No conditions = every row of the screen.
/// </summary>
public static class ShowWhen
{
    /// <summary>The ids of the rows of <paramref name="screen"/> the conditions hold for (all rows when there are none).</summary>
    public static IReadOnlyList<int> RowsFor(IReadOnlyList<FilterSpec> when, ViewResult screen, UserContext ctx, DateOnly today)
    {
        var ids = new List<int>();
        foreach (var row in screen.Rows)
            if (row.GetValueOrDefault(ViewEngine.KeyColumn) is int id && RowMatcher.Matches(when, row, screen.Columns, ctx, today))
                ids.Add(id);
        return ids;
    }

    /// <summary>True when the row with this id is among the rows the conditions hold for.</summary>
    public static bool Shows(IReadOnlyList<FilterSpec> when, ViewResult screen, int rowId, UserContext ctx, DateOnly today) =>
        RowsFor(when, screen, ctx, today).Contains(rowId);
}

/// <summary>
/// Evaluates view filter conditions over one row of a result: the same ops and operands as badge cases and
/// <see cref="ShowWhen"/>. Shared so that a badge and a row condition mean the same thing. A condition on a field the
/// row does not carry, or whose value is empty, does not hold. Field types come from the result's columns.
/// </summary>
public static class RowMatcher
{
    /// <summary>True when every condition holds for the row (an empty list holds for every row).</summary>
    public static bool Matches(IReadOnlyList<FilterSpec> when, IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<ResultColumn> columns, UserContext ctx, DateOnly today)
    {
        if (when.Count == 0) return true;
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var column in columns) types[column.Field] = column.Type;
        return when.All(f => Holds(f, types, row, ctx, today));
    }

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
