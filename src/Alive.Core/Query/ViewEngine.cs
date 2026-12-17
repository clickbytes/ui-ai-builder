using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Metadata;
using Alive.Core.Specs;

namespace Alive.Core.Query;

public sealed record ResultColumn(string Field, string Label, string Type);

/// <summary>Rows of a view. <see cref="Ranges"/> gives the date range each parameter resolved to.</summary>
public sealed record ViewResult(IReadOnlyList<ResultColumn> Columns, IReadOnlyList<Dictionary<string, object?>> Rows)
{
    public IReadOnlyDictionary<string, DateRange> Ranges { get; init; } = new Dictionary<string, DateRange>();
}

public sealed record SummaryRow(string? Key, int Count);

/// <summary>
/// Interpreter: spec -> expression tree over the secure data source. There is no string
/// building and no code from the model: field names resolve through the schema, values become
/// typed constants, and every column expression comes from <see cref="SecureQuery"/>, which
/// applies the ACL. The engine does not trust that the validator ran.
/// </summary>
public sealed class ViewEngine(SecureDataSource data, TimeProvider clock)
{
    public const string KeyColumn = "_id";

    public DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    public ViewResult Execute(ViewSpec spec, UserContext ctx, IReadOnlyDictionary<string, DateRange>? args = null)
    {
        var q = data.Open(spec.Entity, ctx);
        var today = Today;
        DateRange Param(string name) =>
            args is not null && args.TryGetValue(name, out var r) ? r
            : spec.Parameters.TryGetValue(name, out var p) ? DateRange.ForDefault(p.Default, today)
            : throw new InvalidOperationException($"undeclared parameter '{name}'");

        var rows = q.Rows;
        foreach (var f in spec.Filters)
            rows = Queryables.Where(rows, Expression.Lambda(Filter(q, f, today, Param), q.Row));

        var ranges = spec.Parameters.Keys.ToDictionary(n => n, Param);
        var limit = Math.Clamp(spec.Limit, 1, SpecValidator.MaxLimit);
        if (spec.Component == "summary" && spec.GroupBy is { } groupBy)
            return Summary(q, rows, groupBy, limit) with { Ranges = ranges };

        if (spec.Sort is { } sort)
            rows = Queryables.OrderBy(rows, Expression.Lambda(q.Column(sort.Field), q.Row), sort.Direction == "desc");
        rows = Queryables.Take(rows, limit);

        var columns = spec.Columns.Distinct().ToList();
        var cells = new List<Expression> { Box(q.Key) };
        cells.AddRange(columns.Select(c => Box(q.Column(c))));
        var projection = Expression.Lambda(Expression.NewArrayInit(typeof(object), cells), q.Row);

        var translated = columns.Select(c => data.Schema.Resolve(q.Entity, c)!.Field.Translated).ToArray();
        var result = new List<Dictionary<string, object?>>();
        foreach (object?[] values in Queryables.Select(rows, projection))
        {
            var row = new Dictionary<string, object?> { [KeyColumn] = values[0] };
            for (var i = 0; i < columns.Count; i++) row[columns[i]] = translated[i] && values[i + 1] is string s ? data.Schema.Text.L(s, ctx) : values[i + 1];
            result.Add(row);
        }
        return new ViewResult(columns.Select(c => Describe(q, c)).ToList(), result) { Ranges = ranges };
    }

    private ViewResult Summary(SecureQuery q, IQueryable rows, string groupBy, int limit)
    {
        var key = q.Column(groupBy);
        if (key.Type != typeof(string)) throw new InvalidOperationException("summary groups by text fields only");
        var grouped = Queryables.GroupBy(rows, Expression.Lambda(key, q.Row));

        var g = Expression.Parameter(grouped.ElementType, "g");
        var count = Expression.Call(typeof(Enumerable), nameof(Enumerable.Count), [q.Entity.ClrType], g);
        var ctor = typeof(SummaryRow).GetConstructor([typeof(string), typeof(int)])!;
        var select = Expression.Lambda(Expression.New(ctor, Expression.Property(g, "Key"), count), g);

        var summary = Queryables.Select(grouped, select).Cast<SummaryRow>()
            .OrderByDescending(r => r.Count).ThenBy(r => r.Key).Take(limit).ToList();

        var col = Describe(q, groupBy);
        if (data.Schema.Resolve(q.Entity, groupBy)!.Field.Translated)
            summary = summary.Select(r => r.Key is null ? r : r with { Key = data.Schema.Text.L(r.Key, q.Context) }).ToList();
        return new ViewResult(
            [col, new ResultColumn("count", q.Context.English ? "Count" : "Liczba", "number")],
            summary.Select(r => new Dictionary<string, object?> { [groupBy] = r.Key, ["count"] = r.Count }).ToList());
    }

