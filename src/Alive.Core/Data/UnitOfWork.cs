using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Forms;
using Alive.Core.Metadata;
using Alive.Core.Text;

namespace Alive.Core.Data;

/// <summary>
/// The multi-entity write behind <see cref="SecureDataSource.Write"/> (N3 of docs/FORMS-PLAN.md).
/// Phase 1 checks everything and touches nothing; phase 2 applies the plan inside one write lock of the data
/// source (the checks run inside that lock too, so the version they compare cannot move before the apply);
/// phase 3 re-checks the scope of every touched row. Any failure after the first mutation restores the old state.
/// Deletes need the Update grant and an updatable row (there is no separate Delete operation in the ACL).
/// </summary>
internal sealed class UnitOfWork(SecureDataSource owner, IDataSource inner, DataSchema schema, AccessPolicy acl)
{
    private sealed class Planned
    {
        public required int Index { get; init; }
        public required RowChange Change { get; init; }
        public required EntityMeta Entity { get; init; }
        public required string Kind { get; init; }
        public object? Row { get; init; }
        public List<(FieldMeta Field, PropertyInfo Property, object? Value)> Sets { get; } = [];
        public List<DiffField> Fields { get; } = [];
        public bool NoOp => Kind == DiffKinds.Update && Fields.Count == 0;
    }

    public WriteResult Execute(WriteSet set, UserContext ctx, bool dryRun)
    {
        if (dryRun)
            return Result(Plan(set, ctx), ctx, new Dictionary<int, object>());

        WriteResult? result = null;
        inner.Transaction(() => result = Apply(Plan(set, ctx), ctx));
        return result!;
    }

    // ---------- phase 1 ----------

    private List<Planned> Plan(WriteSet set, UserContext ctx)
    {
        var plan = new List<Planned>();
        var touched = new HashSet<(string, int)>();
        for (var i = 0; i < set.Changes.Count; i++)
        {
            var c = set.Changes[i];
            var entity = schema.Find(c.Entity) ?? throw new AccessDeniedException($"unknown entity '{c.Entity}'");
            var kind = c.Delete ? DiffKinds.Delete : c.Id is null ? DiffKinds.Create : DiffKinds.Update;
            if (c.Delete && c.Id is null)
                throw Invalid($"{entity.Name}", Localizer.Pick(ctx, "usunięcie wymaga identyfikatora", "a delete needs an id"));

            var op = kind == DiffKinds.Create ? Operation.Create : Operation.Update;
            if (acl.Scope(ctx.Role, entity.Name, op) == RowScope.None)
                throw new AccessDeniedException($"role '{ctx.Role}' may not {(kind == DiffKinds.Create ? "create" : kind == DiffKinds.Delete ? "delete" : "update")} '{entity.Name}'");

            object? row = null;
            if (kind != DiffKinds.Create)
            {
                var id = c.Id!.Value;
                if (!touched.Add((entity.Name, id)))
                    throw Invalid(entity.Name, Localizer.Pick(ctx, $"wiersz #{id} występuje w zapisie dwa razy", $"row #{id} appears twice in the write"));
                row = inner.Find(entity.ClrType, id);
                if (row is null || !owner.Allows(entity.Name, Operation.Read, row, ctx))
                    throw new NotFoundException($"{entity.Name} #{id}");
                if (!owner.Allows(entity.Name, Operation.Update, row, ctx))
                    throw new AccessDeniedException($"role '{ctx.Role}' may not {(kind == DiffKinds.Delete ? "delete" : "update")} this '{entity.Name}' row");
            }

            var p = new Planned { Index = i, Change = c, Entity = entity, Kind = kind, Row = row };
            CheckParent(set, plan, p, ctx);

            if (kind != DiffKinds.Delete)
                foreach (var (name, json) in c.Fields)
                {
                    var field = entity.Field(name) ?? throw Invalid($"{entity.Name}.{name}", Localizer.Pick(ctx, "nieznane pole", "unknown field"));
                    if (field.Property == entity.KeyProperty || field.Property == entity.VersionProperty)
                        throw new AccessDeniedException($"'{entity.Name}.{name}' is the key or version and cannot be written");
                    if (acl.Column(ctx.Role, entity.Name, name) != ColumnRule.Visible)
                        throw new AccessDeniedException($"role '{ctx.Role}' may not write '{entity.Name}.{name}'");
                    var prop = entity.ClrType.GetProperty(field.Property);
                    if (prop is null || !prop.CanWrite)
                        throw Invalid($"{entity.Name}.{name}", Localizer.Pick(ctx, "pole tylko do odczytu", "the field is read-only"));
                    var value = Convert(entity, field, prop, json, ctx);
                    if (field.Lookup is { } lookup && value is int target) CheckLookup(entity, field, lookup, target, ctx);
                    p.Sets.Add((field, prop, value));
                }

            if (kind == DiffKinds.Update)
            {
                CheckVersion(p, ctx);   // may drop fields someone else already changed to the same value (merge)
                foreach (var (field, prop, value) in p.Sets)
                {
                    var old = prop.GetValue(row);
                    if (!Equals(old, value))
                        p.Fields.Add(new DiffField(field.Name, schema.Text.L(field.Label, ctx), Display(field, old, ctx), Display(field, value, ctx)));
                }
            }
            else if (kind == DiffKinds.Create)
            {
                foreach (var (field, _, value) in p.Sets)
                    p.Fields.Add(new DiffField(field.Name, schema.Text.L(field.Label, ctx), null, Display(field, value, ctx)));
            }
            else
            {
                CheckVersion(p, ctx);
                // only what the role may see: a delete must not leak masked or hidden columns
                foreach (var field in entity.Fields)
                {
                    if (field.Property == entity.KeyProperty || field.Property == entity.VersionProperty) continue;
                    if (acl.Column(ctx.Role, entity.Name, field.Name) != ColumnRule.Visible) continue;
                    var old = entity.ClrType.GetProperty(field.Property)?.GetValue(row);
                    if (Display(field, old, ctx) is { } shown)
                        p.Fields.Add(new DiffField(field.Name, schema.Text.L(field.Label, ctx), shown, null));
                }
            }
            plan.Add(p);
        }
        return plan;
    }

