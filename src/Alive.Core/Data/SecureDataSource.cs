using System.Linq.Expressions;
using Alive.Core.Access;
using Alive.Core.Metadata;

namespace Alive.Core.Data;

/// <summary>
/// The last line of defence, the counterpart of security-barrier views in a database.
/// Every read goes through <see cref="Open"/>: rows outside the role's scope are filtered
/// out before anything else sees them, hidden columns cannot be referenced and masked
/// columns come back masked, whatever the spec asked for and whether or not the
/// validator ran. Every write goes through <see cref="Create"/> or <see cref="Update{T}"/>.
/// </summary>
public sealed class SecureDataSource(IDataSource inner, DataSchema schema, AccessPolicy acl)
{
    public DataSchema Schema => schema;
    public AccessPolicy Acl => acl;

    public SecureQuery Open(string entityName, UserContext ctx)
    {
        var entity = schema.Find(entityName) ?? throw new AccessDeniedException($"unknown source '{entityName}'");
        var scope = acl.Scope(ctx.Role, entity.Name, Operation.Read);
        if (scope == RowScope.None)
            throw new AccessDeniedException($"role '{ctx.Role}' has no read access to '{entity.Name}'");

        var row = Expression.Parameter(entity.ClrType, "row");
        var source = inner.Set(entity.ClrType);
        var predicate = RowPredicate(entity, row, scope, ctx);
        if (predicate is not null)
            source = Queryables.Where(source, Expression.Lambda(predicate, row));
        return new SecureQuery(this, entity, row, source, ctx);
    }

    /// <summary>Checks that the role may perform <paramref name="op"/> on this concrete row.</summary>
    public bool Allows(string entityName, Operation op, object rowObject, UserContext ctx)
    {
        var entity = schema.Get(entityName);
        var scope = acl.Scope(ctx.Role, entity.Name, op);
        if (scope == RowScope.None) return false;
        var row = Expression.Parameter(entity.ClrType, "row");
        var predicate = RowPredicate(entity, row, scope, ctx);
        if (predicate is null) return true;
        return (bool)Expression.Lambda(predicate, row).Compile().DynamicInvoke(rowObject)!;
    }

    public void Create(string entityName, object row, UserContext ctx)
    {
        if (!Allows(entityName, Operation.Create, row, ctx))
            throw new AccessDeniedException($"role '{ctx.Role}' may not create this '{entityName}' row");
        inner.Add(row);
    }

    /// <summary>
    /// Updates a row the role can see and update. <paramref name="changedFields"/> must name
    /// every field the mutation touches; each must be visible to the role, and the row must stay
    /// inside the role's update scope afterwards.
    /// </summary>
    public T Update<T>(string entityName, int id, UserContext ctx, IReadOnlyList<string> changedFields, Action<T> mutation)
        where T : class
    {
        var entity = schema.Get(entityName);
        if (inner.Find(entity.ClrType, id) is not T row || !Allows(entityName, Operation.Read, row, ctx))
            throw new NotFoundException($"{entityName} #{id}");
        if (!Allows(entityName, Operation.Update, row, ctx))
            throw new AccessDeniedException($"role '{ctx.Role}' may not update this '{entityName}' row");
        foreach (var f in changedFields)
            if (acl.Column(ctx.Role, entity.Name, f) != ColumnRule.Visible)
                throw new AccessDeniedException($"role '{ctx.Role}' may not change '{entityName}.{f}'");

        var memento = RowMemento.Take(row);
        try
        {
            inner.Update(() =>
            {
                mutation(row);
            });
            if (!Allows(entityName, Operation.Update, row, ctx))
                throw new InvalidOperationException("update moved the row out of the role's scope");
        }
        catch
        {
            inner.Update(memento.Restore);   // a mutation that failed halfway leaves no trace
            throw;
        }
        return row;
    }