    private Expression Filter(SecureQuery q, FilterSpec f, DateOnly today, Func<string, DateRange> param)
    {
        if (f.Field == "period")
        {
            var period = q.Entity.Period ?? throw new InvalidOperationException($"'{q.Entity.Name}' has no period");
            DateRange range;
            if (DateValue.TryParam(f.Value, out var name)) range = param(name!);
            else
            {
                DateValue.TryParse(f.Value.GetProperty("from"), out var from);
                DateValue.TryParse(f.Value.GetProperty("to"), out var to);
                range = new(from!.Resolve(today, false, param), to!.Resolve(today, true, param));
            }
            var start = q.Column(period.From);
            var end = q.Column(period.To);
            var startsBeforeEnd = Expression.LessThanOrEqual(start, Constant(range.To, start.Type));
            Expression endsAfterStart = Expression.GreaterThanOrEqual(end, Constant(range.From, end.Type));
            if (Nullable.GetUnderlyingType(end.Type) is not null)
                endsAfterStart = Expression.OrElse(Expression.Equal(end, Expression.Constant(null, end.Type)), endsAfterStart);
            return Expression.AndAlso(startsBeforeEnd, endsAfterStart);
        }

        var column = q.Column(f.Field);
        var type = data.Schema.Resolve(q.Entity, f.Field)!.Field.Type;
        switch (type)
        {
            case FieldType.Text or FieldType.Enum:
                return f.Op switch
                {
                    "eq" => Expression.Equal(column, Expression.Constant(f.Value.GetString(), typeof(string))),
                    "in" => Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(string)],
                        Expression.Constant(f.Value.EnumerateArray().Select(v => v.GetString()).ToArray()), column),
                    "contains" => ContainsIgnoreCase(column, f.Value.GetString()!),
                    _ => throw new InvalidOperationException($"operator '{f.Op}' not allowed for text"),
                };
            case FieldType.Number:
                var target = Nullable.GetUnderlyingType(column.Type) ?? column.Type;
                if (SpecValidator.BoundRowsToken(f.Value) is { } token) return BoundRowFilter(q, f, token, column, target);
                var number = SpecValidator.UserToken(f.Value) switch
                {
                    "$me" => q.Context.EmployeeId,
                    "$myDepartment" => q.Context.DepartmentId,
                    _ => f.Value.GetDecimal(),
                };
                return Compare(f.Op, column, Constant(Convert.ChangeType(number, target), column.Type));
            case FieldType.Date:
                DateValue.TryParse(f.Value, out var d);
                var date = (d ?? throw new InvalidOperationException("bad date")).Resolve(today, f.Op == "lte", param);
                return Compare(f.Op, column, Constant(date, column.Type));
            case FieldType.Bool:
                return Expression.Equal(column, Constant(f.Value.GetBoolean(), column.Type));
            default:
                throw new InvalidOperationException($"unsupported field type {type}");
        }
    }

    /// <summary>
    /// <c>"$row"</c> (op eq) and <c>"$rows"</c> (op in): the ids come only from the rows the server bound (ctx.Rows),
    /// never from the spec. Refused without bound rows, and on a field that is not the id of the bound entity.
    /// </summary>
    private Expression BoundRowFilter(SecureQuery q, FilterSpec f, string token, Expression column, Type target)
    {
        var bound = q.Context.Rows ?? throw new AccessDeniedException($"'{token}' needs bound rows");
        var resolved = data.Schema.Resolve(q.Entity, f.Field)!;
        if (!SpecValidator.IdentifiesRow(resolved, bound.Entity))
            throw new AccessDeniedException($"field '{f.Field}' is not the id of '{bound.Entity}'");

        if (token == "$row")
        {
            if (f.Op != "eq") throw new InvalidOperationException("'$row' takes operator eq");
            return Compare("eq", column, Constant(Convert.ChangeType(bound.Id, target), column.Type));
        }
        if (f.Op != "in") throw new InvalidOperationException("'$rows' takes operator in");
        var ids = bound.Ids.Select(id => Constant(Convert.ChangeType(id, target), column.Type)).ToArray();
        return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [column.Type],
            Expression.NewArrayInit(column.Type, ids), column);
    }

    private static Expression Compare(string op, Expression left, Expression right) => op switch
    {
        "eq" => Expression.Equal(left, right),
        "gt" => Expression.GreaterThan(left, right),
        "gte" => Expression.GreaterThanOrEqual(left, right),
        "lt" => Expression.LessThan(left, right),
        "lte" => Expression.LessThanOrEqual(left, right),
        _ => throw new InvalidOperationException($"operator '{op}' not allowed"),
    };

    private static readonly MethodInfo ToLower = typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;
    private static readonly MethodInfo StringContains = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;

    private static Expression ContainsIgnoreCase(Expression column, string value) =>
        Expression.AndAlso(
            Expression.NotEqual(column, Expression.Constant(null, typeof(string))),
            Expression.Call(Expression.Call(column, ToLower), StringContains, Expression.Constant(value.ToLowerInvariant())));

    private static Expression Constant(object value, Type type) => Expression.Constant(value, type);

    private static Expression Box(Expression e) => Expression.Convert(e, typeof(object));

    private ResultColumn Describe(SecureQuery q, string path)
    {
        var f = data.Schema.Resolve(q.Entity, path)!;
        var text = data.Schema.Text;
        var ctx = q.Context;
        var label = f.Hops.Count == 0
            ? text.L(f.Field.Label, ctx)
            : $"{text.L(f.Hops[^1].Relation.Label, ctx)}: {text.L(f.Field.Label, ctx)}";
        return new ResultColumn(path, label, f.Field.Type.ToString().ToLowerInvariant());
    }

    /// <summary>Parses runtime arguments <c>{"name": {"from": "...", "to": "..."}}</c>.</summary>
    public static Dictionary<string, DateRange> ParseArgs(JsonElement? args)
    {
        var result = new Dictionary<string, DateRange>();
        if (args is not { ValueKind: JsonValueKind.Object } a) return result;
        foreach (var p in a.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Object) continue;
            if (p.Value.TryGetProperty("from", out var from) && p.Value.TryGetProperty("to", out var to)
                && DateValue.TryParse(from, out var f) && f is DateValue.Literal lf
                && DateValue.TryParse(to, out var t) && t is DateValue.Literal lt && lf.Date <= lt.Date)
                result[p.Name] = new DateRange(lf.Date, lt.Date);
        }
        return result;
    }
}
