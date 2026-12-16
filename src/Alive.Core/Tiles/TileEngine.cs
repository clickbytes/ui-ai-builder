using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Data;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Core.Tiles;

/// <summary>What a preview would do: the planned effects, and notes about rows that were left out.</summary>
public sealed record PlannedEffects(IReadOnlyList<PlannedEffect> Effects, IReadOnlyList<string> Notes);

/// <summary>
/// Runs tiles. The sensor goes through <see cref="ViewEngine"/>, so the secure layer applies; the face is computed
/// from its rows; actions run on rows the server reads again itself. The client only names row ids.
/// </summary>
/// <param name="anchors">The application's catalog of anchor places; only used to describe where a tile lives.</param>
public sealed partial class TileEngine(
    SecureDataSource data,
    ViewEngine views,
    IActionCatalog actions,
    ActionLog log,
    IAnchorTargets? anchors = null)
{
    /// <summary>Most rows one action run touches.</summary>
    public const int MaxRowsPerRun = 50;

    private const int BarLimit = 5;
    private const int ListLimit = 3;

    private readonly BadgeEvaluator badges = new();

    public TileRun Run(TileSpec tile, UserContext ctx, IReadOnlyDictionary<string, DateRange>? args = null)
    {
        var result = views.Execute(Sensor(tile), ctx, args);
        return new TileRun(result, Face(tile, result, ctx));
    }

    public PlannedEffects Preview(TileSpec tile, int actionIndex, IReadOnlyList<int> rowIds, UserContext ctx,
        IReadOnlyDictionary<string, DateRange>? args = null)
    {
        var (action, definition) = Resolve(tile, actionIndex, ctx);
        return Plan(tile, action, definition, rowIds, ctx, args);
    }

    public ActionOutcome Execute(int tileId, TileSpec tile, int actionIndex, IReadOnlyList<int> rowIds, UserContext ctx,
        IReadOnlyDictionary<string, DateRange>? args = null)
    {
        var (action, definition) = Resolve(tile, actionIndex, ctx);
        var plan = Plan(tile, action, definition, rowIds, ctx, args);
        var outcome = definition.Execute(tile, action, plan.Effects, ctx, tileId);
        log.Add(ctx, tileId, tile.Title, action.Action, outcome.Executed, Summary(plan.Effects, ctx));
        return outcome;
    }

    /// <summary>A tile counts up to the sensor maximum; the view's own limit applies to the user's table, not to the tile.</summary>
    private static ViewSpec Sensor(TileSpec tile) => tile.View with { Limit = SpecValidator.MaxLimit };

    private (TileAction Action, IActionDefinition Definition) Resolve(TileSpec tile, int actionIndex, UserContext ctx)
    {
        if (tile.Autonomy == 0)
            throw new ConflictException(Localizer.Pick(ctx,
                "kafelka tylko pokazuje dane (autonomia 0), akcje są wyłączone",
                "the tile only shows data (autonomy 0), its actions are off"));
        if ((uint)actionIndex >= (uint)tile.Actions.Count)
            throw new ArgumentOutOfRangeException(nameof(actionIndex));

        var action = tile.Actions[actionIndex];
        var definition = actions.Find(action.Action)
            ?? throw new InvalidOperationException($"unknown action '{action.Action}'");
        if (data.Acl.ActionScope(ctx.Role, definition.Name) == RowScope.None)
            throw new AccessDeniedException(Localizer.Pick(ctx,
                $"rola '{ctx.Role}' nie może wykonać akcji '{action.Action}'",
                $"role '{ctx.Role}' may not run '{action.Action}'"));

        var reasons = definition.Check(tile, action, ctx);
        if (reasons.Count > 0) throw new SpecRejectedException(reasons);
        return (action, definition);
    }

    /// <summary>Re-runs the sensor and keeps only the chosen ids that are in the user's own result, at most 50 of them.</summary>
    private PlannedEffects Plan(TileSpec tile, TileAction action, IActionDefinition definition,
        IReadOnlyList<int> rowIds, UserContext ctx, IReadOnlyDictionary<string, DateRange>? args)
    {
        var wanted = rowIds.ToHashSet();
        var matched = views.Execute(Sensor(tile), ctx, args).Rows
            .Where(r => r[ViewEngine.KeyColumn] is int id && wanted.Contains(id))
            .ToList();
        var chosen = matched.Take(MaxRowsPerRun).ToList();
        var effects = definition.Preview(tile, action, chosen, ctx);

        var notes = new List<string>();
        var outside = wanted.Count - matched.Count;
        if (outside > 0)
            notes.Add(Localizer.Pick(ctx,
                $"pominięto {outside} identyfikatorów spoza wyniku", $"skipped {outside} ids outside the result"));
        if (matched.Count > chosen.Count)
            notes.Add(Localizer.Pick(ctx,
                $"akcja obejmuje najwyżej {MaxRowsPerRun} wierszy naraz", $"an action covers at most {MaxRowsPerRun} rows at a time"));
        var left = chosen.Count - effects.Count;
        if (left > 0)
            notes.Add(Localizer.Pick(ctx,
                $"pominięto {left} wierszy, których akcja nie obejmuje (zakres roli albo stan)",
                $"skipped {left} rows the action does not cover (role scope or state)"));
        return new PlannedEffects(effects, notes);
    }

    private static string Summary(IReadOnlyList<PlannedEffect> effects, UserContext ctx)
    {
        if (effects.Count == 0) return Localizer.Pick(ctx, "brak wybranych wierszy", "no rows chosen");
        var text = string.Join("; ", effects.Take(5).Select(e => e.Summary));
        return effects.Count > 5 ? text + " …" : text;
    }

    private TileFaceValue Face(TileSpec tile, ViewResult result, UserContext ctx)
    {
        var summary = tile.View.Component == "summary";
        var count = summary ? result.Rows.Sum(r => Convert.ToInt32(r["count"])) : result.Rows.Count;
        if (tile.Face.Kind == "badge")
            count = tile.Badge is null ? 0 : badges.Evaluate(tile.Badge, result, ctx, views.Today).Count;
        var attention = count >= tile.Rule.MinRows;

        return tile.Face.Kind switch
        {
            "counter" => new TileFaceValue("counter", count, attention, tile.Face.UnitFor(ctx)),
            "sentence" => new TileFaceValue("sentence", count, attention,
                TileTemplates.Render(tile.Face.TemplateFor(ctx), SentenceValues(tile, result, count), data.Schema.Text, ctx)),
            "bars" => new TileFaceValue("bars", count, attention, null, Bars: Bars(tile, result, ctx)),
            "countdown" => new TileFaceValue("countdown", count, attention, null, DaysLeft: Countdown(tile, result)),
            "list" => new TileFaceValue("list", count, attention, null, Items: Items(tile, result, ctx)),
            // A badge counts the rows that carry one; an action counts the rows it would cover, and its text is the label.
            "badge" => new TileFaceValue("badge", count, attention, null),
            "action" => new TileFaceValue("action", count, attention, tile.Actions.FirstOrDefault()?.LabelFor(ctx)),
            _ => throw new InvalidOperationException($"unknown face kind '{tile.Face.Kind}'"),
        };
    }

    private Dictionary<string, object?> SentenceValues(TileSpec tile, ViewResult result, int count)
    {
        var values = new Dictionary<string, object?> { ["count"] = count };
        if (tile.View.Component == "summary")
        {
            var root = data.Schema.Get(tile.View.Entity);
            values["top"] = result.Rows.Count == 0
                ? ""
                : TileTemplates.Display(data.Schema, root, result.Rows[0])[tile.View.GroupBy ?? ""];
        }
        return values;
    }

    private IReadOnlyList<TileBar> Bars(TileSpec tile, ViewResult result, UserContext ctx)
    {
        var root = data.Schema.Get(tile.View.Entity);
        var groupBy = tile.View.GroupBy ?? "";
        return result.Rows.Take(BarLimit)
            .Select(r => new TileBar(
                TileTemplates.Format(TileTemplates.Display(data.Schema, root, r).GetValueOrDefault(groupBy), data.Schema.Text, ctx),
                Convert.ToInt32(r["count"])))
            .ToList();
    }

    private int? Countdown(TileSpec tile, ViewResult result)
    {
        var today = views.Today;
        var field = tile.Face.DateField ?? "";
        var upcoming = result.Rows
            .Select(r => r.GetValueOrDefault(field))
            .OfType<DateOnly>()
            .Where(d => d >= today)
            .ToList();
        return upcoming.Count == 0 ? null : upcoming.Min().DayNumber - today.DayNumber;
    }

    private IReadOnlyList<string> Items(TileSpec tile, ViewResult result, UserContext ctx)
    {
        var root = data.Schema.Get(tile.View.Entity);
        var field = tile.Face.LabelField ?? "";
        return result.Rows
            .Where(r => r.GetValueOrDefault(field) is not null)
            .Take(ListLimit)
            .Select(r => TileTemplates.Format(TileTemplates.Display(data.Schema, root, r).GetValueOrDefault(field), data.Schema.Text, ctx))
            .ToList();
    }
}
