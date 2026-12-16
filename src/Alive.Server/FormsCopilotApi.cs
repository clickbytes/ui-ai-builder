using System.Text.Json;
using Alive.Copilot;
using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Core.Planning;
using Alive.Core.Query;
using Alive.Core.Tiles;
using Alive.Crm.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Alive.Server;

/// <summary>
/// The form copilot and paste-and-fill (N8, docs/FORMS.md). A sentence said at a place becomes a DRAFT form: the server fixes
/// the place, the root entity and the mode, the model only proposes title, parts, sections, checks and commands, and the
/// form validator for the caller decides. Fill proposes values from pasted text for the editable, visible fields of a
/// form and never writes anything.
/// </summary>
internal static class FormsCopilotApi
{
    public const int PerPlace = 3;

    public sealed record FormCopilotRequest(string? Intent, AnchorPlace? Anchor);
    public sealed record FillRequest(string? Text);

    public static void Map(RouteGroupBuilder api, CrmApp crm, object planner, FormStore store, Func<HttpContext, UserContext> user)
    {
        // POST /api/copilot/form {intent, anchor {target, screen, rowId?, section?}}
        api.MapPost("/copilot/form", async (FormCopilotRequest body, HttpContext http, CancellationToken ct) =>
        {
            var ctx = user(http);
            if (crm.Acl.Role(ctx.Role)?.CanComposeViews != true)
                throw new AccessDeniedException(TilesApi.Pick(ctx, "ta rola nie może tworzyć formularzy", "this role may not build forms"));
            if (string.IsNullOrWhiteSpace(body.Intent) || body.Intent.Length > 500)
                throw new BusinessRuleException(TilesApi.Pick(ctx, "opis: 1–500 znaków", "description: 1–500 characters"));
            if (planner is not IFormPlanner formPlanner)
                throw new PlannerException(TilesApi.Pick(ctx, "ten copilot nie buduje formularzy", "this copilot cannot build forms"));
            if (body.Anchor is not { } a || string.IsNullOrWhiteSpace(a.Target))
                throw new BusinessRuleException(TilesApi.Pick(ctx, "brak miejsca (anchor)", "no place given (anchor)"));

            // The place and the root entity are the server's: from the application's catalog of places, never from the model.
            var target = a.Target;
            if (target is not (AnchorTargets.RowAction or AnchorTargets.Banner or AnchorTargets.Menu or AnchorTargets.Board))
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    "formularz można zbudować w menu wiersza (⋯), na pasku nad listą, w menu albo na tablicy",
                    "a form can be built in a row menu (⋯), on the banner above a list, in the menu or on the board"));
            if (a.Screen is null) throw new BusinessRuleException(TilesApi.Pick(ctx, "brak ekranu", "no screen given"));
            var screen = crm.Screen(a.Screen, ctx) ?? throw new NotFoundException($"screen {a.Screen}");
            var entity = screen.Spec.Entity;
            if (target is AnchorTargets.RowAction or AnchorTargets.Banner
                && crm.AnchorTargets.Find(target, screen.Id, ctx) is null)
                throw new NotFoundException($"place {target} on {screen.Id}");

            Anchor? anchor = target switch
            {
                AnchorTargets.Board => null,
                // A menu section must be one the menu has (no free text: it also keys the per-place limit).
                AnchorTargets.Menu => new Anchor
                {
                    Target = target, Screen = CrmAnchorTargets.MenuScreen,
                    Field = a.Section is null ? null : BuiltInScreens.All.Select(s => s.Section).Contains(a.Section) ? a.Section
                        : throw new BusinessRuleException(TilesApi.Pick(ctx, "nieznana sekcja menu", "unknown menu section")),
                },
                _ => new Anchor { Target = target, Screen = screen.Id },
            };

            bool SamePlace(SavedForm f) => f.Spec.Anchor?.Target == anchor?.Target && f.Spec.Anchor?.Screen == anchor?.Screen
                && f.Spec.Anchor?.Field == anchor?.Field && f.Spec.Root.Entity == entity;
            var here = store.ForOwner(ctx).Where(SamePlace).ToList();
            if (here.Count(f => f.State == TileState.Saved) >= PerPlace)
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    $"w tym miejscu jest już {PerPlace} formularze; usuń któryś", $"this place already holds {PerPlace} forms; remove one"));
            foreach (var old in here.Where(f => f.State == TileState.Draft)) store.Remove(old.Id, ctx);

            // The row: for a row menu, the one the user opened (else the first visible row, for the preview).
            int? rowId = null;
            string? rowLabel = null;
            if (target == AnchorTargets.RowAction)
            {
                rowId = a.RowId ?? crm.Engine.Execute(screen.Spec, ctx).Rows.Select(r => r[ViewEngine.KeyColumn] as int?).FirstOrDefault();
                if (a.RowId is { } rid) rowLabel = crm.Binder.Bind(ctx, entity, [rid]).Rows?.Label;
            }

            var place = new FormPlanContext(target, screen.Id, screen.Spec.Title, entity, rowLabel);
            var catalog = FormPlan.Catalog(crm.Data.Schema, crm.Acl, ctx, entity);
            var commands = crm.FormCommands.For(ctx, crm.Acl)
                .Select(c => new CommandInfo(c.Name, c.Description, c.Args, c.Results)).ToList();
            var raw = await formPlanner.PlanFormAsync(body.Intent, ctx, catalog, commands, place, ct);

            FormSpec spec;
            try
            {
                var parsed = raw.Deserialize<FormSpec>(FormSpec.Json)
                    ?? throw new JsonException(TilesApi.Pick(ctx, "pusty plan", "empty plan"));
                spec = parsed with
                {
                    Anchor = anchor,
                    Root = new FormRoot { Entity = entity },
                    Mode = FormPlan.ModeFor(target),
                };
            }
            catch (JsonException e)
            {
                return Results.UnprocessableEntity(new
                {
                    error = "rejected",
                    reasons = new[] { TilesApi.Pick(ctx, "copilot zwrócił niepełny plan: ", "the copilot returned an incomplete plan: ") + e.Message },
                    spec = raw,
                });
            }

            var verdict = crm.FormValidator.Validate(spec, ctx);
            if (!verdict.Ok) return Results.UnprocessableEntity(new { error = "rejected", reasons = verdict.Reasons, spec = raw });

            var form = store.Add(ctx, spec, TileState.Draft, crm.Clock.GetUtcNow());
            object? preview = null;
            if (spec.Mode == FormModes.Create || rowId is not null)
            {
                var load = crm.Forms.Load(spec, spec.Mode == FormModes.Create ? null : rowId, ctx);
                preview = new
                {
                    id = form.Id, state = "draft", form = load.Form, values = load.Values, fieldStates = load.States,
                    today = load.Today.ToString("yyyy-MM-dd"), rowId = spec.Mode == FormModes.Create ? null : rowId,
                };
            }
            return Results.Ok(new
            {
                form = new
                {
                    id = form.Id, title = spec.TitleFor(ctx), icon = spec.Icon, mode = spec.Mode,
                    state = "draft", anchor = spec.Anchor,
                },
                preview,
                notes = verdict.Notes,
            });
        });

        // POST /api/forms/{id}/fill {text}: suggestions only, for fields the user could type into; never writes.
        api.MapPost("/forms/{id:int}/fill", async (int id, FillRequest body, HttpContext http, CancellationToken ct) =>
        {
            var ctx = user(http);
            var f = store.Find(id, ctx) ?? throw new NotFoundException($"form {id}");
            if (string.IsNullOrWhiteSpace(body.Text) || body.Text.Length > FormFill.MaxText)
                throw new BusinessRuleException(TilesApi.Pick(ctx, $"tekst: 1–{FormFill.MaxText} znaków", $"text: 1–{FormFill.MaxText} characters"));
            if (planner is not IFormFiller filler)
                throw new PlannerException(TilesApi.Pick(ctx, "ten copilot nie wypełnia formularzy", "this copilot cannot fill forms"));

            var verdict = crm.FormValidator.Validate(f.Spec, ctx);
            if (!verdict.Ok) return Results.UnprocessableEntity(new { error = "rejected", reasons = verdict.Reasons });
            var fields = FormFill.Fields(verdict);
            if (fields.Count == 0) return Results.Ok(new { suggestions = new Dictionary<string, string>() });

            var raw = filler is IFormFieldFiller typed
                ? await typed.FillAsync(body.Text, fields, verdict.Filtered, ctx, ct)
                : await filler.FillAsync(body.Text, verdict.Filtered, ctx, ct);
            // Whatever the filler said, only editable visible paths with values that fit their type get through.
            return Results.Ok(new { suggestions = FormFill.Sanitize(raw, fields) });
        });
    }
}
