using System.Text.Json;
using System.Text.Json.Serialization;
using Alive.Core.Specs;

namespace Alive.Core.Views;

/// <summary>Draft: made by the copilot, not in the menu yet. Saved: in the owner's menu.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ViewState>))]
public enum ViewState { Draft, Saved }

/// <summary>A live view owned by one user.</summary>
public sealed record SavedView
{
    public required int Id { get; init; }
    public required int OwnerUserId { get; init; }
    public required string Intent { get; init; }
    public required ViewSpec Spec { get; init; }
    public ViewState State { get; init; } = ViewState.Draft;
    public int Uses { get; init; }
    public string Planner { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
}

public interface IViewStore
{
    SavedView Add(int ownerUserId, string intent, ViewSpec spec, string planner, DateTimeOffset now);
    SavedView? Get(int id);
    IReadOnlyList<SavedView> ForOwner(int ownerUserId);
    SavedView Update(int id, Func<SavedView, SavedView> change);
    bool Remove(int id);
}

/// <summary>Thread-safe in-memory store, optionally persisted to a JSON file after each change.</summary>
public sealed class ViewStore : IViewStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<int, SavedView> _views = [];
    private readonly string? _file;
    private int _next = 1;

    public ViewStore(string? file = null)
    {
        _file = file;
        if (_file is not null && File.Exists(_file))
        {
            var loaded = JsonSerializer.Deserialize<List<SavedView>>(File.ReadAllText(_file), ViewSpec.Json) ?? [];
            foreach (var v in loaded) _views[v.Id] = v;
            _next = _views.Count == 0 ? 1 : _views.Keys.Max() + 1;
        }
    }

    public SavedView Add(int ownerUserId, string intent, ViewSpec spec, string planner, DateTimeOffset now)
    {
        lock (_lock)
        {
            var v = new SavedView { Id = _next++, OwnerUserId = ownerUserId, Intent = intent, Spec = spec, Planner = planner, CreatedAt = now };
            _views[v.Id] = v;
            Persist();
            return v;
        }
    }

    public SavedView? Get(int id) { lock (_lock) return _views.GetValueOrDefault(id); }

    public IReadOnlyList<SavedView> ForOwner(int ownerUserId)
    {
        lock (_lock) return _views.Values.Where(v => v.OwnerUserId == ownerUserId).OrderBy(v => v.Id).ToList();
    }

    public SavedView Update(int id, Func<SavedView, SavedView> change)
    {
        lock (_lock)
        {
            var v = _views.GetValueOrDefault(id) ?? throw new KeyNotFoundException($"view {id}");
            var updated = change(v) with { Id = v.Id, OwnerUserId = v.OwnerUserId };
            _views[id] = updated;
            Persist();
            return updated;
        }
    }

    public bool Remove(int id)
    {
        lock (_lock)
        {
            var removed = _views.Remove(id);
            if (removed) Persist();
            return removed;
        }
    }

    private void Persist()
    {
        if (_file is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file))!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_views.Values.OrderBy(v => v.Id), ViewSpec.Json));
        File.Move(tmp, _file, overwrite: true);
    }
}
