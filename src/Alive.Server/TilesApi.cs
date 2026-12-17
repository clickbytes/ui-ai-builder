using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Planning;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Tiles;
using Alive.Crm.App;

namespace Alive.Server;

/// <summary>
/// Tile endpoints (docs/TILES.md): the user's board of mini-apps, the tile copilot, preview and execution
/// of actions, the outbox with undo, and the action log.
/// </summary>
internal static class TilesApi
{
    public static void Map(RouteGroupBuilder api, CrmApp crm, ITilePlanner planner, TileStore store, Func<HttpContext, UserContext> user)
    {
        var seeded = new HashSet<int>();
        var seedLock = new object();

        // Starter tiles become the user's own saved tiles the first time their board is opened.
        IReadOnlyList<SavedTile> Board(UserContext ctx)
        {
            lock (seedLock)
            {
                if (seeded.Add(ctx.UserId) && !store.ForOwner(ctx).Any(t => IsBoard(t.Spec)))
                    foreach (var (login, tile) in StarterTiles.Load().Where(s => s.Login == ctx.Login))
                    {
                        try { store.Add(ctx, crm.TileValidator.Validate(tile, ctx), TileState.Saved, crm.Clock.GetUtcNow()); }
                        catch (SpecRejectedException) { /* a starter the role can no longer run is skipped */ }
                    }
            }
            return store.ForOwner(ctx);
        }

        // Tiles bound to rows ($row/$rows) only run on their screen's row routes; here they look missing.
        SavedTile Owned(int id, UserContext ctx)
        {
            var t = store.Find(id, ctx) ?? throw new NotFoundException($"tile {id}");
            if (Core.Anchors.AnchorTargets.IsRowBound(t.Spec.Anchor))
                throw new NotFoundException($"tile {id}");
            return t;
        }

        object Detail(SavedTile t, UserContext ctx, RunRequest? body) => TileDetail(crm, t, ctx, body);

        api.MapGet("/tiles", (HttpContext http) =>
        {
            var ctx = user(http);
            return Board(ctx).Where(t => IsBoard(t.Spec)).Select(t => Card(crm, t, ctx));
        });

        api.MapGet("/tiles/{id:int}", (int id, HttpContext http) =>
        {
            var ctx = user(http);
            return Detail(Owned(id, ctx), ctx, null);
        });

        api.MapPost("/tiles/{id:int}/run", (int id, RunRequest? body, HttpContext http) =>
        {
            var ctx = user(http);
            Owned(id, ctx);
            return Detail(store.Used(id, ctx), ctx, body);
        });

        api.MapPost("/tiles/{id:int}/actions/{index:int}/preview", (int id, int index, ActionRequest body, HttpContext http) =>
        {
            var ctx = user(http);
            var t = Owned(id, ctx);
            var plan = crm.Tiles.Preview(t.Spec, index, body.RowIds ?? [], ctx, ViewEngine.ParseArgs(body.Args));
            return new { effects = plan.Effects, notes = plan.Notes };
        });

        api.MapPost("/tiles/{id:int}/actions/{index:int}/execute", (int id, int index, ActionRequest body, HttpContext http) =>
        {
            var ctx = user(http);
            var t = Owned(id, ctx);
            if (t.State != TileState.Saved)
                throw new ConflictException(Pick(ctx, "najpierw dodaj kafelek na tablicę", "add the tile to your board first"));
            var outcome = crm.Tiles.Execute(t.Id, t.Spec, index, body.RowIds ?? [], ctx, ViewEngine.ParseArgs(body.Args));
            store.Used(id, ctx);
            return outcome;
        });

        // Sentence -> tile copilot -> tile validator -> draft tile. A refusal is an answer (422 with reasons).
        api.MapPost("/copilot/tile", async (CopilotRequest body, HttpContext http, CancellationToken ct) =>
        {
            var ctx = user(http);
            if (crm.Acl.Role(ctx.Role)?.CanComposeViews != true)
                throw new AccessDeniedException(Pick(ctx, "ta rola nie może tworzyć własnych kafelków", "this role may not compose tiles"));
            if (string.IsNullOrWhiteSpace(body.Intent) || body.Intent.Length > 500)
                throw new BusinessRuleException(Pick(ctx, "opis kafelka: 1–500 znaków", "tile description: 1–500 characters"));

            var raw = await planner.PlanTileAsync(body.Intent, ctx, crm.Catalog(ctx), crm.ActionsFor(ctx), ct);
            TileSpec spec;
            try
            {
                var parsed = raw.Deserialize<TileSpec>(TileSpec.Json)
                    ?? throw new SpecRejectedException([Pick(ctx, "pusty plan kafelka", "empty tile plan")]);
                spec = crm.TileValidator.Validate(parsed, ctx);
            }
            catch (SpecRejectedException e) { return Results.UnprocessableEntity(new { error = "rejected", reasons = e.Reasons, spec = raw }); }
            catch (JsonException e)
            {
                return Results.UnprocessableEntity(new
                {
                    error = "rejected",
                    reasons = new[] { Pick(ctx, "copilot zwrócił niepełny kafelek: ", "the copilot returned an incomplete tile: ") + e.Message },
                    spec = raw,
                });
            }
            var tile = store.Add(ctx, spec, TileState.Draft, crm.Clock.GetUtcNow());
            return Results.Ok(Detail(tile, ctx, null));
        });

        api.MapPost("/tiles/{id:int}/save", (int id, SaveRequest? body, HttpContext http) =>
        {
            var ctx = user(http);
            var title = body?.Title?.Trim();
            if (title is { Length: > 80 }) throw new BusinessRuleException(Pick(ctx, "nazwa: najwyżej 80 znaków", "name: at most 80 characters"));
            // An anchored draft takes a place only if the place still has room (drafts do not count until saved).
            if (store.Find(id, ctx) is { State: TileState.Draft, Spec.Anchor: { } place } && !IsBoard(store.Find(id, ctx)!.Spec)
                && store.ForOwner(ctx).Count(o => o.Id != id && o.State == TileState.Saved && o.Spec.Anchor is { } p
                    && p.Target == place.Target && p.Screen == place.Screen && p.Field == place.Field) >= AnchorsApi.Capacity(place.Target))
                throw new BusinessRuleException(Pick(ctx,
                    $"w tym miejscu jest już {AnchorsApi.Capacity(place.Target)} elementów; usuń któryś",
                    $"this place already holds {AnchorsApi.Capacity(place.Target)} items; remove one"));
            var t = store.Update(id, ctx, t => t with
            {
                State = TileState.Saved,
                Spec = string.IsNullOrEmpty(title) ? t.Spec : t.Spec with { Title = title, TitleEn = null },
            });
            return new { tile = Summary(t, ctx) };
        });

        api.MapDelete("/tiles/{id:int}", (int id, HttpContext http) =>
            store.Remove(id, user(http)) ? Results.NoContent() : throw new NotFoundException($"tile {id}"));

        api.MapGet("/outbox", (HttpContext http) => crm.Outbox.For(user(http)).Select(OutboxDto));

        api.MapPost("/outbox/{id:int}/undo", (int id, HttpContext http) =>
        {
            var m = crm.Outbox.Undo(id, user(http));
            return new { m.Id, status = Lower(m.Status) };
        });

        api.MapGet("/actions/log", (HttpContext http) => crm.ActionLog.For(user(http)));
    }

