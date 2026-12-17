using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Data;
using Alive.Core.Planning;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Tiles;
using Alive.Crm.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Alive.Server;

/// <summary>
/// Anchored items (docs/ANCHORS.md): tiles that live at a place of a screen (banner, row panel, row action,
/// column badge, selection) or in the menu, instead of the board. The place comes from the application's catalog,
/// the rows from the server's binding; the copilot only fills in what is built there.
/// </summary>
internal static class AnchorsApi
{
    public const int PerSlot = 3;

    /// <summary>Ribbon buttons per screen: a command bar holds more than one place of a list.</summary>
    public const int PerRibbon = 8;

    /// <summary>The entities around a screen's entity (its own, the ones it points at, the ones pointing at it) by what the role may do.</summary>
    private static object Capabilities(CrmApp crm, string entity, UserContext ctx)
    {
        var schema = crm.Data.Schema;
        var root = schema.Get(entity);
        var near = new[] { root }
            .Concat(root.Relations.Select(r => schema.Get(r.Target)))
            .Concat(schema.Entities.Where(e => e.Relations.Any(r => r.Target == entity)))
            .Distinct().ToList();
        List<string> With(Operation op) => near.Where(e => crm.Acl.Scope(ctx.Role, e.Name, op) != RowScope.None)
            .Select(e => schema.Text.L(e.Label, ctx)).ToList();
        return new
        {
            read = With(Operation.Read), create = With(Operation.Create), update = With(Operation.Update),
            actions = crm.Actions.For(ctx, crm.Acl).Select(a => a.Label(ctx)).ToList(),
        };
    }

    /// <summary>The most saved items one place holds.</summary>
    public static int Capacity(string target) => target == AnchorTargets.Ribbon ? PerRibbon : PerSlot;

