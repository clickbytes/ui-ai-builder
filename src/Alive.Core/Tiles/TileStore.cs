using System.Text.Json;
using System.Text.Json.Serialization;
using Alive.Core.Access;
using Alive.Core.Data;

namespace Alive.Core.Tiles;

/// <summary>Draft: made by the copilot, not on the board yet. Saved: on the owner's board.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TileState>))]
public enum TileState { Draft, Saved }

/// <summary>A tile owned by one user.</summary>
public sealed record SavedTile(int Id, int OwnerUserId, TileSpec Spec, TileState State, DateTimeOffset CreatedAt, int Uses);

/// <summary>Thread-safe store of tiles, private to their owners, optionally persisted to a JSON file after each change.</summary>
public sealed class TileStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<int, SavedTile> _tiles = [];
    private readonly string? _file;
    private int _next = 1;

    public TileStore(string? file = null)
    {
        _file = file;
        if (_file is not null && File.Exists(_file))
        {
            var loaded = JsonSerializer.Deserialize<List<SavedTile>>(File.ReadAllText(_file), TileSpec.Json) ?? [];
            foreach (var tile in loaded) _tiles[tile.Id] = tile;
            _next = _tiles.Count == 0 ? 1 : _tiles.Keys.Max() + 1;
        }
    }

    public SavedTile Add(UserContext owner, TileSpec spec, TileState state, DateTimeOffset now)
    {
        lock (_lock)
        {
            var tile = new SavedTile(_next++, owner.UserId, spec, state, now, 0);
            _tiles[tile.Id] = tile;
            Persist();
            return tile;
        }
    }

    /// <summary>The tile when the user owns it; null otherwise, so other users do not learn it exists.</summary>
    public SavedTile? Find(int id, UserContext ctx)
    {
        lock (_lock)
        {
            return _tiles.TryGetValue(id, out var tile) && tile.OwnerUserId == ctx.UserId ? tile : null;
        }
    }

    public IReadOnlyList<SavedTile> ForOwner(UserContext ctx)
    {
        lock (_lock)
        {
            return _tiles.Values.Where(t => t.OwnerUserId == ctx.UserId).OrderBy(t => t.Id).ToList();
        }
    }

    /// <summary>Changes a tile the user owns; throws <see cref="NotFoundException"/> otherwise.</summary>
    public SavedTile Update(int id, UserContext ctx, Func<SavedTile, SavedTile> change)
    {
        lock (_lock)
        {
            var tile = Owned(id, ctx);
            var updated = change(tile) with { Id = tile.Id, OwnerUserId = tile.OwnerUserId };
            _tiles[id] = updated;
            Persist();
            return updated;
        }
    }

    /// <summary>Counts one use of a tile the user owns.</summary>
    public SavedTile Used(int id, UserContext ctx) => Update(id, ctx, t => t with { Uses = t.Uses + 1 });

    public bool Remove(int id, UserContext ctx)
    {
        lock (_lock)
        {
            if (!_tiles.TryGetValue(id, out var tile) || tile.OwnerUserId != ctx.UserId) return false;
            _tiles.Remove(id);
            Persist();
            return true;
        }
    }

    private SavedTile Owned(int id, UserContext ctx) =>
        _tiles.TryGetValue(id, out var tile) && tile.OwnerUserId == ctx.UserId
            ? tile
            : throw new NotFoundException($"tile {id}");

    private void Persist()
    {
        if (_file is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file))!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_tiles.Values.OrderBy(t => t.Id), TileSpec.Json));
        File.Move(tmp, _file, overwrite: true);
    }
}