    /// <summary>A lookup (foreign key) may only point at a row of its entity that the user may read: never at a hidden one.</summary>
    private void CheckLookup(EntityMeta entity, FieldMeta field, string lookup, int id, UserContext ctx)
    {
        var target = schema.Get(lookup);
        var row = inner.Find(target.ClrType, id);
        if (row is null || !owner.Allows(target.Name, Operation.Read, row, ctx))
            throw Invalid($"{entity.Name}.{field.Name}", Localizer.Pick(ctx, $"nie ma takiego rekordu: {schema.Text.L(target.Label, ctx)} #{id}",
                $"no such record: {schema.Text.L(target.Label, ctx)} #{id}"));
    }

    /// <summary>ParentKey and ParentForeignKey: only a declared child relation to an earlier create or update may be written.</summary>
    private void CheckParent(WriteSet set, List<Planned> plan, Planned p, UserContext ctx)
    {
        var c = p.Change;
        if (c.ParentKey is null && c.ParentForeignKey is null) return;
        var path = p.Entity.Name;
        if (c.ParentKey is not { } pk || c.ParentForeignKey is not { } fk)
            throw Invalid(path, Localizer.Pick(ctx, "ParentKey i ParentForeignKey idą parą", "ParentKey and ParentForeignKey go together"));
        if (p.Kind != DiffKinds.Create)
            throw Invalid(path, Localizer.Pick(ctx, "rodzica można podać tylko przy tworzeniu", "a parent can be given only when creating"));
        if (pk < 0 || pk >= p.Index || plan[pk].Kind == DiffKinds.Delete)
            throw Invalid(path, Localizer.Pick(ctx, "ParentKey musi wskazywać wcześniejsze utworzenie lub zmianę", "ParentKey must point at an earlier create or update"));
        var parent = plan[pk].Entity;
        if (!parent.Children.Any(ch => ch.Target == p.Entity.Name && ch.ForeignKey == fk))
            throw Invalid(path, Localizer.Pick(ctx, $"'{fk}' nie jest kluczem obcym relacji podrzędnej '{parent.Name}'", $"'{fk}' is not a child foreign key of '{parent.Name}'"));
    }

