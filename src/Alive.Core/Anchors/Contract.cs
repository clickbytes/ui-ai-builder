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
    public const string Ribbon = "screen.ribbon";        // a button on the screen's command bar that opens a dialog

    public static readonly string[] All = [Board, Banner, RowDetail, RowAction, Column, Selection, Menu, Ribbon];

    /// <summary>
    /// The place whose rules an anchored item follows. A ribbon button takes the shape of its selection rule: with no
    /// rows it is like a banner tile (the screen's list), with one ticked row like a row panel ($row), with ticked rows
    /// like a selection action ($rows). Every other place is its own shape.
    /// </summary>
    public static string Shape(Anchor anchor) => anchor.Target != Ribbon ? anchor.Target : anchor.Selection switch
    {
        RibbonSelection.Single => RowDetail,
        RibbonSelection.Multiple => Selection,
        _ => Banner,
    };

    /// <summary>True when the item reads rows the server binds per request ($row or $rows).</summary>
    public static bool IsRowBound(Anchor? anchor) => anchor is not null && Shape(anchor) is RowDetail or RowAction or Selection;
}

/// <summary>
/// When a ribbon button is enabled, like an enable rule of a Dynamics command bar: <see cref="None"/> always (it works
/// on the list, or creates a record), <see cref="Single"/> with exactly one ticked row, <see cref="Multiple"/> with one
/// or more ticked rows.
/// </summary>
public static class RibbonSelection
{
    public const string None = "none";
    public const string Single = "single";
    public const string Multiple = "multiple";

    public static readonly string[] All = [None, Single, Multiple];
}

/// <summary>
/// Where an item lives. <see cref="ShowWhen"/>: conditions on the anchored row (at most 3); on a ribbon button, every
/// ticked row must meet them for the button to be enabled. <see cref="Selection"/>: ribbon buttons only
/// (<see cref="RibbonSelection"/>; null means none).
/// </summary>
public sealed record Anchor
{
    public required string Target { get; init; }
    public string? Screen { get; init; }
    public string? Field { get; init; }
    public string? Selection { get; init; }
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
/// <see cref="Fields"/>: for Column targets, fields that may carry badges; for the Ribbon, the selection rules the
/// screen allows (<see cref="RibbonSelection"/>: a list with rows offers all three, a summary only none).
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
