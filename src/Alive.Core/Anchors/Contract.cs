using Alive.Core.Access;
using Alive.Core.Specs;

namespace Alive.Core.Anchors;

// CONTRACT (lead-owned, docs/ANCHORS.md). An anchored item is a tile with an Anchor: it lives at a named
// place of the application (a row, a column, a screen banner, the menu) instead of the board. The place is
// declared by the application (IAnchorTargets); the copilot cannot invent places. Context is bound by the
// server: the client names a row, the server reopens it for the user and binds it (UserContext.Rows).

public static class AnchorTargets
{
    public const string Board = "board";
    public const string Banner = "screen.banner";        // mini-tiles above a list: sensor narrows the screen's view
    public const string RowDetail = "screen.row.detail"; // panel under a row: sensor joined to the row via $row
    public const string RowAction = "screen.row.action"; // the row's ⋯ menu: one action, face "action"
    public const string Column = "screen.column";        // a badge in each cell of a column: face "badge" + Badge rule
    public const string Selection = "screen.selection";  // toolbar for ticked rows: one-off action over $rows
    public const string Menu = "menu";                   // a saved view as a menu item

    public static readonly string[] All = [Board, Banner, RowDetail, RowAction, Column, Selection, Menu];
}

/// <summary>Where an item lives. <see cref="ShowWhen"/>: conditions on the anchored row (at most 3).</summary>
public sealed record Anchor
{
    public required string Target { get; init; }
    public string? Screen { get; init; }
    public string? Field { get; init; }
    public List<FilterSpec> ShowWhen { get; init; } = [];
}

/// <summary>
/// Rows bound by the server for this request (anchor context). Specs may use the number tokens
/// <c>"$row"</c> (single row) and <c>"$rows"</c> (the ticked rows, with op "in"); without bound rows they are refused.
/// </summary>
public sealed record BoundRows(string Entity, IReadOnlyList<int> Ids, string? Label = null)
{
    public int Id => Ids[0];
}

/// <summary>A badge shown in each cell of an anchored column. The first matching case wins; display-only.</summary>
public sealed record BadgeRule
{
    public List<BadgeCase> Cases { get; init; } = [];
}

/// <summary><see cref="When"/> uses view filter ops over the row's visible values. Tone: ok, warn, bad, info.</summary>
public sealed record BadgeCase
{
    public List<FilterSpec> When { get; init; } = [];
    public required string Tone { get; init; }
    public required string Text { get; init; }
    public string? TextEn { get; init; }

    public static readonly string[] Tones = ["ok", "warn", "bad", "info"];
}

/// <summary>The badge of one row of a list (rows without a matching case get none).</summary>
public sealed record BadgeValue(int RowId, string Tone, string Text);

/// <summary>
/// A place of a screen where items may be anchored. <see cref="Entity"/>: the screen's entity (the row entity).
/// <see cref="Fields"/>: for Column targets, fields that may carry badges.
/// </summary>
public sealed record AnchorSlot(string Target, string Screen, string Entity, IReadOnlyList<string> Fields);

/// <summary>The application's catalog of anchor places, and suggestions per place (user language).</summary>
public interface IAnchorTargets
{
    IReadOnlyList<AnchorSlot> For(string screen, UserContext ctx);
    AnchorSlot? Find(string target, string screen, UserContext ctx);

    /// <summary>Example sentences for the wand dialog at this place (by target and, for columns, the field's type).</summary>
    IReadOnlyList<string> Suggestions(AnchorSlot slot, string? field, UserContext ctx);
}
