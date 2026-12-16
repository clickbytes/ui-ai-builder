using System.Globalization;
using System.Text.Json;

namespace Alive.Core.Specs;

/// <summary>A date in a spec: a literal, a relative token or a reference to a parameter.</summary>
public abstract record DateValue
{
    public sealed record Literal(DateOnly Date) : DateValue;
    public sealed record Token(string Name) : DateValue;
    public sealed record Param(string Name) : DateValue;

    public static readonly string[] Tokens = ["$today", "$monthStart", "$monthEnd"];

    public static bool TryParse(JsonElement e, out DateValue? value)
    {
        value = null;
        if (e.ValueKind == JsonValueKind.String)
        {
            var s = e.GetString()!;
            if (Tokens.Contains(s)) { value = new Token(s); return true; }
            if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            { value = new Literal(d); return true; }
            return false;
        }
        if (TryParam(e, out var name)) { value = new Param(name!); return true; }
        return false;
    }

    /// <summary>Matches exactly <c>{"param": "name"}</c>.</summary>
    public static bool TryParam(JsonElement e, out string? name)
    {
        name = null;
        if (e.ValueKind != JsonValueKind.Object) return false;
        var props = e.EnumerateObject().ToList();
        if (props is [{ Name: "param", Value.ValueKind: JsonValueKind.String } p])
        { name = p.Value.GetString(); return true; }
        return false;
    }

    public DateOnly Resolve(DateOnly today, bool rangeEnd, Func<string, DateRange> param) => this switch
    {
        Literal l => l.Date,
        Token { Name: "$today" } => today,
        Token { Name: "$monthStart" } => new DateOnly(today.Year, today.Month, 1),
        Token { Name: "$monthEnd" } => new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1),
        Param p => rangeEnd ? param(p.Name).To : param(p.Name).From,
        _ => throw new InvalidOperationException($"unknown date value {this}"),
    };
}

public sealed record DateRange(DateOnly From, DateOnly To)
{
    public static DateRange ForDefault(string name, DateOnly today) => name switch
    {
        "thisMonth" => new(new DateOnly(today.Year, today.Month, 1), new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1)),
        "last30Days" => new(today.AddDays(-29), today),
        _ => new(today, today),
    };

    public static readonly string[] Defaults = ["today", "thisMonth", "last30Days"];
}
