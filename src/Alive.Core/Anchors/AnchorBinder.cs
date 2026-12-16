using System.Linq.Expressions;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Metadata;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Core.Anchors;

/// <summary>
/// Binds the rows an anchored request names. The client sends row ids; each one is reopened through
/// <see cref="SecureDataSource"/> for the user, so the row scope applies, and a row the user cannot see is a
/// <see cref="NotFoundException"/>. Only the returned context carries the rows: <c>$row</c> and <c>$rows</c> read them from there.
/// </summary>
public sealed class AnchorBinder(SecureDataSource data)
{
    public const int MaxRows = 50;
    public const int MaxLabel = 60;

    /// <summary>
    /// Returns <paramref name="ctx"/> with the rows bound. The label is set for a single row only: the first text
    /// field the user may see, read through the secure query, so masking applies.
    /// </summary>
    public UserContext Bind(UserContext ctx, string entity, IReadOnlyList<int> rowIds)
    {
        var meta = data.Schema.Find(entity) ?? throw new AccessDeniedException($"unknown source '{entity}'");
        var ids = rowIds.Distinct().ToList();
        if (ids.Count is < 1 or > MaxRows)
            throw new SpecRejectedException([Localizer.Pick(ctx,
                $"wiązanie wierszy: od 1 do {MaxRows} identyfikatorów",
                $"row binding: from 1 to {MaxRows} ids")]);

        var q = data.Open(meta.Name, ctx);
        var labelField = ids.Count == 1 ? FirstText(q.Entity, ctx) : null;

        var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(int)],
            Expression.Constant(ids.ToArray()), q.Key);
        var cells = new List<Expression> { Expression.Convert(q.Key, typeof(object)) };
        if (labelField is not null) cells.Add(Expression.Convert(q.Column(labelField.Name), typeof(object)));
        var projection = Expression.Lambda(Expression.NewArrayInit(typeof(object), cells), q.Row);
        var rows = Queryables.Where(q.Rows, Expression.Lambda(contains, q.Row));

        var visible = new HashSet<int>();
        string? label = null;
        foreach (object?[] values in Queryables.Select(rows, projection))
        {
            visible.Add((int)values[0]!);
            if (values.Length > 1) label = Short(values[1] as string);
        }

        var hidden = ids.Where(id => !visible.Contains(id)).ToList();
        if (hidden.Count > 0) throw new NotFoundException($"{meta.Name} #{hidden[0]}");

        return ctx with { Rows = new BoundRows(meta.Name, ids, label) };
    }

    /// <summary>The first text field of the entity the role may see (a masked field counts: it shows its mask).</summary>
    private FieldMeta? FirstText(EntityMeta entity, UserContext ctx) =>
        entity.Fields.FirstOrDefault(f =>
            f.Type == FieldType.Text && data.Acl.Column(ctx.Role, entity.Name, f.Name) != ColumnRule.Hidden);

    private static string? Short(string? text)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length > MaxLabel ? t[..MaxLabel] + "…" : t;
    }
}
