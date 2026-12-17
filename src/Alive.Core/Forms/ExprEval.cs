using System.Text;
using System.Text.Json;

namespace Alive.Core.Forms;

/// <summary>
/// What an expression can read. Field values are JSON values as they travel in the values payload
/// (<c>{ "root": {...}, "contact": {...}, "addresses": [ {...} ] }</c>): a <c>one</c> part is a dictionary
/// field to value, a <c>many</c> part a list of those (one per row). A missing part, field or row reads as null.
/// </summary>
public interface IFormValues
{
    /// <summary>The value of <c>part.field</c>. For a <c>many</c> part the row is <see cref="ExprEnv.RowIndex"/> and only when <see cref="ExprEnv.RowPart"/> is that part; otherwise null.</summary>
    JsonElement? Get(string part, string field, ExprEnv env);
}

/// <summary>
/// The evaluation context. <see cref="Today"/> is the server date (the browser gets it from the load response; null makes
/// <c>today()</c> null). <see cref="RowPart"/>/<see cref="RowIndex"/>: the current row of a <c>many</c> part (a
/// section of a sub-list); refs to that part read that row.
/// </summary>
public sealed record ExprEnv(DateOnly? Today = null, string? RowPart = null, int RowIndex = 0);

/// <summary>The simple values container: Dictionary field → JsonElement? per row. Build it by hand or from the payload.</summary>
public sealed class FormValues : IFormValues
{
    public Dictionary<string, Dictionary<string, JsonElement?>> One { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<Dictionary<string, JsonElement?>>> Many { get; } = new(StringComparer.Ordinal);

    /// <summary>Reads the values payload: an object part becomes <c>One</c>, an array part <c>Many</c>. Rows marked <c>_delete</c> are skipped.</summary>
    public static FormValues FromPayload(JsonElement payload)
    {
        var v = new FormValues();
        if (payload.ValueKind != JsonValueKind.Object) return v;
        foreach (var part in payload.EnumerateObject())
        {
            if (part.Value.ValueKind == JsonValueKind.Object) v.One[part.Name] = Row(part.Value);
            else if (part.Value.ValueKind == JsonValueKind.Array)
            {
                var rows = new List<Dictionary<string, JsonElement?>>();
                foreach (var r in part.Value.EnumerateArray())
                    if (r.ValueKind == JsonValueKind.Object && !(r.TryGetProperty(FormValueKeys.Delete, out var del) && del.ValueKind == JsonValueKind.True))
                        rows.Add(Row(r));
                v.Many[part.Name] = rows;
            }
        }
        return v;
    }

    private static Dictionary<string, JsonElement?> Row(JsonElement o)
    {
        var d = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var p in o.EnumerateObject()) d[p.Name] = p.Value.Clone();
        return d;
    }

    public JsonElement? Get(string part, string field, ExprEnv env)
    {
        Dictionary<string, JsonElement?>? row = null;
        if (Many.TryGetValue(part, out var rows))
        {
            if (env.RowPart == part && env.RowIndex >= 0 && env.RowIndex < rows.Count) row = rows[env.RowIndex];
        }
        else One.TryGetValue(part, out row);
        return row is not null && row.TryGetValue(field, out var v) ? v : null;
    }
}

/// <summary>
/// The evaluator. Runtime values: null, string, double, bool, IReadOnlyList&lt;object?&gt;. For a type-checked expression
/// it never throws; a wrong runtime kind (e.g. a text in a number field) yields null or false, exactly as in JS.
/// <list type="bullet">
/// <item><c>and/or/not</c>: operands that are not <c>true</c> count as false (null too).</item>
/// <item><c>eq/ne</c>: by value (numbers numerically, strings ordinal, bools); different kinds are not equal; null equals only null.</item>
/// <item><c>gt/gte/lt/lte</c>: two numbers, or two valid YYYY-MM-DD dates (ordinal); anything else, null included, is false.</item>
/// <item><c>in(x, list)</c>: x equals an element; null x is false.</item>
/// <item><c>isEmpty</c>: true for null, "" and [] only (whitespace-only text is NOT empty; use <c>isEmpty(trim(x))</c>).</item>
/// <item><c>concat</c>: texts, numbers (invariant) and bools joined; nulls skipped; lists skipped.</item>
/// <item><c>upper/lower/trim</c>: null stays null; <c>len</c>: characters of a text, items of a list, null is 0.</item>
/// <item><c>today()</c> is env.Today; <c>addDays(date, n)</c>: null for a bad date, a non-integer or huge n, or a result outside years 1-9999.</item>
/// <item><c>if(c, a, b)</c>: a when c is true else b. <c>coalesce</c>: the first non-null argument ("" is non-null).</item>
/// <item><c>matches(rule, x)</c>: see <see cref="ExprRules.Matches"/>; null x passes.</item>
/// </list>
/// </summary>
public static class ExprEval
{
    public static object? Evaluate(Expr expr, IFormValues values, ExprEnv env) => expr switch
    {
        LitExpr l => l.Value,
        RefExpr r => FromJson(values.Get(r.Part, r.Field, env)),
        OpExpr o => Op(o, values, env),
        _ => null,
    };