    private void CheckVersion(Planned p, UserContext ctx)
    {
        if (p.Entity.VersionProperty is not { } vp) return;
        var current = (int)p.Entity.ClrType.GetProperty(vp)!.GetValue(p.Row)!;
        if (p.Change.Version == current) return;

        // Field-level merge: the user loaded the values in Original. A stale version is harmless when nobody changed
        // the fields this change touches (current == Original), or already changed them to the same new value.
        if (p.Change.Original is { } original && p.Kind == DiffKinds.Update)
        {
            var clashes = new List<ConflictField>();
            var keep = new List<(FieldMeta, PropertyInfo, object?)>();
            foreach (var set in p.Sets)
            {
                var cur = set.Property.GetValue(p.Row);
                if (Equals(cur, set.Value)) continue;                       // already there: drop silently
                if (original.TryGetValue(set.Field.Name, out var orig) && TryConvert(p.Entity, set.Field, set.Property, orig, ctx, out var origValue)
                    && Equals(cur, origValue))
                {
                    keep.Add(set);
                    continue;
                }
                clashes.Add(new ConflictField(set.Field.Name, schema.Text.L(set.Field.Label, ctx), Display(set.Field, set.Value, ctx), Display(set.Field, cur, ctx)));
            }
            if (clashes.Count > 0) throw new WriteConflictException(p.Entity.Name, p.Change.Id!.Value, clashes);
            p.Sets.Clear();
            p.Sets.AddRange(keep);
            return;
        }

        var fields = p.Sets.Select(s => new ConflictField(s.Field.Name, schema.Text.L(s.Field.Label, ctx),
            Display(s.Field, s.Value, ctx), Display(s.Field, s.Property.GetValue(p.Row), ctx))).ToList();
        throw new WriteConflictException(p.Entity.Name, p.Change.Id!.Value, fields);
    }

    private static FormValidationException Invalid(string path, string message) =>
        new([new FormError(path, message)]);

    private static bool TryConvert(EntityMeta entity, FieldMeta field, PropertyInfo prop, JsonElement json, UserContext ctx, out object? value)
    {
        try { value = Convert(entity, field, prop, json, ctx); return true; }
        catch (FormValidationException)
        {
            // an unrepresentable original (e.g. null for a required field) can still equal a null current value
            value = null;
            return json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
        }
    }

    private static object? Convert(EntityMeta entity, FieldMeta field, PropertyInfo prop, JsonElement json, UserContext ctx)
    {
        var path = $"{entity.Name}.{field.Name}";
        var type = prop.PropertyType;
        var underlying = Nullable.GetUnderlyingType(type);
        var target = underlying ?? type;

        if (json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            var nullable = underlying is not null ||
                (!type.IsValueType && new NullabilityInfoContext().Create(prop).WriteState == NullabilityState.Nullable);
            return nullable ? null : throw Invalid(path, Localizer.Pick(ctx, "wartość jest wymagana", "a value is required"));
        }

        string Bad(string pl, string en) => Localizer.Pick(ctx, pl, en);
        if (target == typeof(string))
        {
            if (json.ValueKind != JsonValueKind.String) throw Invalid(path, Bad("oczekiwano tekstu", "expected text"));
            var s = json.GetString()!;
            if (field.Type == FieldType.Enum && field.Values?.Any(v => v.Value == s) != true)
                throw Invalid(path, Bad("niedozwolona wartość", "not an allowed value"));
            return s;
        }
        if (target == typeof(int))
            return json.ValueKind == JsonValueKind.Number && json.TryGetInt32(out var i) ? i : throw Invalid(path, Bad("oczekiwano liczby całkowitej", "expected a whole number"));
        if (target == typeof(long))
            return json.ValueKind == JsonValueKind.Number && json.TryGetInt64(out var l) ? l : throw Invalid(path, Bad("oczekiwano liczby całkowitej", "expected a whole number"));
        if (target == typeof(decimal))
            return json.ValueKind == JsonValueKind.Number && json.TryGetDecimal(out var d) ? d : throw Invalid(path, Bad("oczekiwano liczby", "expected a number"));
        if (target == typeof(double))
            return json.ValueKind == JsonValueKind.Number && json.TryGetDouble(out var f) ? f : throw Invalid(path, Bad("oczekiwano liczby", "expected a number"));
        if (target == typeof(bool))
            return json.ValueKind is JsonValueKind.True or JsonValueKind.False ? json.GetBoolean() : throw Invalid(path, Bad("oczekiwano wartości logicznej", "expected true or false"));
        if (target == typeof(DateOnly))
            return json.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(json.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date : throw Invalid(path, Bad("oczekiwano daty RRRR-MM-DD", "expected a date YYYY-MM-DD"));
        throw Invalid(path, Bad("nieobsługiwany typ pola", "unsupported field type"));
    }

