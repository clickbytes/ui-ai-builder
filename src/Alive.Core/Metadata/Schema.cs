namespace Alive.Core.Metadata;

/// <summary>Value type of a field as the framework sees it (not the CLR type).</summary>
public enum FieldType { Text, Number, Date, Enum, Bool }

public sealed record EnumValue(string Value, string Label);

/// <summary>
/// A field of an entity. <see cref="Name"/> is the name used in specs (camelCase),
/// <see cref="Property"/> the CLR property it reads.
/// </summary>
public sealed record FieldMeta(
    string Name,
    string Label,
    FieldType Type,
    string Property,
    IReadOnlyList<EnumValue>? Values = null,
    string? Sensitivity = null,
    string? MaskValue = null,
    bool Translated = false,
    string? Lookup = null,
    string? Compute = null,
    bool Internal = false)
{
    public bool IsTextual => Type is FieldType.Text or FieldType.Enum;

    // Lookup: the target entity of a foreign-key field (an int id, e.g. contacts.customerId -> customers); forms show a
    // search box and a write must point at a row the user may read. Compute: a form expression (JSON) that quick-create
    // forms use as the field's computed value (e.g. absence days). Internal: set by the system, left out of quick-create
    // forms (e.g. an absence's status).
}

/// <summary>A navigation from one entity to another, e.g. Absence.employee -> Employee.</summary>
public sealed record RelationMeta(string Name, string Label, string Target, string Navigation);

/// <summary>
/// The inverse of a relation: the rows of <see cref="Target"/> whose <see cref="ForeignKey"/> (CLR property, an int id)
/// points at this row, e.g. customers.contacts -> contacts via CustomerId. Used by forms to edit 1:N parts.
/// </summary>
public sealed record ChildMeta(string Name, string Label, string Target, string ForeignKey);

/// <summary>An entity with an "from-to" period; enables the <c>period overlaps</c> filter.</summary>
public sealed record PeriodMeta(string From, string To);

public sealed record EntityMeta
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    public required Type ClrType { get; init; }
    public required IReadOnlyList<FieldMeta> Fields { get; init; }
    public IReadOnlyList<RelationMeta> Relations { get; init; } = [];

    /// <summary>Inverse (1:N) relations, e.g. a customer's contacts.</summary>
    public IReadOnlyList<ChildMeta> Children { get; init; } = [];

    /// <summary>CLR int property bumped on every write (optimistic concurrency); null = not versioned.</summary>
    public string? VersionProperty { get; init; }

    /// <summary>CLR path to the id of the employee who owns a row (row scope "self", masking exception).</summary>
    public string? OwnerPath { get; init; }

    /// <summary>CLR path to the id of the department a row belongs to (row scope "department").</summary>
    public string? DepartmentPath { get; init; }

    /// <summary>CLR property with the row's primary key, returned to the UI for actions.</summary>
    public string KeyProperty { get; init; } = "Id";

    public PeriodMeta? Period { get; init; }

    /// <summary>The field that names a row (lookups, record cards); null = the first text field, else the id.</summary>
    public string? Display { get; init; }

    /// <summary>A field path shown under the name in lookups, e.g. <c>customer.name</c> for a contact.</summary>
    public string? Detail { get; init; }

    /// <summary>The naming field: <see cref="Display"/>, else the first text field, else <c>id</c>.</summary>
    public string DisplayField => Display ?? Fields.FirstOrDefault(f => f.Type == FieldType.Text)?.Name ?? "id";

    public FieldMeta? Field(string name) => Fields.FirstOrDefault(f => f.Name == name);
    public RelationMeta? Relation(string name) => Relations.FirstOrDefault(r => r.Name == name);
    public ChildMeta? Child(string name) => Children.FirstOrDefault(c => c.Name == name);
}

/// <summary>The data model the framework may compose views from.</summary>
public sealed class DataSchema
{
    private readonly Dictionary<string, EntityMeta> _entities;

    public DataSchema(IEnumerable<EntityMeta> entities, Text.Localizer? text = null)
    {
        _entities = entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        Text = text ?? Alive.Core.Text.Localizer.Polish;
    }

    /// <summary>English versions of labels (keyed by the Polish label); see <see cref="Text.Localizer"/>.</summary>
    public Text.Localizer Text { get; }

    public IReadOnlyCollection<EntityMeta> Entities => _entities.Values;

    public EntityMeta? Find(string name) => _entities.GetValueOrDefault(name);