    /// <summary>True only when the expression evaluates to the boolean true (visibleWhen, requiredWhen, checks...).</summary>
    public static bool EvaluateBool(Expr expr, IFormValues values, ExprEnv env) => Evaluate(expr, values, env) is true;

    /// <summary>JSON value to runtime value: objects become null, arrays lists of scalars.</summary>
    public static object? FromJson(JsonElement? e)
    {
        if (e is not { } j) return null;
        switch (j.ValueKind)
        {
            case JsonValueKind.String: return j.GetString();
            case JsonValueKind.Number: return j.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Array:
                var list = new List<object?>();
                foreach (var x in j.EnumerateArray())
                    list.Add(x.ValueKind is JsonValueKind.Array or JsonValueKind.Object ? null : FromJson(x));
                return list;
            default: return null;
        }
    }

    /// <summary>Runtime value to JSON (for command args and replies).</summary>
    public static JsonElement ToJson(object? v) => JsonSerializer.SerializeToElement(v);

    private static object? Op(OpExpr o, IFormValues values, ExprEnv env)
    {
        var a = o.Args;
        object? Arg(int i) => i < a.Count ? Evaluate(a[i], values, env) : null;

        switch (o.Op)
        {
            case "and": return a.Count > 0 && a.All(n => Evaluate(n, values, env) is true);
            case "or": return a.Any(n => Evaluate(n, values, env) is true);
            case "not": return !(Arg(0) is true);
            case "eq": return Equal(Arg(0), Arg(1));
            case "ne": return !Equal(Arg(0), Arg(1));
            case "gt": return Compare(Arg(0), Arg(1)) is > 0;
            case "gte": return Compare(Arg(0), Arg(1)) is >= 0;
            case "lt": return Compare(Arg(0), Arg(1)) is < 0;
            case "lte": return Compare(Arg(0), Arg(1)) is <= 0;
            case "in":
                if (Arg(0) is not { } x || Arg(1) is not IReadOnlyList<object?> list) return false;
                return list.Any(item => Equal(x, item));
            case "isEmpty": return Arg(0) is null or "" or IReadOnlyList<object?> { Count: 0 };
            case "concat":
                var sb = new StringBuilder();
                for (var i = 0; i < a.Count; i++)
                    switch (Arg(i))
                    {
                        case string s: sb.Append(s); break;
                        case double d: sb.Append(ExprRules.FormatNumber(d)); break;
                        case bool b: sb.Append(b ? "true" : "false"); break;
                    }
                return sb.ToString();
            case "upper": return Arg(0) is string u ? ExprRules.Upper(u) : null;
            case "lower": return Arg(0) is string lw ? ExprRules.Lower(lw) : null;
            case "trim": return Arg(0) is string t ? ExprRules.Trim(t) : null;
            case "len":
                return Arg(0) switch
                {
                    null => 0d,
                    string s => (double)s.Length,
                    IReadOnlyList<object?> l => (double)l.Count,
                    _ => null,
                };
            case "today": return env.Today is { } td ? ExprRules.FormatDate(td) : null;
            case "addDays": return AddDays(Arg(0), Arg(1));
            case "daysBetween":
                return Arg(0) is string d0 && Arg(1) is string d1 && ExprRules.ParseDate(d0) is { } from && ExprRules.ParseDate(d1) is { } to
                    ? (double)(to.DayNumber - from.DayNumber) : null;
            case "if": return Arg(0) is true ? Arg(1) : Arg(2);
            case "coalesce":
                foreach (var e in a)
                    if (Evaluate(e, values, env) is { } v) return v;
                return null;
            case "matches":
                return o.Rule is null ? null : ExprRules.Matches(o.Rule, Arg(0), Arg(1));
            default: return null;
        }
    }

    private static bool Equal(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (double x, double y) => x == y,
        (string x, string y) => string.Equals(x, y, StringComparison.Ordinal),
        (bool x, bool y) => x == y,
        _ => false,
    };

    private static int? Compare(object? a, object? b)
    {
        if (a is double x && b is double y) return x < y ? -1 : x > y ? 1 : 0;
        if (a is string s && b is string t && ExprRules.ParseDate(s) is not null && ExprRules.ParseDate(t) is not null)
        {
            var c = string.CompareOrdinal(s, t);
            return c < 0 ? -1 : c > 0 ? 1 : 0;
        }
        return null;
    }

    private static object? AddDays(object? date, object? n)
    {
        if (date is not string s || n is not double d || ExprRules.ParseDate(s) is not { } day) return null;
        if (d != Math.Floor(d) || Math.Abs(d) > 3_652_425) return null;
        try { return ExprRules.FormatDate(day.AddDays((int)d)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