    /// <summary>Board tiles: no anchor, or anchored to the board itself. Anchored ones live on their screens.</summary>
    internal static bool IsBoard(TileSpec spec) => spec.Anchor is null || spec.Anchor.Target == Core.Anchors.AnchorTargets.Board;

    /// <summary>A tile as the board (or a banner) draws it; null face = asleep (the ACL or the place changed).</summary>
    internal static object Card(CrmApp crm, SavedTile t, UserContext ctx)
    {
        object? face;
        try { face = Face(crm.Tiles.Run(t.Spec, ctx).Face, t.Spec); }
        catch (Exception e) when (e is SpecRejectedException or AccessDeniedException or NotFoundException) { face = null; }
        return new
        {
            t.Id,
            title = Title(t.Spec, ctx),
            t.Spec.Icon,
            state = State(t),
            face,
            actions = t.Spec.Actions.Select((a, i) => new { index = i, a.Action, label = a.LabelFor(ctx) }),
            t.Spec.Autonomy,
        };
    }

    /// <summary>Tile detail: run, face, manifest, recipe, log. <paramref name="ctx"/> carries bound rows for row anchors.</summary>
    internal static object TileDetail(CrmApp crm, SavedTile t, UserContext ctx, RunRequest? body)
    {
        var run = crm.Tiles.Run(t.Spec, ctx, ViewEngine.ParseArgs(body?.Args));
        return new
        {
            tile = Summary(t, ctx),
            spec = t.Spec with
            {
                Title = Title(t.Spec, ctx),
                Face = t.Spec.Face with
                {
                    Unit = t.Spec.Face.Unit is null ? null : t.Spec.Face.UnitFor(ctx),
                    Template = t.Spec.Face.Template is null ? null : t.Spec.Face.TemplateFor(ctx),
                },
                View = t.Spec.View.Shown(crm.Data.Schema.Text, ctx),
                Actions = t.Spec.Actions.Select(a => a with
                {
                    Label = a.LabelFor(ctx),
                    Params = a.Params.ToDictionary(p => p.Key, p => crm.Data.Schema.Text.L(p.Value, ctx)),
                }).ToList(),
            },
            result = run.Result,
            face = Face(run.Face, t.Spec),
            manifest = crm.Tiles.Manifest(t.Spec, ctx),
            recipe = crm.Tiles.Recipe(t.Spec, ctx),
            log = crm.ActionLog.ForTile(t.Id, ctx),
            row = ctx.Rows?.Label,
        };
    }

    internal static object Summary(SavedTile t, UserContext ctx) =>
        new { t.Id, title = Title(t.Spec, ctx), t.Spec.Icon, state = State(t), t.Uses, t.CreatedAt };

    /// <summary>The face as the board draws it; a counter's unit travels as <c>unit</c>.</summary>
    internal static object Face(TileFaceValue f, TileSpec spec) => new
    {
        f.Kind, f.Count, f.Attention,
        text = f.Kind == "counter" ? null : f.Text,
        unit = f.Kind == "counter" ? f.Text : null,
        f.Bars, f.DaysLeft, f.Items,
    };

    private static object OutboxDto(OutboxMessage m) => new
    {
        m.Id, m.TileId, m.ToName, m.ToEmail, m.Subject, m.Body, m.Kind,
        status = Lower(m.Status), m.CreatedAt, m.SendAfter,
    };

    internal static string Title(TileSpec spec, UserContext ctx) => ctx.English && spec.TitleEn is { } en ? en : spec.Title;
    internal static string State(SavedTile t) => t.State == TileState.Saved ? "saved" : "draft";
    private static string Lower(OutboxStatus s) => s.ToString().ToLowerInvariant();
    internal static string Pick(UserContext ctx, string pl, string en) => ctx.English ? en : pl;
}

public sealed record ActionRequest(int[]? RowIds, JsonElement? Args);
