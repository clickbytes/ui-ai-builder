using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Metadata;

namespace Alive.Core.Forms;

public sealed record AuditField(string Field, string Label, string? Old, string? New);

/// <summary>One changed row of one write: who, when, through which form, what.</summary>
public sealed record AuditEntry(
    DateTimeOffset At, int UserId, string? UserName, string? Form, string Entity, int Id, string Kind,
    IReadOnlyList<AuditField> Fields);

/// <summary>
/// The audit trail of writes (N9 of docs/FORMS-PLAN.md), kept in memory and optionally in a JSON file next to the
/// views. It stores the values of the write's diff, which holds only fields the writing role sees as Visible;
/// <see cref="Query"/> filters again for the reader, so a field masked or hidden for the reader is masked or omitted.
/// </summary>
public sealed class AuditLog(string? file, TimeProvider clock)
{
    public const int MaxEntries = 5000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _lock = new();
    private List<AuditEntry>? _entries;

    private List<AuditEntry> Entries => _entries ??= Load();

    private List<AuditEntry> Load()
    {
        try
        {
            if (file is not null && File.Exists(file))
                return JsonSerializer.Deserialize<List<AuditEntry>>(File.ReadAllText(file), Json) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return [];
    }

    /// <summary>Records every row of a successful write.</summary>
    public void Record(WriteResult result, UserContext ctx, string? form)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var row in result.Diff.Rows.Where(r => r.Id is not null))
                Entries.Add(new AuditEntry(now, ctx.UserId, ctx.DisplayName, form, row.Entity, row.Id!.Value, row.Kind,
                    row.Fields.Select(f => new AuditField(f.Field, f.Label, f.Old, f.New)).ToList()));
            if (Entries.Count > MaxEntries) Entries.RemoveRange(0, Entries.Count - MaxEntries);
            Save();
        }
    }

    private void Save()
    {
        if (file is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Entries, Json));
            File.Move(tmp, file, overwrite: true);
        }
        catch (IOException) { }
    }

    /// <summary>
    /// Newest first, at most <paramref name="max"/>. Values are shown as the reader may see them: a field masked for
    /// the reader's role shows its mask, a hidden or unreadable one is left out.
    /// </summary>
    public IReadOnlyList<AuditEntry> Query(string entity, int id, EntityMeta meta, AccessPolicy acl, UserContext reader, int max = 50)
    {
        List<AuditEntry> mine;
        lock (_lock) mine = Entries.Where(e => e.Entity == entity && e.Id == id).ToList();
        mine.Reverse();
        return mine.Take(max).Select(e => e with { Fields = e.Fields.Select(f => For(f, meta, acl, reader)).OfType<AuditField>().ToList() }).ToList();
    }

    private static AuditField? For(AuditField f, EntityMeta meta, AccessPolicy acl, UserContext reader)
    {
        switch (acl.Column(reader.Role, meta.Name, f.Field))
        {
            case ColumnRule.Visible: return f;
            case ColumnRule.Masked:
                var mask = meta.Field(f.Field)?.MaskValue;
                return f with { Old = f.Old is null ? null : mask, New = f.New is null ? null : mask };
            default: return null;
        }
    }
}