    private string? Display(FieldMeta field, object? value, UserContext ctx) => value switch
    {
        null => null,
        string s when field.Type == FieldType.Enum =>
            field.Values?.FirstOrDefault(v => v.Value == s) is { } ev ? schema.Text.L(ev.Label, ctx) : s,
        string s => s,
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        bool b => b ? Localizer.Pick(ctx, "tak", "yes") : Localizer.Pick(ctx, "nie", "no"),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    // ---------- phases 2 and 3 ----------

    private WriteResult Apply(List<Planned> plan, UserContext ctx)
    {
        var snapshots = new Dictionary<object, RowMemento>(ReferenceEqualityComparer.Instance);
        var created = new Dictionary<int, object>();
        var deleted = new List<(object Row, PropertyInfo Key, object? KeyValue)>();
        try
        {
            foreach (var p in plan)
            {
                var entity = p.Entity;
                switch (p.Kind)
                {
                    case DiffKinds.Update when p.NoOp:
                        break;
                    case DiffKinds.Update:
                        snapshots[p.Row!] = RowMemento.Take(p.Row!);
                        foreach (var (_, prop, value) in p.Sets) prop.SetValue(p.Row, value);
                        Bump(entity, p.Row!, null);
                        FixNavigations(entity, p.Row!);
                        break;
                    case DiffKinds.Delete:
                        break;   // deletes run last, after the scope re-check, so a failure never has to bring a row back
                    default:
                        var row = New(entity.ClrType);
                        foreach (var (_, prop, value) in p.Sets) prop.SetValue(row, value);
                        DefaultOwner(entity, row, ctx);
                        Bump(entity, row, 1);
                        if (p.Change.ParentKey is { } pk)
                        {
                            var parent = plan[pk].Kind == DiffKinds.Create ? created[pk] : plan[pk].Row!;
                            var parentKey = plan[pk].Entity.ClrType.GetProperty(plan[pk].Entity.KeyProperty)!.GetValue(parent);
                            var fk = entity.ClrType.GetProperty(p.Change.ParentForeignKey!)!;
                            fk.SetValue(row, System.Convert.ChangeType(parentKey, Nullable.GetUnderlyingType(fk.PropertyType) ?? fk.PropertyType));
                        }
                        FixNavigations(entity, row);
                        inner.Add(row);
                        created[p.Index] = row;
                        break;
                }
            }

            // phase 3: nothing may end up outside what the role may write
            foreach (var p in plan)
            {
                if (p.Kind == DiffKinds.Delete || p.NoOp) continue;
                var row = p.Kind == DiffKinds.Create ? created[p.Index] : p.Row!;
                var op = p.Kind == DiffKinds.Create ? Operation.Create : Operation.Update;
                if (!owner.Allows(p.Entity.Name, op, row, ctx))
                    throw new AccessDeniedException($"the write would leave '{p.Entity.Name}' row outside the scope of role '{ctx.Role}'");
            }

            foreach (var p in plan.Where(p => p.Kind == DiffKinds.Delete))
            {
                var key = p.Entity.ClrType.GetProperty(p.Entity.KeyProperty)!;
                deleted.Add((p.Row!, key, key.GetValue(p.Row)));
                inner.Remove(p.Row!);
            }
        }
        catch
        {
            Rollback(snapshots, created, deleted, plan);
            throw;
        }
        return Result(plan, ctx, created);
    }

    private void Rollback(Dictionary<object, RowMemento> snapshots, Dictionary<int, object> created,
        List<(object Row, PropertyInfo Key, object? KeyValue)> deleted, List<Planned> plan)
    {
        foreach (var m in snapshots.Values) m.Restore();
        foreach (var row in created.Values) inner.Remove(row);
        for (var i = deleted.Count - 1; i >= 0; i--)
        {
            var (row, key, keyValue) = deleted[i];
            inner.Add(row);          // only if a Remove failed halfway: assigns a new key and appends; the old key is put back
            key.SetValue(row, keyValue);
        }
    }

    private WriteResult Result(List<Planned> plan, UserContext ctx, Dictionary<int, object> created)
    {
        var rows = new List<DiffRow>();
        var ids = new Dictionary<int, int>();
        foreach (var p in plan)
        {
            int? id = p.Change.Id;
            if (p.Kind == DiffKinds.Create && created.TryGetValue(p.Index, out var row))
            {
                id = (int)p.Entity.ClrType.GetProperty(p.Entity.KeyProperty)!.GetValue(row)!;
                ids[p.Index] = id.Value;
            }
            if (p.NoOp) continue;
            rows.Add(new DiffRow(p.Entity.Name, schema.Text.L(p.Entity.Label, ctx), id, p.Kind, p.Fields));
        }
        return new WriteResult(new FormDiff(rows), ids);
    }

    private static object New(Type type)
    {
        var row = Activator.CreateInstance(type, nonPublic: true)!;
        foreach (var prop in type.GetProperties())   // `required string` members are not enforced at run time
            if (prop.PropertyType == typeof(string) && prop.CanWrite && prop.GetValue(row) is null)
                prop.SetValue(row, "");
        return row;
    }

    private static void Bump(EntityMeta entity, object row, int? to)
    {
        if (entity.VersionProperty is not { } vp) return;
        var prop = entity.ClrType.GetProperty(vp)!;
        prop.SetValue(row, to ?? (int)prop.GetValue(row)! + 1);
    }

    /// <summary>A created row in a Self or Department scope belongs to the creator unless the form set the owner.</summary>
    private void DefaultOwner(EntityMeta entity, object row, UserContext ctx)
    {
        void Default(string? path, int value)
        {
            if (path is null || path.Contains('.')) return;
            var prop = entity.ClrType.GetProperty(path);
            if (prop?.PropertyType == typeof(int) && (int)prop.GetValue(row)! == 0) prop.SetValue(row, value);
        }
        switch (acl.Scope(ctx.Role, entity.Name, Operation.Create))
        {
            case RowScope.Self: Default(entity.OwnerPath, ctx.EmployeeId); break;
            case RowScope.Department: Default(entity.DepartmentPath, ctx.DepartmentId); break;
        }
    }

    /// <summary>
    /// Keeps navigation properties in step with their foreign keys (a relation's navigation "Customer" and key
    /// "CustomerId"), so expressions over navigations, such as row scopes through a relation, see the new value.
    /// </summary>
    private void FixNavigations(EntityMeta entity, object row)
    {
        foreach (var rel in entity.Relations)
        {
            var nav = entity.ClrType.GetProperty(rel.Navigation);
            var fk = entity.ClrType.GetProperty(rel.Navigation + "Id");
            if (nav is null || fk is null || !nav.CanWrite) continue;
            if (fk.GetValue(row) is not int id || id == 0) continue;
            var target = inner.Find(nav.PropertyType, id);
            if (target is not null) nav.SetValue(row, target);
        }
    }
}

/// <summary>The writable property values of one row, to put back after a failed change.</summary>
internal sealed class RowMemento
{
    private readonly object _row;
    private readonly (PropertyInfo Property, object? Value)[] _values;

    private RowMemento(object row, (PropertyInfo, object?)[] values) { _row = row; _values = values; }

    public static RowMemento Take(object row) =>
        new(row, row.GetType().GetProperties().Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
            .Select(p => (p, p.GetValue(row))).ToArray());

    public void Restore()
    {
        foreach (var (property, value) in _values) property.SetValue(_row, value);
    }
}