    public static void Map(RouteGroupBuilder api, CrmApp crm, IAnchorPlanner? planner, TileStore store, Func<HttpContext, UserContext> user,
        Core.Forms.FormStore forms, Action<UserContext> seedForms)
    {
        var seeded = new HashSet<int>();
        var seedLock = new object();

        // Demo anchors (starter-anchors.json) become the user's own saved items the first time a screen or the menu is opened.
        void Seed(UserContext ctx)
        {
            lock (seedLock)
            {
                if (!seeded.Add(ctx.UserId) || store.ForOwner(ctx).Any(t => !TilesApi.IsBoard(t.Spec) && t.State == TileState.Saved)) return;
                foreach (var (_, tile) in StarterAnchors.Load().Where(s => s.Login == ctx.Login))
                {
                    try
                    {
                        var bound = crm.BindFor(tile, ctx, null);
                        store.Add(ctx, crm.TileValidator.Validate(tile, bound, ColumnsOf(tile.Anchor, ctx)), TileState.Saved, crm.Clock.GetUtcNow());
                    }
                    catch (Exception e) when (e is SpecRejectedException or NotFoundException or AccessDeniedException) { }
                }
            }
        }

        Screen ScreenOf(string id, UserContext ctx) => crm.Screen(id, ctx) ?? throw new NotFoundException($"screen {id}");

        // The columns of the screen an anchor sits on, for the "shows when" check (null for the menu and the board).
        IReadOnlyCollection<string>? ColumnsOf(Anchor? anchor, UserContext ctx) =>
            anchor?.Screen is { } screen && crm.Screen(screen, ctx) is { } found ? found.Spec.Columns : null;

        // The screen's rows as the user sees them (its own spec, default arguments). "Shows when" is evaluated over these.
        ViewResult ScreenRows(Screen screen, UserContext ctx) => crm.Engine.Execute(screen.Spec, ctx);

        // The ids of the rows a tile's sensor reads for this context (the bound rows, optional date arguments).
        IReadOnlyList<int> SensorRows(SavedTile t, UserContext bound, IReadOnlyDictionary<string, DateRange>? args = null) =>
            crm.Tiles.Run(t.Spec, bound, args).Result.Rows.Select(r => (int)r[ViewEngine.KeyColumn]!).ToList();

        IEnumerable<SavedTile> At(string screen, UserContext ctx, string? target = null) =>
            store.ForOwner(ctx).Where(t => t.State == TileState.Saved && t.Spec.Anchor is { } a && a.Screen == screen
                && (target is null || a.Target == target));

        // A tile at this place of this screen (saved or draft), otherwise 404: one place cannot be driven through another.
        SavedTile Anchored(int tileId, string screen, string target, UserContext ctx, string? orTarget = null)
        {
            var t = store.Find(tileId, ctx) ?? throw new NotFoundException($"tile {tileId}");
            if (t.Spec.Anchor is not { } a || a.Screen != screen || (a.Target != target && a.Target != orTarget))
                throw new NotFoundException($"tile {tileId}");
            return t;
        }

        // "Shows when": a row the conditions do not hold for is refused like a row the user cannot see.
        void RequireShows(SavedTile t, Screen screen, int rowId, UserContext ctx)
        {
            var when = t.Spec.Anchor!.ShowWhen;
            if (when.Count == 0) return;
            if (!ShowWhen.Shows(when, ScreenRows(screen, ctx), rowId, ctx, crm.Today))
                throw new NotFoundException($"{screen.Spec.Entity} #{rowId}");
        }

        string ActionLabel(SavedTile t, UserContext ctx) =>
            t.Spec.Actions.Count > 0 ? t.Spec.Actions[0].LabelFor(ctx) : TilesApi.Title(t.Spec, ctx);

        object Columns(string screen, UserContext ctx, RunRequest? body) =>
            At(screen, ctx, AnchorTargets.Column)
                .GroupBy(t => t.Spec.Anchor!.Field ?? "")
                .ToDictionary(g => g.Key, g => g.Select(t => Badges(t, ctx, body)).ToList());

        BadgeColumn Badges(SavedTile t, UserContext ctx, RunRequest? body)
        {
            IReadOnlyList<BadgeValue> badges;
            try
            {
                var result = crm.Engine.Execute(t.Spec.View with { Limit = SpecValidator.MaxLimit }, ctx, ViewEngine.ParseArgs(body?.Args));
                badges = crm.Badges.Evaluate(t.Spec.Badge!, result, ctx, crm.Today);
            }
            catch (Exception e) when (e is SpecRejectedException or AccessDeniedException) { badges = []; }
            return new BadgeColumn(t.Id, TilesApi.Title(t.Spec, ctx), badges);
        }

        IEnumerable<Core.Forms.SavedForm> FormsAt(string screen, UserContext ctx, string target) =>
            forms.ForOwner(ctx).Where(f => f.State == TileState.Saved && f.Spec.Anchor is { } a && a.Screen == screen && a.Target == target
                && crm.FormValidator.Validate(f.Spec, ctx).Ok);

        // The screen rows whose root row the user may update (an edit form on another rep's customer would only fail on save).
        List<int> UpdatableRows(Screen screen, IReadOnlyList<Dictionary<string, object?>> rows, UserContext ctx)
        {
            var entity = crm.Data.Schema.Get(screen.Spec.Entity);
            return rows.Select(r => Convert.ToInt32(r[ViewEngine.KeyColumn]))
                .Where(rid => crm.Context.Find(entity.ClrType, rid) is { } row && crm.Data.Allows(entity.Name, Operation.Update, row, ctx))
                .ToList();
        }

        api.MapGet("/screens/{id}/anchors", (string id, HttpContext http) =>
        {
            var ctx = user(http);
            var screen = ScreenOf(id, ctx);
            Seed(ctx);
            seedForms(ctx);
            // Column and ribbon slots are listed per field (a column's field, a ribbon's selection rule), each with its suggestions.
            var slots = crm.AnchorTargets.For(id, ctx).SelectMany(s => s.Target is AnchorTargets.Column or AnchorTargets.Ribbon
                ? s.Fields.Select(f => (object)new { s.Target, field = f, suggestions = crm.AnchorTargets.Suggestions(s, f, ctx) })
                : [new { s.Target, field = (string?)null, suggestions = crm.AnchorTargets.Suggestions(s, null, ctx) }]);
            var rows = ScreenRows(screen, ctx);
            return new
            {
                screen = screen.Id,
                slots,
                banner = At(id, ctx, AnchorTargets.Banner).Select(t => TilesApi.Card(crm, t, ctx)),
                columns = Columns(id, ctx, null),
                // rows: the ids of the screen's rows the item applies to (all of them when it has no "shows when").
                rowDetails = At(id, ctx, AnchorTargets.RowDetail).Select(t => new
                {
                    tileId = t.Id, title = TilesApi.Title(t.Spec, ctx), t.Spec.Icon, showWhen = t.Spec.Anchor!.ShowWhen,
                    rows = ShowWhen.RowsFor(t.Spec.Anchor!.ShowWhen, rows, ctx, crm.Today),
                }),
                rowActions = At(id, ctx, AnchorTargets.RowAction).Select(t => new
                {
                    tileId = t.Id, title = TilesApi.Title(t.Spec, ctx), label = ActionLabel(t, ctx), showWhen = t.Spec.Anchor!.ShowWhen,
                    rows = ShowWhen.RowsFor(t.Spec.Anchor!.ShowWhen, rows, ctx, crm.Today),
                }),
                // Forms (docs/FORMS.md): edit forms on the row ⋯ menu of the rows the user may update, create forms above the list.
                rowForms = FormsAt(id, ctx, AnchorTargets.RowAction).Select(f => new
                {
                    formId = f.Id, title = f.Spec.TitleFor(ctx), f.Spec.Icon, rows = UpdatableRows(screen, rows.Rows, ctx),
                }),
                bannerForms = FormsAt(id, ctx, AnchorTargets.Banner).Select(f => new { formId = f.Id, title = f.Spec.TitleFor(ctx), f.Spec.Icon }),
                // Saved selection actions can be reused on ticked rows (POST .../selection/preview and /execute).
                selectionActions = At(id, ctx, AnchorTargets.Selection).Select(t => new
                {
                    tileId = t.Id, title = TilesApi.Title(t.Spec, ctx), label = ActionLabel(t, ctx),
                }),
                // The ribbon (command bar): buttons that open a dialog, saved and drafts, each with its selection rule.
                // rows: the screen rows a button may be used on ("shows when"; for an edit form, the rows the user may update);
                // null = every row. A button needing a selection is enabled when every ticked row is in its list.
                ribbon = Ribbon(screen, rows, ctx),
                // What the role may do here (the wand's "here you can"): the screen's entity and the entities around it.
                capabilities = Capabilities(crm, screen.Spec.Entity, ctx),
            };
        });

        IEnumerable<object> Ribbon(Screen screen, ViewResult rows, UserContext ctx)
        {
            var tiles = store.ForOwner(ctx).Where(t => t.Spec.Anchor is { Target: AnchorTargets.Ribbon } a && a.Screen == screen.Id)
                .Select(t =>
                {
                    var a = t.Spec.Anchor!;
                    var selection = a.Selection ?? RibbonSelection.None;
                    return (object)new
                    {
                        kind = "tile", tileId = t.Id, title = TilesApi.Title(t.Spec, ctx), t.Spec.Icon, selection,
                        state = TilesApi.State(t),
                        dialog = t.Spec.Actions.Count > 0 && t.Spec.Autonomy > 0 ? "action" : "view",
                        rows = selection == RibbonSelection.None || a.ShowWhen.Count == 0 ? null
                            : ShowWhen.RowsFor(a.ShowWhen, rows, ctx, crm.Today),
                    };
                });
            var formItems = forms.ForOwner(ctx).Where(f => f.Spec.Anchor is { Target: AnchorTargets.Ribbon } a && a.Screen == screen.Id
                    && crm.FormValidator.Validate(f.Spec, ctx).Ok)
                .Select(f =>
                {
                    var selection = f.Spec.Anchor!.Selection ?? RibbonSelection.None;
                    return (object)new
                    {
                        kind = "form", formId = f.Id, title = f.Spec.TitleFor(ctx), f.Spec.Icon, selection,
                        state = f.State == TileState.Saved ? "saved" : "draft", dialog = "form", mode = f.Spec.Mode,
                        rows = selection == RibbonSelection.Single ? UpdatableRows(screen, rows.Rows, ctx) : null,
                    };
                });
            return formItems.Concat(tiles).ToList();
        }

        // A ribbon dialog: the ticked rows are bound by the server per the button's selection rule, and each must meet
        // its "shows when" (else 404, like a row the user cannot see). Drafts run too, so the wand can preview them.
        (SavedTile Tile, UserContext Bound) RibbonTile(string id, int tileId, int[]? selected, UserContext ctx)
        {
            var screen = ScreenOf(id, ctx);
            var t = Anchored(tileId, id, AnchorTargets.Ribbon, ctx);
            var a = t.Spec.Anchor!;
            var ids = (selected ?? []).Distinct().ToList();
            var selection = a.Selection ?? RibbonSelection.None;
            var fits = selection switch
            {
                RibbonSelection.Single => ids.Count == 1,
                RibbonSelection.Multiple => ids.Count is > 0 and <= TileEngine.MaxRowsPerRun,
                _ => ids.Count == 0,
            };
            if (!fits)
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    selection switch
                    {
                        RibbonSelection.Single => "zaznacz dokładnie jeden wiersz",
                        RibbonSelection.Multiple => $"zaznacz od 1 do {TileEngine.MaxRowsPerRun} wierszy",
                        _ => "ten przycisk działa bez zaznaczania wierszy",
                    },
                    selection switch
                    {
                        RibbonSelection.Single => "tick exactly one row",
                        RibbonSelection.Multiple => $"tick 1 to {TileEngine.MaxRowsPerRun} rows",
                        _ => "this button works without ticked rows",
                    }));
            if (ids.Count == 0) return (t, ctx);
            var bound = crm.Binder.Bind(ctx, screen.Spec.Entity, ids);
            foreach (var rowId in ids) RequireShows(t, screen, rowId, ctx);
            return (t, bound);
        }

        api.MapPost("/screens/{id}/ribbon/{tileId:int}/run", (string id, int tileId, RibbonRequest body, HttpContext http) =>
        {
            var ctx = user(http);
            var (t, bound) = RibbonTile(id, tileId, body.Selected, ctx);
            if (t.State == TileState.Saved) t = store.Used(t.Id, ctx);
            return TilesApi.TileDetail(crm, t, bound, new RunRequest(body.Args));
        });

        api.MapPost("/screens/{id}/ribbon/{tileId:int}/actions/{index:int}/preview",
            (string id, int tileId, int index, RibbonRequest body, HttpContext http) =>
            {
                var (t, bound) = RibbonTile(id, tileId, body.Selected, user(http));
                var args = ViewEngine.ParseArgs(body.Args);
                var plan = crm.Tiles.Preview(t.Spec, index, body.RowIds ?? [.. SensorRows(t, bound, args)], bound, args);
                return new { effects = plan.Effects, notes = plan.Notes };
            });

        api.MapPost("/screens/{id}/ribbon/{tileId:int}/actions/{index:int}/execute",
            (string id, int tileId, int index, RibbonRequest body, HttpContext http) =>
            {
                var ctx = user(http);
                var (t, bound) = RibbonTile(id, tileId, body.Selected, ctx);
                if (t.State != TileState.Saved)
                    throw new ConflictException(TilesApi.Pick(ctx, "najpierw dodaj przycisk do wstążki", "add the button to the ribbon first"));
                var args = ViewEngine.ParseArgs(body.Args);
                var outcome = crm.Tiles.Execute(t.Id, t.Spec, index, body.RowIds ?? [.. SensorRows(t, bound, args)], bound, args);
                store.Used(t.Id, ctx);
                return outcome;
            });

        api.MapPost("/screens/{id}/anchors/badges", (string id, RunRequest? body, HttpContext http) =>
        {
            var ctx = user(http);
            ScreenOf(id, ctx);
            return new { columns = Columns(id, ctx, body) };
        });

        // A row panel runs with the row bound by the server (404 when the row is not visible or not shown).
        api.MapPost("/screens/{id}/rows/{rowId:int}/anchors/{tileId:int}/run", (string id, int rowId, int tileId, RunRequest? body, HttpContext http) =>
        {
            var ctx = user(http);
            var screen = ScreenOf(id, ctx);
            var t = Anchored(tileId, id, AnchorTargets.RowDetail, ctx);
            var bound = crm.Binder.Bind(ctx, screen.Spec.Entity, [rowId]);
            RequireShows(t, screen, rowId, ctx);
            return TilesApi.TileDetail(crm, store.Used(t.Id, ctx), bound, body);
        });

        api.MapPost("/screens/{id}/rows/{rowId:int}/anchors/{tileId:int}/actions/{index:int}/preview",
            (string id, int rowId, int tileId, int index, ActionRequest body, HttpContext http) =>
            {
                var (t, bound, rows) = RowAction(id, rowId, tileId, body, user(http));
                var plan = crm.Tiles.Preview(t.Spec, index, rows, bound, ViewEngine.ParseArgs(body.Args));
                return new { effects = plan.Effects, notes = plan.Notes };
            });

        api.MapPost("/screens/{id}/rows/{rowId:int}/anchors/{tileId:int}/actions/{index:int}/execute",
            (string id, int rowId, int tileId, int index, ActionRequest body, HttpContext http) =>
            {
                var ctx = user(http);
                var (t, bound, rows) = RowAction(id, rowId, tileId, body, ctx);
                if (t.State != TileState.Saved)
                    throw new ConflictException(TilesApi.Pick(ctx, "najpierw dodaj element", "add the item first"));
                var outcome = crm.Tiles.Execute(t.Id, t.Spec, index, rows, bound, ViewEngine.ParseArgs(body.Args));
                store.Used(t.Id, ctx);
                return outcome;
            });

        (SavedTile Tile, UserContext Bound, IReadOnlyList<int> Rows) RowAction(string id, int rowId, int tileId, ActionRequest body, UserContext ctx)
        {
            var screen = ScreenOf(id, ctx);
            var t = Anchored(tileId, id, AnchorTargets.RowAction, ctx, AnchorTargets.RowDetail); // panel actions too
            var bound = crm.Binder.Bind(ctx, screen.Spec.Entity, [rowId]);
            RequireShows(t, screen, rowId, ctx);
            // Default: the rows of the tile's sensor for this row (for a row action on the row's own entity, the row itself).
            IReadOnlyList<int> rows = body.RowIds is { Length: > 0 } ids
                ? ids
                : SensorRows(t, bound, ViewEngine.ParseArgs(body.Args));
            return (t, bound, rows);
        }

        // Selection (docs/ANCHORS.md): a one-off action over the ticked rows. The rows are bound by the server (404 when
        // one is not visible, 422 above 50). Action 0 runs over the rows the tile's sensor reads for them ($rows).
        (SavedTile Tile, UserContext Bound, IReadOnlyList<int> Ids) Selection(string id, SelectionRequest body, UserContext ctx)
        {
            var screen = ScreenOf(id, ctx);
            var t = Anchored(body.TileId, id, AnchorTargets.Selection, ctx);
            var ids = body.RowIds ?? [];
            var bound = crm.Binder.Bind(ctx, screen.Spec.Entity, ids);
            return (t, bound, ids);
        }

        api.MapPost("/screens/{id}/selection/preview", (string id, SelectionRequest body, HttpContext http) =>
        {
            var (t, bound, ids) = Selection(id, body, user(http));
            var plan = crm.Tiles.Preview(t.Spec, 0, ids, bound);
            return new { effects = plan.Effects, notes = plan.Notes };
        });

        api.MapPost("/screens/{id}/selection/execute", (string id, SelectionRequest body, HttpContext http) =>
        {
            var ctx = user(http);
            var (t, bound, ids) = Selection(id, body, ctx);
            var outcome = crm.Tiles.Execute(t.Id, t.Spec, 0, ids, bound);
            // A draft is a one-off: once it has run it is removed, since nothing is kept unless the user asked.
            if (t.State == TileState.Saved) store.Used(t.Id, ctx);
            else store.Remove(t.Id, ctx);
            return outcome;
        });

        // Menu: the user's saved items with the menu target, each in its section (Anchor.Field). Opening one is GET /api/tiles/{id}.
        api.MapGet("/menu/anchors", (HttpContext http) =>
        {
            var ctx = user(http);
            Seed(ctx);
            seedForms(ctx);
            return new
            {
                forms = forms.ForOwner(ctx).Where(f => f.State == TileState.Saved && f.Spec.Anchor?.Target == AnchorTargets.Menu)
                    .Select(f => new { formId = f.Id, title = f.Spec.TitleFor(ctx), f.Spec.Icon, section = f.Spec.Anchor!.Field ?? "" }),
                slots = crm.AnchorTargets.For(CrmAnchorTargets.MenuScreen, ctx)
                    .Select(s => new { s.Target, suggestions = crm.AnchorTargets.Suggestions(s, null, ctx) }),
                items = store.ForOwner(ctx)
                    .Where(t => t.State == TileState.Saved && t.Spec.Anchor?.Target == AnchorTargets.Menu)
                    .Select(t => new { tileId = t.Id, title = TilesApi.Title(t.Spec, ctx), t.Spec.Icon, section = t.Spec.Anchor!.Field ?? "" }),
            };
        });

        // Sentence said at a place -> anchor copilot -> place fixed by the server -> validator with the row bound -> draft.
        api.MapPost("/copilot/anchor", async (AnchorRequest body, HttpContext http, CancellationToken ct) =>
        {
            var ctx = user(http);
            if (crm.Acl.Role(ctx.Role)?.CanComposeViews != true)
                throw new AccessDeniedException(TilesApi.Pick(ctx, "ta rola nie może dobudowywać elementów", "this role may not build items"));
            if (string.IsNullOrWhiteSpace(body.Intent) || body.Intent.Length > 500)
                throw new BusinessRuleException(TilesApi.Pick(ctx, "opis: 1–500 znaków", "description: 1–500 characters"));
            if (planner is null)
                throw new PlannerException(TilesApi.Pick(ctx, "ten copilot nie obsługuje dobudowywania w miejscu", "this copilot cannot build in place"));

            if (body.Anchor is null || string.IsNullOrWhiteSpace(body.Anchor.Target))
                throw new BusinessRuleException(TilesApi.Pick(ctx, "brak miejsca (anchor)", "no place given (anchor)"));
            var a = body.Anchor;
            var target = a.Target;
            var menu = target == AnchorTargets.Menu;
            var screenId = menu ? CrmAnchorTargets.MenuScreen : a.Screen;
            if (!AnchorTargets.All.Contains(target) || target == AnchorTargets.Board || screenId is null)
                throw new BusinessRuleException(TilesApi.Pick(ctx, "nieznane miejsce", "unknown place"));
            var slot = crm.AnchorTargets.Find(target, screenId, ctx) ?? throw new NotFoundException($"place {target} on {screenId}");
            var screen = menu ? null : ScreenOf(screenId, ctx);
            // A menu item's field is its section: the menu group it sits in.
            var field = menu ? a.Section : a.Field;
            if (target == AnchorTargets.Column && (field is null || !slot.Fields.Contains(field)))
            {
                // Explain why, like any refusal: masked or hidden for the role, or not a date, number or enum column.
                var entity = crm.Data.Schema.Find(slot.Entity);
                var resolved = entity is null || field is null ? null : crm.Data.Schema.Resolve(entity, field);
                var label = resolved is null ? field ?? "?" : crm.Data.Schema.Text.L(resolved.Field.Label, ctx);
                var masked = resolved is not null && crm.Acl.Column(ctx.Role, resolved) != ColumnRule.Visible;
                return Results.UnprocessableEntity(new
                {
                    error = "rejected",
                    reasons = new[]
                    {
                        masked
                            ? TilesApi.Pick(ctx,
                                $"pole „{label}” jest dla Twojej roli niewidoczne, więc nie mogę oznaczać wierszy według niego; mogę dodać plakietkę na innej kolumnie, np. dacie",
                                $"the field '{label}' is not visible to your role, so I cannot mark rows by it; I can add a badge on another column, e.g. a date")
                            : TilesApi.Pick(ctx,
                                $"kolumnę „{label}” można oznaczać tylko, gdy jest datą, liczbą albo listą wartości",
                                $"the column '{label}' can carry badges only when it is a date, a number or a list of values"),
                    },
                });
            }
            // A ribbon button: the selection rule must be one the screen allows; it fixes the shape the copilot builds.
            var ribbon = target == AnchorTargets.Ribbon;
            var selection = ribbon ? a.Selection ?? RibbonSelection.None : null;
            if (ribbon && !slot.Fields.Contains(selection!))
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    "na tym ekranie przycisk musi działać bez zaznaczania wierszy", "on this screen the button must work without ticked rows"));
            var anchor = new Anchor { Target = target, Screen = screenId, Field = ribbon ? null : field, Selection = selection };
            var shape = AnchorTargets.Shape(anchor);
            if (ribbon) field = null;

            var capacity = Capacity(target);
            if (At(screenId, ctx, target).Count(t => t.Spec.Anchor!.Field == field) >= capacity)
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    $"w tym miejscu jest już {capacity} elementów; usuń któryś", $"this place already holds {capacity} items; remove one"));

            // The rows to preview a ribbon dialog with: the ticked ones, else the first rows of the screen.
            IReadOnlyList<int> FirstRows(int n) => crm.Engine.Execute(screen!.Spec with { Limit = n }, ctx).Rows
                .Select(r => (int)r[ViewEngine.KeyColumn]!).ToList();
            IReadOnlyList<int> rowIds = ribbon ? selection switch
            {
                RibbonSelection.Single => a.RowId is { } one ? [one] : a.RowIds is { Length: > 0 } ticked ? [ticked[0]] : FirstRows(1),
                RibbonSelection.Multiple => a.RowIds is { Length: > 0 } ticked ? ticked : FirstRows(3),
                _ => [],
            } : target switch
            {
                AnchorTargets.RowDetail or AnchorTargets.RowAction when a.RowId is { } r => [r],
                AnchorTargets.Selection when a.RowIds is { Length: > 0 } rs => rs,
                AnchorTargets.RowDetail or AnchorTargets.RowAction or AnchorTargets.Selection =>
                    throw new BusinessRuleException(TilesApi.Pick(ctx, "brak wskazanego wiersza", "no row given")),
                _ => [],
            };
            if (ribbon && shape != AnchorTargets.Banner && rowIds.Count == 0)
                throw new BusinessRuleException(TilesApi.Pick(ctx, "lista nie ma wierszy, na których można zbudować okno", "the list has no rows to build the dialog on"));
            var bound = rowIds.Count > 0 ? crm.Binder.Bind(ctx, slot.Entity, rowIds) : ctx;

            var place = new AnchorPlanContext(shape, screenId, screen is null ? "menu" : crm.Data.Schema.Text.L(screen.Spec.Title, ctx), slot.Entity,
                screen is null ? default : JsonSerializer.SerializeToElement(screen.Spec, ViewSpec.Json),
                field, bound.Rows?.Label, rowIds.Count, Dialog: ribbon);
            var raw = await planner.PlanAnchorAsync(body.Intent, ctx, crm.Catalog(ctx), crm.ActionsFor(ctx), place, ct);

            TileSpec spec;
            try
            {
                var parsed = raw.Deserialize<TileSpec>(TileSpec.Json)
                    ?? throw new SpecRejectedException([TilesApi.Pick(ctx, "pusty plan", "empty plan")]);
                // The place is the server's, never the model's.
                parsed = parsed with { Anchor = anchor with { ShowWhen = parsed.Anchor?.ShowWhen ?? [] } };
                if (target == AnchorTargets.Column)
                    parsed = parsed with { View = screen!.Spec, Face = new TileFace { Kind = "badge" }, Actions = [], Autonomy = 0 };
                spec = crm.TileValidator.Validate(parsed, bound, screen?.Spec.Columns);
            }
            catch (SpecRejectedException e) { return Results.UnprocessableEntity(new { error = "rejected", reasons = e.Reasons, spec = raw }); }
            catch (JsonException e)
            {
                return Results.UnprocessableEntity(new
                {
                    error = "rejected",
                    reasons = new[] { TilesApi.Pick(ctx, "copilot zwrócił niepełny plan: ", "the copilot returned an incomplete plan: ") + e.Message },
                    spec = raw,
                });
            }

            var tile = store.Add(ctx, spec, TileState.Draft, crm.Clock.GetUtcNow());
            object preview = target switch
            {
                AnchorTargets.Column => new { badges = Badges(tile, ctx, null).Badges },
                AnchorTargets.Ribbon or AnchorTargets.RowDetail => TilesApi.TileDetail(crm, tile, bound, null),
                AnchorTargets.RowAction or AnchorTargets.Selection => ActionPreview(tile, bound),
                _ => TilesApi.Card(crm, tile, ctx),
            };
            // selected: the rows the draft was previewed on (a ribbon dialog opens with them until the user ticks others).
            return Results.Ok(new { tile = TilesApi.Summary(tile, ctx), spec = tile.Spec, preview, row = bound.Rows?.Label, selected = rowIds });
        });

        object ActionPreview(SavedTile t, UserContext bound)
        {
            var plan = crm.Tiles.Preview(t.Spec, 0, SensorRows(t, bound), bound);
            return new { effects = plan.Effects, notes = plan.Notes };
        }
    }
}

public sealed record BadgeColumn(int TileId, string Title, IReadOnlyList<BadgeValue> Badges);
public sealed record AnchorPlace(string Target, string? Screen, string? Field, int? RowId, int[]? RowIds, string? Section, string? Selection = null);

/// <summary>A ribbon dialog: <see cref="Selected"/> = the ticked screen rows; <see cref="RowIds"/> = the dialog's rows an action runs on (default: all).</summary>
public sealed record RibbonRequest(int[]? Selected, int[]? RowIds, JsonElement? Args);
public sealed record AnchorRequest(string Intent, AnchorPlace Anchor);
public sealed record SelectionRequest(int TileId, int[]? RowIds);
