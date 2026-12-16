using System.Text.Json;
using System.Text.Json.Serialization;
using Alive.Core.Metadata;

namespace Alive.Core.Access;

/// <summary>Which rows of an entity a role may touch.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RowScope>))]
public enum RowScope { None, Self, Department, All }

/// <summary>
/// What a role sees of a column. <c>Masked</c>: the value is replaced by the field's mask value,
/// except on rows the user owns. <c>Hidden</c>: the column does not exist for the role.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ColumnRule>))]
public enum ColumnRule { Visible, Masked, Hidden }

[JsonConverter(typeof(JsonStringEnumConverter<Operation>))]
public enum Operation { Read, Create, Update }

/// <summary>A role's rights on one entity.</summary>
public sealed record EntityGrant
{
    public required string Entity { get; init; }

    /// <summary>Row scope for reading.</summary>
    public RowScope Read { get; init; } = RowScope.None;

    /// <summary>Row scope for creating rows (checked against the new row).</summary>
    public RowScope Create { get; init; } = RowScope.None;

    /// <summary>Row scope for updating rows.</summary>
    public RowScope Update { get; init; } = RowScope.None;

    public ColumnRule DefaultColumn { get; init; } = ColumnRule.Visible;
    public Dictionary<string, ColumnRule> Columns { get; init; } = [];

    public RowScope Scope(Operation op) => op switch
    {
        Operation.Read => Read,
        Operation.Create => Create,
        Operation.Update => Update,
        _ => RowScope.None,
    };

    public ColumnRule Column(string field) => Columns.TryGetValue(field, out var r) ? r : DefaultColumn;
}

public sealed record RoleDefinition
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public List<EntityGrant> Grants { get; init; } = [];

    /// <summary>May users of this role build their own views with the copilot.</summary>
    public bool CanComposeViews { get; init; } = true;

    /// <summary>
    /// Actions of the action catalog the role may run, with the row scope of their targets
    /// (e.g. "sendEmail": "Department" = may email people of the own department). Missing = not allowed.
    /// </summary>
    public Dictionary<string, RowScope> Actions { get; init; } = [];
}

/// <summary>The ACL: roles and their grants. Data, not code; loaded from JSON.</summary>
public sealed class AccessPolicy
{
    private readonly Dictionary<string, RoleDefinition> _roles;

    public AccessPolicy(IEnumerable<RoleDefinition> roles)
    {
        _roles = roles.ToDictionary(r => r.Name, StringComparer.Ordinal);
    }

    public IReadOnlyCollection<RoleDefinition> Roles => _roles.Values;

    public RoleDefinition? Role(string name) => _roles.GetValueOrDefault(name);

    /// <summary>The grant, or null when the role has none on the entity (fail closed).</summary>
    public EntityGrant? Grant(string role, string entity) =>
        Role(role)?.Grants.FirstOrDefault(g => g.Entity == entity);

    public RowScope Scope(string role, string entity, Operation op) =>
        Grant(role, entity)?.Scope(op) ?? RowScope.None;

    public bool CanRead(string role, string entity) => Scope(role, entity, Operation.Read) != RowScope.None;

    /// <summary>Row scope of an action's targets for the role; None when the action is not granted.</summary>
    public RowScope ActionScope(string role, string action) =>
        Role(role)?.Actions.GetValueOrDefault(action, RowScope.None) ?? RowScope.None;

    public ColumnRule Column(string role, string entity, string field) =>
        Grant(role, entity) is { } g && g.Read != RowScope.None ? g.Column(field) : ColumnRule.Hidden;

    /// <summary>
    /// Effective rule for a resolved field path: the strictest rule along the path.
    /// Crossing into an entity the role cannot read makes the field hidden.
    /// </summary>
    public ColumnRule Column(string role, ResolvedField field)
    {
        if (!CanRead(role, field.Root.Name)) return ColumnRule.Hidden;
        foreach (var (_, target) in field.Hops)
            if (!CanRead(role, target.Name)) return ColumnRule.Hidden;
        return Column(role, field.Owner.Name, field.Field.Name);
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static AccessPolicy FromJson(string json) =>
        new(JsonSerializer.Deserialize<AclDocument>(json, Json)?.Roles
            ?? throw new InvalidDataException("empty ACL document"));

    /// <summary>Consistency check of the ACL against the schema.</summary>
    public IReadOnlyList<string> Check(DataSchema schema)
    {
        var problems = new List<string>();
        foreach (var role in Roles)
            foreach (var g in role.Grants)
            {
                var e = schema.Find(g.Entity);
                if (e is null) { problems.Add($"{role.Name}: unknown entity '{g.Entity}'"); continue; }
                foreach (var (field, rule) in g.Columns)
                {
                    var f = e.Field(field);
                    if (f is null) problems.Add($"{role.Name}.{g.Entity}: unknown column '{field}'");
                    else if (rule == ColumnRule.Masked && (!f.IsTextual || f.MaskValue is null))
                        problems.Add($"{role.Name}.{g.Entity}.{field}: only text/enum fields with a mask value can be masked");
                }
                foreach (var op in new[] { Operation.Read, Operation.Create, Operation.Update })
                {
                    var s = g.Scope(op);
                    if (s == RowScope.Self && e.OwnerPath is null)
                        problems.Add($"{role.Name}.{g.Entity}: scope Self needs an owner path");
                    if (s == RowScope.Department && e.DepartmentPath is null)
                        problems.Add($"{role.Name}.{g.Entity}: scope Department needs a department path");
                }
            }
        return problems;
    }

    private sealed record AclDocument(List<RoleDefinition> Roles);
}