    public EntityMeta Get(string name) =>
        Find(name) ?? throw new InvalidOperationException($"unknown entity '{name}'");

    /// <summary>
    /// Resolves a field path such as <c>type</c> or <c>employee.fullName</c>.
    /// Returns null when any segment is unknown.
    /// </summary>
    public ResolvedField? Resolve(EntityMeta root, string path)
    {
        var segments = path.Split('.');
        var entity = root;
        var hops = new List<(RelationMeta Relation, EntityMeta Target)>();
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var rel = entity.Relation(segments[i]);
            if (rel is null) return null;
            var target = Find(rel.Target);
            if (target is null) return null;
            hops.Add((rel, target));
            entity = target;
        }
        var field = entity.Field(segments[^1]);
        return field is null ? null : new ResolvedField(path, root, entity, field, hops);
    }

    /// <summary>
    /// Drift check: every field, relation, owner and department path must exist on the CLR types.
    /// Returns the list of problems (empty when the schema matches the code).
    /// </summary>
    public IReadOnlyList<string> CheckDrift()
    {
        var problems = new List<string>();
        foreach (var e in Entities)
        {
            foreach (var f in e.Fields)
                if (PropertyPath.Find(e.ClrType, f.Property) is null)
                    problems.Add($"{e.Name}.{f.Name}: no property '{f.Property}' on {e.ClrType.Name}");
            foreach (var r in e.Relations)
            {
                if (Find(r.Target) is null) problems.Add($"{e.Name}.{r.Name}: unknown target '{r.Target}'");
                if (PropertyPath.Find(e.ClrType, r.Navigation) is null)
                    problems.Add($"{e.Name}.{r.Name}: no navigation '{r.Navigation}'");
            }
            foreach (var c in e.Children)
            {
                if (Find(c.Target) is not { } target) problems.Add($"{e.Name}.{c.Name}: unknown child target '{c.Target}'");
                else if (PropertyPath.Find(target.ClrType, c.ForeignKey) is not { } fk || (fk != typeof(int) && fk != typeof(int?)))
                    problems.Add($"{e.Name}.{c.Name}: no int foreign key '{c.ForeignKey}' on {target.ClrType.Name}");
            }
            if (e.VersionProperty is { } v && PropertyPath.Find(e.ClrType, v) != typeof(int))
                problems.Add($"{e.Name}: version property '{v}' is not an int");
            foreach (var p in new[] { e.OwnerPath, e.DepartmentPath, e.KeyProperty })
                if (p is not null && PropertyPath.Find(e.ClrType, p) is null)
                    problems.Add($"{e.Name}: no property path '{p}'");
            if (e.Period is { } period)
                foreach (var n in new[] { period.From, period.To })
                    if (e.Field(n) is not { Type: FieldType.Date })
                        problems.Add($"{e.Name}: period field '{n}' is not a date field");
            foreach (var f in e.Fields.Where(f => f.Lookup is not null))
                if (Find(f.Lookup!) is null || f.Type != FieldType.Number)
                    problems.Add($"{e.Name}.{f.Name}: a lookup must be a number field pointing at a known entity");
            foreach (var p in new[] { e.Display, e.Detail })
                if (p is not null && Resolve(e, p) is null) problems.Add($"{e.Name}: no field path '{p}'");
            foreach (var f in e.Fields.Where(f => f.Type == FieldType.Enum))
                if (f.Values is not { Count: > 0 })
                    problems.Add($"{e.Name}.{f.Name}: enum without values");
        }
        return problems;
    }
}

/// <summary>A field path resolved against the schema, with the relations it crosses.</summary>
public sealed record ResolvedField(
    string Path,
    EntityMeta Root,
    EntityMeta Owner,
    FieldMeta Field,
    IReadOnlyList<(RelationMeta Relation, EntityMeta Target)> Hops)
{
    /// <summary>CLR path from the root entity, e.g. <c>Employee.FullName</c>.</summary>
    public string ClrPath => string.Join('.', Hops.Select(h => h.Relation.Navigation).Append(Field.Property));

    /// <summary>CLR path prefix from the root to the entity that owns the field.</summary>
    public string NavigationPrefix => string.Join('.', Hops.Select(h => h.Relation.Navigation));
}

internal static class PropertyPath
{
    public static Type? Find(Type type, string path)
    {
        var current = type;
        foreach (var segment in path.Split('.'))
        {
            var prop = current.GetProperty(segment);
            if (prop is null) return null;
            current = prop.PropertyType;
        }
        return current;
    }
}
