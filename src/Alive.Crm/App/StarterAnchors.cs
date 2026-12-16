using System.Reflection;
using System.Text.Json;
using Alive.Core.Tiles;

namespace Alive.Crm.App;

/// <summary>
/// The anchored items each user starts with (data in starter-anchors.json, reviewed like code): panels under rows,
/// badges on columns, banner tiles. The host saves them as the user's own tiles on first start, as for starter tiles,
/// so the user can rename or delete them. Anchored tiles do not appear on the board.
/// </summary>
public static class StarterAnchors
{
    private sealed record Entry(string Login, List<TileSpec> Tiles);

    public static IReadOnlyList<(string Login, TileSpec Tile)> Load()
    {
        var entries = JsonSerializer.Deserialize<List<Entry>>(ReadResource(), TileSpec.Json)
            ?? throw new InvalidDataException("starter-anchors.json is empty");
        return entries.SelectMany(e => e.Tiles.Select(t => (e.Login, t))).ToList();
    }

    private static string ReadResource()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Alive.Crm.starter-anchors.json")
            ?? throw new InvalidOperationException("embedded starter-anchors.json missing");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
