using System.Linq.Expressions;

namespace Alive.Core.Data;

/// <summary>Non-generic helpers that compose <see cref="Queryable"/> calls on an untyped <see cref="IQueryable"/>.</summary>
internal static class Queryables
{
    public static IQueryable Where(IQueryable source, LambdaExpression predicate) =>
        Call(source, nameof(Queryable.Where), [source.ElementType], predicate);

    public static IQueryable Select(IQueryable source, LambdaExpression selector) =>
        Call(source, nameof(Queryable.Select), [source.ElementType, selector.ReturnType], selector);

    public static IQueryable OrderBy(IQueryable source, LambdaExpression key, bool descending) =>
        Call(source, descending ? nameof(Queryable.OrderByDescending) : nameof(Queryable.OrderBy),
            [source.ElementType, key.ReturnType], key);

    public static IQueryable GroupBy(IQueryable source, LambdaExpression key) =>
        Call(source, nameof(Queryable.GroupBy), [source.ElementType, key.ReturnType], key);

    public static IQueryable Take(IQueryable source, int count) =>
        source.Provider.CreateQuery(Expression.Call(typeof(Queryable), nameof(Queryable.Take),
            [source.ElementType], source.Expression, Expression.Constant(count)));

    private static IQueryable Call(IQueryable source, string method, Type[] typeArgs, LambdaExpression lambda) =>
        source.Provider.CreateQuery(Expression.Call(typeof(Queryable), method, typeArgs,
            source.Expression, Expression.Quote(lambda)));
}
