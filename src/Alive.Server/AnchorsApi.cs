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
/// column badge, selection) instead of the board. The place comes from the application's catalog, the row from
/// the server's binding; the copilot only fills in what is built there.
/// </summary>
internal static class AnchorsApi
{
    public const int PerSlot = 3;

    public static void Map(RouteGroupBuilder api, CrmApp crm, IAnchorPlanner? planner, TileStore store, Func<HttpContext, UserContext> user)
    {
        var seeded = new HashSet<int>();
        var seedLock = new object();

        // Demo anchors (starter-anchors.json) become the user's own saved items the first time a screen is opened.
        void Seed(UserContext ctx)
        {
            lock (seedLock)
            {
                if (!seeded.Add(ctx.UserId) || store.ForOwner(ctx).Any(t => !TilesApi.IsBoard(t.Spec))) return;
                foreach (var (_, tile) in StarterAnchors.Load().Where(s => s.Login == ctx.Login))
                {
                    try { store.Add(ctx, crm.ValidateAnchored(tile, ctx).Tile, TileState.Saved, crm.Clock.GetUtcNow()); }
                    catch (Exception e) when (e is SpecRejectedException or NotFoundException or AccessDeniedException) { }
                }
            }
        }

        Screen ScreenOf(string id, UserContext ctx) => crm.Screen(id, ctx) ?? throw new NotFoundException($"screen {id}");

        IEnumerable<SavedTile> At(string screen, UserContext ctx, string? target = null) =>
            store.ForOwner(ctx).Where(t => t.State == TileState.Saved && t.Spec.Anchor is { } a && a.Screen == screen
                && (target is null || a.Target == target));

        SavedTile OwnedAt(int tileId, string screen, UserContext ctx)
        {
            var t = store.Find(tileId, ctx) ?? throw new NotFoundException($"tile {tileId}");
            if (t.Spec.Anchor?.Screen != screen) throw new NotFoundException($"tile {tileId}");
            return t;
        }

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

        api.MapGet("/screens/{id}/anchors", (string id, HttpContext http) =>
        {
            var ctx = user(http);
            var screen = ScreenOf(id, ctx);
            Seed(ctx);
            var slots = crm.AnchorTargets.For(id, ctx).SelectMany(s => s.Target == AnchorTargets.Column
                ? s.Fields.Select(f => (object)new { s.Target, field = f, suggestions = crm.AnchorTargets.Suggestions(s, f, ctx) })
                : [new { s.Target, field = (string?)null, suggestions = crm.AnchorTargets.Suggestions(s, null, ctx) }]);
            return new
            {
                screen = screen.Id,
                slots,
                banner = At(id, ctx, AnchorTargets.Banner).Select(t => TilesApi.Card(crm, t, ctx)),
                columns = Columns(id, ctx, null),
                rowDetails = At(id, ctx, AnchorTargets.RowDetail).Select(t => new
                {
                    tileId = t.Id, title = TilesApi.Title(t.Spec, ctx), t.Spec.Icon, showWhen = t.Spec.Anchor!.ShowWhen,
                }),
                rowActions = At(id, ctx, AnchorTargets.RowAction).Select(t => new
                {
                    tileId = t.Id, title = TilesApi.Title(t.Spec, ctx),
                    label = t.Spec.Actions.Count > 0 ? t.Spec.Actions[0].LabelFor(ctx) : TilesApi.Title(t.Spec, ctx),
                    showWhen = t.Spec.Anchor!.ShowWhen,
                }),
            };
        });

        api.MapPost("/screens/{id}/anchors/badges", (string id, RunRequest? body, HttpContext http) =>
        {
            var ctx = user(http);
            ScreenOf(id, ctx);
            return new { columns = Columns(id, ctx, body) };
        });

        // A row panel or row action runs with the row bound by the server (404 when the row is not visible).
        api.MapPost("/screens/{id}/rows/{rowId:int}/anchors/{tileId:int}/run", (string id, int rowId, int tileId, RunRequest? body, HttpContext http) =>
        {
            var ctx = user(http);
            var screen = ScreenOf(id, ctx);
            var t = OwnedAt(tileId, id, ctx);
            var bound = crm.Binder.Bind(ctx, screen.Spec.Entity, [rowId]);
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
            var t = store.Find(tileId, ctx) ?? throw new NotFoundException($"tile {tileId}");
            if (t.Spec.Anchor?.Screen != id) throw new NotFoundException($"tile {tileId}");
            var bound = crm.Binder.Bind(ctx, screen.Spec.Entity, [rowId]);
            // Default: every row of the bound sensor (for a row action that is the row itself).
            IReadOnlyList<int> rows = body.RowIds is { Length: > 0 } ids
                ? ids
                : crm.Tiles.Run(t.Spec, bound, ViewEngine.ParseArgs(body.Args)).Result.Rows.Select(r => (int)r[ViewEngine.KeyColumn]!).ToList();
            return (t, bound, rows);
        }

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

            var a = body.Anchor;
            var target = a.Target;
            var screenId = target == AnchorTargets.Menu ? "menu" : a.Screen;
            if (!AnchorTargets.All.Contains(target) || target == AnchorTargets.Board || screenId is null)
                throw new BusinessRuleException(TilesApi.Pick(ctx, "nieznane miejsce", "unknown place"));
            var slot = crm.AnchorTargets.Find(target, screenId, ctx) ?? throw new NotFoundException($"place {target} on {screenId}");
            var screen = target == AnchorTargets.Menu ? null : ScreenOf(screenId, ctx);
            if (target == AnchorTargets.Column && (a.Field is null || !slot.Fields.Contains(a.Field)))
                throw new BusinessRuleException(TilesApi.Pick(ctx, "tej kolumny nie można oznaczać", "this column cannot carry badges"));
            if (At(screenId, ctx, target).Count(t => t.Spec.Anchor!.Field == a.Field) >= PerSlot)
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    $"w tym miejscu jest już {PerSlot} elementów; usuń któryś", $"this place already holds {PerSlot} items; remove one"));

