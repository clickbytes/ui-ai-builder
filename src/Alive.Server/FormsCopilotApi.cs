using System.Text.Json;
using Alive.Copilot;
using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Data;
using Alive.Core.Forms;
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

    private static int? FirstTicked(AnchorPlace a) => a.RowIds is { Length: > 0 } ids ? ids[0] : null;

    /// <summary>
    /// What the data model says about fields, whatever the plan says: a field with a model compute (an absence's days) is
    /// computed, an internal field (an absence's status) is left out of the root of a create form (the system sets it).
    /// </summary>
    internal static FormSpec ModelRules(FormSpec spec, Alive.Core.Metadata.DataSchema schema)
    {
        var root = schema.Find(spec.Root.Entity);
        if (root is null || spec.Sections is null) return spec;
        var create = spec.Mode == FormModes.Create;
        // A model compute may only be used when every field it reads is in the form's root too.
        var inRoot = spec.Sections.Where(s => s?.Part == "root" && s.Fields is not null).SelectMany(s => s.Fields.Select(f => f.Field)).ToHashSet();
        static bool RefsIn(string compute, HashSet<string> fields) =>
            System.Text.RegularExpressions.Regex.Matches(compute, "\"ref\":\"root\\.(\\w+)\"").All(m => fields.Contains(m.Groups[1].Value));
        var sections = spec.Sections.Select(s =>
        {
            if (s?.Fields is null || s.Part != "root") return s;
            var fields = s.Fields
                .Where(f => !(create && root.Field(f.Field) is { Internal: true }))
                .Select(f => root.Field(f.Field) is { Compute: { } c } && f.Compute is null && RefsIn(c, inRoot)
                    ? f with { Compute = JsonDocument.Parse(c).RootElement.Clone(), RequiredWhen = null, Default = null }
                    : f)
                .ToList();
            return s with { Fields = fields };
        }).Where(s => s is null || s.Fields is null || s.Fields.Count > 0).ToList();
        return spec with { Sections = sections! };
    }

    private static readonly string[] SearchWords =
        ["znajd", "wyszuk", "szukaj", "wybierz", "wskaz", "istniej", "lookup", "find", "search", "pick", "existing", "select"];

    /// <summary>
    /// The request asks to search for the record first ("find a customer and add an address"): a search word comes before
    /// the record's name (<paramref name="rootAt"/>). "Add a contact, searching for the customer" creates a contact instead.
    /// </summary>
    internal static bool Searches(string? intent, int rootAt) =>
        intent is not null && SearchWords.Select(w => intent.IndexOf(w, StringComparison.OrdinalIgnoreCase))
            .Any(i => i >= 0 && i < rootAt);

    /// <summary>
    /// The root of a ribbon form with no selection: an entity related to the screen's (it has a lookup to it and the role
    /// may create it) whose name the request mentions first, e.g. "kontakt" on Customers; else the screen's own entity.
    /// </summary>
    internal static (string Entity, int At) RibbonRoot(CrmApp crm, UserContext ctx, string screenEntity, string? intent)
    {
        if (string.IsNullOrWhiteSpace(intent)) return (screenEntity, int.MaxValue);
        var schema = crm.Data.Schema;
        var en = ctx with { Language = "en" };
        static string Stem(string word) => word.Length > 5 ? word[..5] : word;
        int Mention(Alive.Core.Metadata.EntityMeta e) => new[] { e.Name, e.Label, schema.Text.L(e.Label, en) }.Concat(CrmAnchorTargets.RowWords(e.Name))
            .Select(w => intent.IndexOf(Stem(w.ToLowerInvariant()), StringComparison.OrdinalIgnoreCase))
            .Where(i => i >= 0).DefaultIfEmpty(int.MaxValue).Min();
        var candidates = schema.Entities
            .Where(e => e.Name == screenEntity || (e.Fields.Any(f => f.Lookup == screenEntity)
                && crm.Acl.Scope(ctx.Role, e.Name, Operation.Create) != RowScope.None))
            .Select(e => (e.Name, At: Mention(e)))
            .Where(c => c.At < int.MaxValue)
            .OrderBy(c => c.At).ToList();
        // "find a customer and add an address": the record searched for is named first, the related rows come later.
        return candidates.Count > 0 ? candidates[0] : (screenEntity, int.MaxValue);
    }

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
            if (target is not (AnchorTargets.RowAction or AnchorTargets.Banner or AnchorTargets.Menu or AnchorTargets.Board or AnchorTargets.Ribbon))
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    "formularz można zbudować w menu wiersza (⋯), na pasku nad listą, na wstążce, w menu albo na tablicy",
                    "a form can be built in a row menu (⋯), on the banner above a list, on the ribbon, in the menu or on the board"));
            // A ribbon form creates a record (no selection) or edits the one ticked row; it is planned like a banner or a row menu form.
            var selection = target == AnchorTargets.Ribbon ? a.Selection ?? RibbonSelection.None : null;
            if (selection is not (null or RibbonSelection.None or RibbonSelection.Single))
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    "formularz na wstążce działa bez zaznaczenia albo dla jednego wiersza", "a ribbon form works with no selection or for one ticked row"));
            var shape = selection == RibbonSelection.Single ? AnchorTargets.RowAction : target == AnchorTargets.Ribbon ? AnchorTargets.Banner : target;
            if (a.Screen is null) throw new BusinessRuleException(TilesApi.Pick(ctx, "brak ekranu", "no screen given"));
            var screen = crm.Screen(a.Screen, ctx) ?? throw new NotFoundException($"screen {a.Screen}");
            var entity = screen.Spec.Entity;
            // A ribbon button that works with no selection may create or search for a row of the screen's entity or of an
            // entity related to it ("new contact" on Customers), chosen from the words of the request; never from the model.
            var pick = false;
            if (target == AnchorTargets.Ribbon && selection == RibbonSelection.None)
            {
                (entity, var at) = RibbonRoot(crm, ctx, entity, body.Intent);
                pick = Searches(body.Intent, at);
            }
            if (target is AnchorTargets.RowAction or AnchorTargets.Banner or AnchorTargets.Ribbon
                && crm.AnchorTargets.Find(target, screen.Id, ctx) is null
                || (selection == RibbonSelection.Single && crm.AnchorTargets.Find(target, screen.Id, ctx)?.Fields.Contains(selection) != true))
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
                _ => new Anchor { Target = target, Screen = screen.Id, Selection = selection },
            };

            bool SamePlace(SavedForm f) => f.Spec.Anchor?.Target == anchor?.Target && f.Spec.Anchor?.Screen == anchor?.Screen
                && f.Spec.Anchor?.Field == anchor?.Field && f.Spec.Root.Entity == entity;
            var here = store.ForOwner(ctx).Where(SamePlace).ToList();
            var perPlace = target == AnchorTargets.Ribbon ? AnchorsApi.PerRibbon : PerPlace;
            if (here.Count(f => f.State == TileState.Saved) >= perPlace)
                throw new BusinessRuleException(TilesApi.Pick(ctx,
                    $"w tym miejscu jest już {perPlace} formularzy; usuń któryś", $"this place already holds {perPlace} forms; remove one"));
            foreach (var old in here.Where(f => f.State == TileState.Draft)) store.Remove(old.Id, ctx);

            // The row: for a row menu, the one the user opened (else the first visible row, for the preview).
            int? rowId = null;
            string? rowLabel = null;
            if (shape == AnchorTargets.RowAction)
            {
                rowId = a.RowId ?? FirstTicked(a) ?? crm.Engine.Execute(screen.Spec, ctx).Rows.Select(r => r[ViewEngine.KeyColumn] as int?).FirstOrDefault();
                if ((a.RowId ?? FirstTicked(a)) is { } rid) rowLabel = crm.Binder.Bind(ctx, entity, [rid]).Rows?.Label;
            }

            var place = new FormPlanContext(shape, screen.Id, crm.Data.Schema.Text.L(screen.Spec.Title, ctx), entity, rowLabel, pick);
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
                    Root = new FormRoot { Entity = entity, Pick = pick },
                    Mode = place.Edit ? FormModes.Edit : FormModes.Create,
                };
                spec = ModelRules(spec, crm.Data.Schema);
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
            if (pick) rowId = crm.Engine.Execute(new ViewSpec
            {
                Title = entity, Component = "table", Entity = entity, Columns = ["id"], Sort = new SortSpec { Field = "id" }, Limit = 1,
            }, ctx).Rows.Select(r => r[ViewEngine.KeyColumn] as int?).FirstOrDefault();   // the preview shows the first row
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
