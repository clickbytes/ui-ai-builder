using System.Text.Json;
using System.Text.Json.Serialization;
using Alive.Core.Access;
using Alive.Core.Data;

using Alive.Core.Tiles;

namespace Alive.Core.Forms;

/// <summary>A form owned by one user (draft or saved, like tiles).</summary>
public sealed record SavedForm(int Id, int OwnerUserId, FormSpec Spec, TileState State, DateTimeOffset CreatedAt, int Uses);

/// <summary>Thread-safe store of forms, private to their owners, optionally persisted to a JSON file (forms.json).</summary>
public sealed class FormStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<int, SavedForm> _forms = [];
    private readonly string? _file;
    private int _next = 1;

    public FormStore(string? file = null)
    {
        _file = file;
        if (_file is not null && File.Exists(_file))
        {
            var loaded = JsonSerializer.Deserialize<List<SavedForm>>(File.ReadAllText(_file), FormSpec.Json) ?? [];
            foreach (var form in loaded) _forms[form.Id] = form;
            _next = _forms.Count == 0 ? 1 : _forms.Keys.Max() + 1;
        }
    }

    public SavedForm Add(UserContext owner, FormSpec spec, TileState state, DateTimeOffset now)
    {
        lock (_lock)
        {
            var form = new SavedForm(_next++, owner.UserId, spec, state, now, 0);
            _forms[form.Id] = form;
            Persist();
            return form;
        }
    }

    /// <summary>The form when the user owns it; null otherwise, so other users do not learn it exists.</summary>
    public SavedForm? Find(int id, UserContext ctx)
    {
        lock (_lock)
        {
            return _forms.TryGetValue(id, out var form) && form.OwnerUserId == ctx.UserId ? form : null;
        }
    }

    public IReadOnlyList<SavedForm> ForOwner(UserContext ctx)
    {
        lock (_lock)
        {
            return _forms.Values.Where(t => t.OwnerUserId == ctx.UserId).OrderBy(t => t.Id).ToList();
        }
    }

    /// <summary>Changes a form the user owns; throws <see cref="NotFoundException"/> otherwise.</summary>
    public SavedForm Update(int id, UserContext ctx, Func<SavedForm, SavedForm> change)
    {
        lock (_lock)
        {
            var form = Owned(id, ctx);
            var updated = change(form) with { Id = form.Id, OwnerUserId = form.OwnerUserId };
            _forms[id] = updated;
            Persist();
            return updated;
        }
    }

    /// <summary>Counts one use of a form the user owns.</summary>
    public SavedForm Used(int id, UserContext ctx) => Update(id, ctx, t => t with { Uses = t.Uses + 1 });

    public bool Remove(int id, UserContext ctx)
    {
        lock (_lock)
        {
            if (!_forms.TryGetValue(id, out var form) || form.OwnerUserId != ctx.UserId) return false;
            _forms.Remove(id);
            Persist();
            return true;
        }
    }

    private SavedForm Owned(int id, UserContext ctx) =>
        _forms.TryGetValue(id, out var form) && form.OwnerUserId == ctx.UserId
            ? form
            : throw new NotFoundException($"form {id}");

    private void Persist()
    {
        if (_file is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file))!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_forms.Values.OrderBy(t => t.Id), FormSpec.Json));
        File.Move(tmp, _file, overwrite: true);
    }
}