            IReadOnlyList<int> rowIds = target switch
            {
                AnchorTargets.RowDetail or AnchorTargets.RowAction when a.RowId is { } r => [r],
                AnchorTargets.Selection when a.RowIds is { Length: > 0 } rs => rs,
                AnchorTargets.RowDetail or AnchorTargets.RowAction or AnchorTargets.Selection =>
                    throw new BusinessRuleException(TilesApi.Pick(ctx, "brak wskazanego wiersza", "no row given")),
                _ => [],
            };
            var bound = rowIds.Count > 0 ? crm.Binder.Bind(ctx, slot.Entity, rowIds) : ctx;

            var place = new AnchorPlanContext(target, screenId, screen?.Spec.Title ?? "menu", slot.Entity,
                screen is null ? default : JsonSerializer.SerializeToElement(screen.Spec, ViewSpec.Json),
                a.Field, bound.Rows?.Label, rowIds.Count);
            var raw = await planner.PlanAnchorAsync(body.Intent, ctx, crm.Catalog(ctx), crm.ActionsFor(ctx), place, ct);

            TileSpec spec;
            try
            {
                var parsed = raw.Deserialize<TileSpec>(TileSpec.Json)
                    ?? throw new SpecRejectedException([TilesApi.Pick(ctx, "pusty plan", "empty plan")]);
                // The place is the server's, never the model's.
                parsed = parsed with { Anchor = new Anchor { Target = target, Screen = screenId, Field = a.Field, ShowWhen = parsed.Anchor?.ShowWhen ?? [] } };
                if (target == AnchorTargets.Column)
                    parsed = parsed with { View = screen!.Spec, Face = new TileFace { Kind = "badge" }, Actions = [], Autonomy = 0 };
                spec = crm.TileValidator.Validate(parsed, bound);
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
                AnchorTargets.RowDetail => TilesApi.TileDetail(crm, tile, bound, null),
                AnchorTargets.RowAction or AnchorTargets.Selection => ActionPreview(tile, bound),
                _ => TilesApi.Card(crm, tile, ctx),
            };
            return Results.Ok(new { tile = TilesApi.Summary(tile, ctx), spec = tile.Spec, preview, row = bound.Rows?.Label });
        });

        object ActionPreview(SavedTile t, UserContext bound)
        {
            var rows = crm.Tiles.Run(t.Spec, bound).Result.Rows.Select(r => (int)r[ViewEngine.KeyColumn]!).ToList();
            var plan = crm.Tiles.Preview(t.Spec, 0, rows, bound);
            return new { effects = plan.Effects, notes = plan.Notes };
        }
    }
}

public sealed record BadgeColumn(int TileId, string Title, IReadOnlyList<BadgeValue> Badges);
public sealed record AnchorPlace(string Target, string? Screen, string? Field, int? RowId, int[]? RowIds, string? Section);
public sealed record AnchorRequest(string Intent, AnchorPlace Anchor);
