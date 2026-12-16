using Alive.Core.Access;

namespace Alive.Core.Tiles;

public sealed record ActionLogEntry(
    int Id,
    DateTimeOffset At,
    int UserId,
    string UserName,
    int TileId,
    string TileTitle,
    string Action,
    int Count,
    string Summary);

/// <summary>Thread-safe in-memory log of executed actions. Each user reads only their own entries.</summary>
public sealed class ActionLog(TimeProvider clock)
{
    private readonly Lock _lock = new();
    private readonly List<ActionLogEntry> _entries = [];
    private int _next = 1;

    public ActionLogEntry Add(UserContext ctx, int tileId, string tileTitle, string action, int count, string summary)
    {
        lock (_lock)
        {
            var entry = new ActionLogEntry(_next++, clock.GetUtcNow(), ctx.UserId, ctx.DisplayName,
                tileId, tileTitle, action, count, summary);
            _entries.Add(entry);
            return entry;
        }
    }

    /// <summary>The user's entries, newest first.</summary>
    public IReadOnlyList<ActionLogEntry> For(UserContext ctx)
    {
        lock (_lock) return Own(ctx).ToList();
    }

    /// <summary>The user's entries for one tile, newest first.</summary>
    public IReadOnlyList<ActionLogEntry> ForTile(int tileId, UserContext ctx)
    {
        lock (_lock) return Own(ctx).Where(e => e.TileId == tileId).ToList();
    }

    private IEnumerable<ActionLogEntry> Own(UserContext ctx) =>
        _entries.Where(e => e.UserId == ctx.UserId).OrderByDescending(e => e.Id);
}
