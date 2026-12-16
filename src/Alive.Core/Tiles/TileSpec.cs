using System.Text.Json;
using System.Text.Json.Serialization;
using Alive.Core.Access;
using Alive.Core.Query;
using Alive.Core.Specs;

namespace Alive.Core.Tiles;

// CONTRACT (lead-owned). A tile is a mini-app: SENSOR (a view spec) -> RULE (when it needs
// attention) -> ACTIONS (from the action catalog) -> FACE (how it shows on the board).
// Like a view spec it is data, composed by the copilot, checked by TileValidator, and run
// through the secure data layer. A person always clicks; the AI never executes an action.

public sealed record TileSpec
{
    public required string Title { get; init; }

    /// <summary>Optional English title for starter tiles; user tiles keep the user's own words.</summary>
    public string? TitleEn { get; init; }

    /// <summary>One of <see cref="TileIcons.All"/>.</summary>
    public string Icon { get; init; } = "chart";

    /// <summary>The sensor: which rows the tile watches (component "table" or "summary").</summary>
    public required ViewSpec View { get; init; }

    public TileRule Rule { get; init; } = new();
    public required TileFace Face { get; init; }
    public List<TileAction> Actions { get; init; } = [];

    /// <summary>0 shows, 1 proposes (one click per row), 2 batch with one confirmation. 3 (automatic) is not supported yet.</summary>
    public int Autonomy { get; init; } = 1;

    /// <summary>Where the tile lives; null = the user's board.</summary>
    public Anchors.Anchor? Anchor { get; init; }

    /// <summary>For face "badge" (column anchors): the badge rule evaluated per row of the list.</summary>
    public Anchors.BadgeRule? Badge { get; init; }

    public static readonly JsonSerializerOptions Json = ViewSpec.Json;
}

/// <summary>The tile needs attention when the number of rows is at least <see cref="MinRows"/>.</summary>
public sealed record TileRule
{
    public int MinRows { get; init; } = 1;
}

/// <summary>
/// How the tile looks. Kinds: <c>counter</c> (row count + unit), <c>sentence</c> (template with
/// <c>{{count}}</c> and, for summary sensors, <c>{{top}}</c>), <c>bars</c> (summary sensor: top groups),
/// <c>countdown</c> (days until the earliest value of <see cref="DateField"/>), <c>list</c> (first rows' <see cref="LabelField"/>).
/// </summary>
public sealed record TileFace
{
    public string UnitFor(UserContext ctx) => (ctx.English ? UnitEn : null) ?? Unit ?? "";
    public string TemplateFor(UserContext ctx) => (ctx.English ? TemplateEn : null) ?? Template ?? "";

    public required string Kind { get; init; }
    public string? Unit { get; init; }
    public string? UnitEn { get; init; }
    public string? Template { get; init; }

    /// <summary>English template for starter tiles; user tiles keep the user's own words.</summary>
    public string? TemplateEn { get; init; }
    public string? DateField { get; init; }
    public string? LabelField { get; init; }
}

/// <summary>
/// An action bound to the tile's rows. <see cref="Params"/> are action-specific (see the action catalog),
/// e.g. sendEmail: {"to": "employee", "subject": "...", "body": "Dzień dobry {{employee.fullName}} ..."}.
/// Placeholders may only name columns of the sensor view that are visible (not masked) to the role.
/// </summary>
public sealed record TileAction
{
    public string LabelFor(UserContext ctx) => (ctx.English ? LabelEn : null) ?? Label;

    public required string Action { get; init; }
    public required string Label { get; init; }
    public string? LabelEn { get; init; }
    public Dictionary<string, string> Params { get; init; } = [];
}

public static class TileIcons
{
    public static readonly string[] All = ["mail", "calendar", "chart", "alert", "clock", "people", "money", "check", "edit"];
    public static readonly string[] Faces = ["counter", "sentence", "bars", "countdown", "list", "badge", "action"];
}

/// <summary>What the board shows for one tile, computed live.</summary>
public sealed record TileFaceValue(
    string Kind,
    int Count,
    bool Attention,
    string? Text,
    IReadOnlyList<TileBar>? Bars = null,
    int? DaysLeft = null,
    IReadOnlyList<string>? Items = null);

public sealed record TileBar(string Label, int Count);

/// <summary>"This tile reads … / may … / does not see …" in user language (built from spec + ACL, not by an LLM).</summary>
public sealed record TileManifest(IReadOnlyList<string> Reads, IReadOnlyList<string> Can, IReadOnlyList<string> CannotSee);

// ---------- action catalog ----------

/// <summary>A planned side effect shown in the preview before anything happens.</summary>
public sealed record PlannedEffect(
    int RowId,
    string Kind,                       // "email" | "decision" | "reminder" | ...
    string Summary,                    // one line, user language: "E-mail do Ewa Szymańska: Niewykorzystany urlop"
    Dictionary<string, string> Details);

public sealed record ActionOutcome(int Executed, IReadOnlyList<int> OutboxIds, DateTimeOffset? UndoUntil, IReadOnlyList<string> Messages);

/// <summary>
/// An action the copilot may compose into tiles. Implemented by the application (developer-owned).
/// Implementations must check the ACL themselves (ActionScope for targets, entity grants for writes)
/// and must only use row data that passed through the secure data layer.
/// </summary>
public interface IActionDefinition
{
    string Name { get; }
    string Label(UserContext ctx);
    string Description { get; }

    /// <summary>Entities whose rows the action can target (e.g. sendEmail: rows with an employee).</summary>
    IReadOnlyList<string> Entities { get; }

    /// <summary>Parameter names the action accepts and which of them are templates.</summary>
    IReadOnlyDictionary<string, string> Parameters { get; }

    /// <summary>Validation of the action inside a tile: user-facing reasons, empty when fine.</summary>
    IReadOnlyList<string> Check(TileSpec tile, TileAction action, UserContext ctx);

    /// <summary>What would happen for the chosen rows (already ACL-filtered sensor rows).</summary>
    IReadOnlyList<PlannedEffect> Preview(TileSpec tile, TileAction action, IReadOnlyList<Dictionary<string, object?>> rows, UserContext ctx);

    ActionOutcome Execute(TileSpec tile, TileAction action, IReadOnlyList<PlannedEffect> effects, UserContext ctx, int tileId);
}

/// <summary>Result of running the sensor of a tile: the view result and the tile's face.</summary>
public sealed record TileRun(ViewResult Result, TileFaceValue Face);