    /// <summary>
    /// Writes several rows of several entities as one unit: creates, updates and deletes under the role's grants and
    /// scopes, with optimistic concurrency, all or nothing. <paramref name="dryRun"/> checks and computes the diff
    /// without changing anything. See <see cref="UnitOfWork"/>.
    /// </summary>
public Forms.WriteResult Write(Forms.WriteSet set, UserContext ctx, bool dryRun = false, string? form = null)
    {
        var result = new UnitOfWork(this, inner, schema, acl).Execute(set, ctx, dryRun);
        if (!dryRun && result.Diff.Rows.Count > 0) { try { Written?.Invoke(result, ctx, form); } catch { } }
        return result;
    }

    /// <summary>
    /// Called after every successful, non-dry <see cref="Write"/> that changed something (the audit trail hooks in
    /// here). The diff holds only what the writing role may see. An exception from the sink is swallowed: the write
    /// has already happened.
    /// </summary>
    public Action<Forms.WriteResult, UserContext, string?>? Written { get; set; }

    /// <summary>The row's version (optimistic concurrency) when the user may read it and the entity is versioned.</summary>
    public int? VersionOf(string entityName, int id, UserContext ctx)
    {
        var entity = schema.Get(entityName);
        if (entity.VersionProperty is not { } vp || inner.Find(entity.ClrType, id) is not { } row || !Allows(entityName, Operation.Read, row, ctx))
            return null;
        return (int?)entity.ClrType.GetProperty(vp)!.GetValue(row);
    }

    internal Expression? RowPredicate(EntityMeta entity, ParameterExpression row, RowScope scope, UserContext ctx) =>
        scope switch
        {
            RowScope.All => null,
            RowScope.Self => entity.OwnerPath is { } p ? IdEquals(Paths.Member(row, p), ctx.EmployeeId) : Expression.Constant(false),
            RowScope.Department => entity.DepartmentPath is { } p ? IdEquals(Paths.Member(row, p), ctx.DepartmentId) : Expression.Constant(false),
            _ => Expression.Constant(false),
        };

    internal static Expression IdEquals(Expression member, int id) =>
        Expression.Equal(member, Expression.Constant(id, member.Type));
}

/// <summary>A row-filtered view of one entity for one user. Hands out only ACL-checked column expressions.</summary>
public sealed class SecureQuery
{
    private readonly SecureDataSource _owner;

    internal SecureQuery(SecureDataSource owner, EntityMeta entity, ParameterExpression row, IQueryable rows, UserContext ctx)
    {
        _owner = owner;
        Entity = entity;
        Row = row;
        Rows = rows;
        Context = ctx;
    }

    public EntityMeta Entity { get; }
    public UserContext Context { get; }
    internal ParameterExpression Row { get; }
    internal IQueryable Rows { get; }

    internal Expression Key => Paths.Member(Row, Entity.KeyProperty);

    /// <summary>
    /// The expression for a field path as the user may see it: masked when the ACL says so
    /// (except on rows the user owns). Hidden or unknown fields throw.
    /// </summary>
    internal Expression Column(string path)
    {
        var field = _owner.Schema.Resolve(Entity, path)
            ?? throw new AccessDeniedException($"unknown field '{path}' on '{Entity.Name}'");
        var rule = _owner.Acl.Column(Context.Role, field);
        if (rule == ColumnRule.Hidden)
            throw new AccessDeniedException($"field '{path}' is hidden for role '{Context.Role}'");

        var value = Paths.Member(Row, field.ClrPath);
        if (rule == ColumnRule.Visible) return value;

        var mask = Expression.Constant(field.Field.MaskValue, typeof(string));
        if (field.Owner.OwnerPath is not { } ownerPath) return mask;
        var ownerId = Paths.Member(Row, field.NavigationPrefix.Length == 0 ? ownerPath : $"{field.NavigationPrefix}.{ownerPath}");
        return Expression.Condition(SecureDataSource.IdEquals(ownerId, Context.EmployeeId), value, mask);
    }
}

public sealed class NotFoundException(string what) : Exception($"not found: {what}");

internal static class Paths
{
    public static Expression Member(Expression root, string path) =>
        path.Split('.').Aggregate(root, Expression.PropertyOrField);
}
