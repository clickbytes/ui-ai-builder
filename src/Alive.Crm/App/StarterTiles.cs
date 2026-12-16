using System.Reflection;
using System.Text.Json;
using Alive.Core.Tiles;

namespace Alive.Crm.App;

/// <summary>
/// The tiles each user starts with (data in starter-tiles.json, reviewed like code). The host saves them
/// as the user's own tiles on first start, so the user can rename or delete them.
/// </summary>
public static class StarterTiles
{
    private sealed record Entry(string Login, List<TileSpec> Tiles);

    public static IReadOnlyList<(string Login, TileSpec Tile)> Load()
    {
        var entries = JsonSerializer.Deserialize<List<Entry>>(ReadResource(), TileSpec.Json)
            ?? throw new InvalidDataException("starter-tiles.json is empty");
        return entries.SelectMany(e => e.Tiles.Select(t => (e.Login, t))).ToList();
    }

    private static string ReadResource()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Alive.Crm.starter-tiles.json")
            ?? throw new InvalidOperationException("embedded starter-tiles.json missing");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
