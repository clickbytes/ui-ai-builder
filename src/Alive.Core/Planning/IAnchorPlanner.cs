using System.Text.Json;
using Alive.Core.Access;

namespace Alive.Core.Planning;

/// <summary>
/// The place the wand was clicked at, as the copilot sees it. <see cref="ScreenView"/>: the screen's view spec
/// (JSON); <see cref="RowLabel"/>: the bound row's label for row targets; <see cref="RowCount"/>: ticked rows.
/// <see cref="Dialog"/>: the item is a ribbon button that opens a dialog; <see cref="Target"/> is then the shape it
/// takes (banner, row panel or selection, see <see cref="Anchors.AnchorTargets.Shape"/>).
/// </summary>
public sealed record AnchorPlanContext(
    string Target,
    string Screen,
    string ScreenTitle,
    string Entity,
    JsonElement ScreenView,
    string? Field,
    string? RowLabel,
    int RowCount,
    bool Dialog = false);

/// <summary>
/// Turns a sentence said at a place into a raw tile spec for that place (row panel, row action, column badge,
/// banner, selection action, menu view). The server fixes the anchor itself and validates everything.
/// </summary>
public interface IAnchorPlanner
{
    string Name { get; }

    Task<JsonElement> PlanAnchorAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, AnchorPlanContext place, CancellationToken ct = default);
}
