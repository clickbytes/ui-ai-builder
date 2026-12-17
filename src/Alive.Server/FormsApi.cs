using System.Text.Json;
using System.Text.Json.Nodes;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Core.Tiles;
using Alive.Crm.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Alive.Server;

/// <summary>
/// Forms (docs/FORMS.md): popups over an aggregate with rules, commands and an atomic write. Every endpoint
/// re-validates the form for the caller's role, re-evaluates the rules on the server and writes only through
/// SecureDataSource.Write. Forms are private to their owners like tiles; starter forms are seeded per user.
/// </summary>
internal static class FormsApi
{
    // Values arrive as a JsonElement and become a case-sensitive JsonObject: "name" and "Name" are different keys
    // (the web defaults would build a case-insensitive object and fail with a 500 on such duplicates).
    public sealed record FormRequest(int? RowId, JsonElement? Values, int? Index)
    {
        public JsonObject? Object => Values is { ValueKind: JsonValueKind.Object } v ? JsonObject.Create(v) : null;
    }
    public sealed record SaveFormRequest(string? Title);

    public static Action<UserContext> Map(RouteGroupBuilder api, CrmApp crm, FormStore store, QuickForms quick, Func<HttpContext, UserContext> user)
    {
        var seeded = new HashSet<int>();
        var seedLock = new object();

        // Starter forms (starter-forms.json) become the user's own saved forms the first time forms are listed or an
        // anchored place is opened, for roles the form is valid for.
        void Seed(UserContext ctx)
        {
            lock (seedLock)
            {
                if (!seeded.Add(ctx.UserId) || store.ForOwner(ctx).Any(f => f.State == TileState.Saved)) return;
                foreach (var spec in StarterForms.All)
                    if (crm.FormValidator.Validate(spec, ctx).Ok)
                        store.Add(ctx, spec, TileState.Saved, crm.Clock.GetUtcNow());
            }
        }

        bool CanUpdate(string entityName, int rowId, UserContext ctx)
        {
            var entity = crm.Data.Schema.Get(entityName);
            return crm.Context.Find(entity.ClrType, rowId) is { } row && crm.Data.Allows(entity.Name, Operation.Update, row, ctx);
        }

        // Quick-create forms (RecordsApi) are served like stored ones but are never listed, saved again or deleted.
        SavedForm Owned(int id, UserContext ctx) => quick.Find(id, ctx) ?? store.Find(id, ctx) ?? throw new NotFoundException($"form {id}");
        JsonObject Values(FormRequest body) => body.Object ?? throw new BadHttpRequestException("values must be an object");

        object Summary(SavedForm f, UserContext ctx) => new
        {
            id = f.Id, title = f.Spec.TitleFor(ctx), icon = f.Spec.Icon, mode = f.Spec.Mode,
            state = f.State.ToString().ToLowerInvariant(), anchor = f.Spec.Anchor,
        };

        object Fields(IReadOnlyList<FormError> errors) => new { error = "invalid", errors = errors.Select(e => new { path = e.Path, message = e.Message }) };

        // Errors specific to forms become their HTTP answers here; the rest go to the shared handler.
        async Task<IResult> Guard(Func<Task<IResult>> run)
        {
            try { return await run(); }
            catch (FormRefusedException r) { return Results.UnprocessableEntity(new { error = "rejected", reasons = r.Reasons }); }
            catch (FormValidationException v) { return Results.UnprocessableEntity(Fields(v.Errors)); }
            catch (WriteConflictException c)
            {
                return Results.Conflict(new
                {
                    error = "conflict",
                    conflict = new { entity = c.Entity, id = c.Id, fields = c.Fields.Select(f => new { field = f.Field, label = f.Label, mine = f.Mine, theirs = f.Theirs }) },
                });
            }
        }
        IResult Sync(Func<IResult> run) => Guard(() => Task.FromResult(run())).GetAwaiter().GetResult();

        api.MapGet("/forms", (HttpContext http) =>
        {
            var ctx = user(http);
            Seed(ctx);
            return store.ForOwner(ctx).Where(f => f.Spec.Anchor is null).Select(f => Summary(f, ctx));
        });

        api.MapGet("/forms/{id:int}/load", (int id, int? rowId, HttpContext http) => Sync(() =>
        {
            var ctx = user(http);
            var f = Owned(id, ctx);
            // A form that picks its record (root.pick) opened without one: the dialog asks for it first (no values yet).
            if (f.Spec.Root.Pick && rowId is null)
            {
                var root = crm.Data.Schema.Get(f.Spec.Root.Entity);
                return Results.Ok(new
                {
                    id = f.Id, state = f.State.ToString().ToLowerInvariant(), form = crm.Forms.Check(f.Spec, ctx).Filtered,
                    pick = new { entity = root.Name, label = crm.Data.Schema.Text.L(root.Label, ctx) },
                });
            }
            var load = crm.Forms.Load(f.Spec, rowId, ctx);
            return Results.Ok(new
            {
                id = f.Id, state = f.State.ToString().ToLowerInvariant(),
                form = load.Form, values = load.Values, fieldStates = load.States, today = load.Today.ToString("yyyy-MM-dd"),
                // The root row the user may read but not update (another rep's customer): the dialog opens read-only.
                readOnly = rowId is { } rid && f.Spec.Mode == FormModes.Edit && !CanUpdate(f.Spec.Root.Entity, rid, ctx),
            });
        }));

        api.MapPost("/forms/{id:int}/evaluate", (int id, FormRequest body, HttpContext http) => Sync(() =>
        {
            var ctx = user(http);
            var e = crm.Forms.Evaluate(Owned(id, ctx).Spec, body.RowId, Values(body), ctx);
            return Results.Ok(new { values = e.Values, states = e.States, errors = e.Errors.Select(x => new { path = x.Path, message = x.Message }) });
        }));

        api.MapPost("/forms/{id:int}/commands/{name}", (int id, string name, FormRequest body, HttpContext http, CancellationToken ct) => Guard(async () =>
        {
            var ctx = user(http);
            var (set, result) = await crm.Forms.RunCommand(Owned(id, ctx).Spec, name, Values(body), body.RowId, body.Index, ctx, ct);
            return Results.Ok(new { set, warnings = result.Warnings, links = result.Links });
        }));

        api.MapPost("/forms/{id:int}/preview", (int id, FormRequest body, HttpContext http) => Sync(() =>
        {
            var ctx = user(http);
            return Results.Ok(new { diff = crm.Forms.Preview(Owned(id, ctx).Spec, body.RowId, Values(body), ctx) });
        }));

        api.MapPost("/forms/{id:int}/submit", (int id, FormRequest body, HttpContext http, CancellationToken ct) => Guard(async () =>
        {
            var ctx = user(http);
            var f = Owned(id, ctx);
            if (f.State != TileState.Saved)
                throw new ConflictException(TilesApi.Pick(ctx, "najpierw dodaj formularz", "add the form first"));
            var (result, rootId) = crm.Forms.Submit(f.Spec, body.RowId, Values(body), ctx);
            var notes = await crm.Forms.AfterSave(f.Spec, rootId, ctx, ct);
            if (quick.Find(f.Id, ctx) is null) store.Used(f.Id, ctx);
            return Results.Ok(new { diff = result.Diff, rootId, notes });
        }));

        api.MapPost("/forms/{id:int}/save", (int id, SaveFormRequest? body, HttpContext http) =>
        {
            var ctx = user(http);
            var title = body?.Title?.Trim();
            if (title is { Length: > 80 }) throw new BusinessRuleException(TilesApi.Pick(ctx, "nazwa: najwyżej 80 znaków", "name: at most 80 characters"));
            var f = store.Update(id, ctx, f => f with
            {
                State = TileState.Saved,
                Spec = string.IsNullOrEmpty(title) ? f.Spec : f.Spec with { Title = title, TitleEn = null },
            });
            return new { form = Summary(f, ctx) };
        });

        api.MapDelete("/forms/{id:int}", (int id, HttpContext http) =>
            store.Remove(id, user(http)) ? Results.NoContent() : throw new NotFoundException($"form {id}"));

        return Seed;
    }
}
