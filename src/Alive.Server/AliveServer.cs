using System.Text;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Planning;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Forms;
using Alive.Core.Tiles;
using Alive.Core.Views;
using Alive.Crm.App;
using Alive.Crm.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Alive.Server;

public sealed record AliveOptions
{
    /// <summary>Folder with the static frontend (index.html), or null for API only.</summary>
    public string? FrontendPath { get; init; }
    public string FrontendName { get; init; } = "none";
    public string Urls { get; init; } = "http://localhost:5080";

    /// <summary>File the user views persist to; null keeps them in memory.</summary>
    public string? ViewsFile { get; init; }

    public IViewPlanner? Planner { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public string? AclJson { get; init; }
    public bool UseTestServer { get; init; }
}

/// <summary>
/// The running application: the normal micro-CRM (screens and actions) and the live views
/// a user composes at runtime with the copilot.
/// </summary>
public static class AliveServer
{
    public static WebApplication Build(AliveOptions options, Action<IWebHostBuilder>? configureHost = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(options.Urls);
        configureHost?.Invoke(builder.WebHost);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<JsonOptions>(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        });

        var crm = new CrmApp(options.Clock, options.AclJson);
        var planner = options.Planner ?? new RuleBasedPlanner();
        IViewStore store = new ViewStore(options.ViewsFile);
        builder.Services.AddSingleton(crm);
        builder.Services.AddSingleton(planner);
        builder.Services.AddSingleton(store);

        var app = builder.Build();
        app.UseExceptionHandler(e => e.Run(WriteError));

        if (options.FrontendPath is { } path && Directory.Exists(path))
        {
            var files = new PhysicalFileProvider(Path.GetFullPath(path));
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        }

        // A planner with an unmet prerequisite (opencode not installed) blocks the whole API.
        var prerequisite = planner as IPlannerPrerequisite;
        app.Use(async (http, next) =>
        {
            var path = http.Request.Path;
            if (prerequisite is not null && path.StartsWithSegments("/api")
                && !path.StartsWithSegments("/api/setup") && !path.StartsWithSegments("/api/info")
                && prerequisite.Check() is { Ready: false } missing)
            {
                http.Response.StatusCode = 503;
                await http.Response.WriteAsJsonAsync(new { error = "setup", message = $"{missing.Tool} is not installed: {missing.Install}" });
                return;
            }
            await next();
        });

        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api") && !http.Request.Path.StartsWithSegments("/api/setup") && !http.Request.Path.StartsWithSegments("/api/users")
                && !http.Request.Path.StartsWithSegments("/api/info"))
            {
                var ctx = crm.Login(http.Request.Headers["X-User"].FirstOrDefault());
                if (ctx is null)
                {
                    http.Response.StatusCode = 401;
                    await http.Response.WriteAsJsonAsync(new { error = "unauthorized", message = "unknown user (X-User header)" });
                    return;
                }
                var lang = http.Request.Headers["X-Lang"].FirstOrDefault() == "pl" ? "pl" : "en"; // English by default
                var localized = ctx with { Language = lang };
                http.Items[typeof(UserContext)] = localized with { DisplayName = crm.Data.Schema.Text.L(ctx.DisplayName, localized) };
            }
            await next();
        });

        MapApi(app, crm, planner, store, options);
        var tileStore = new TileStore(options.ViewsFile is { } views
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(views))!, "tiles.json")
            : null);
        TilesApi.Map(app.MapGroup("/api"), crm, planner as ITilePlanner ?? new RuleBasedPlanner(), tileStore, User);
        var formStore = new FormStore(options.ViewsFile is { } formsAt
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(formsAt))!, "forms.json") : null);
        var quickForms = new QuickForms();
        var seedForms = FormsApi.Map(app.MapGroup("/api"), crm, formStore, quickForms, User);
        RecordsApi.Map(app.MapGroup("/api"), crm, quickForms, User);
        FormsCopilotApi.Map(app.MapGroup("/api"), crm, planner, formStore, User);
        FormsStepsApi.Map(app.MapGroup("/api"), crm, formStore, User);
        FormsAuditApi.Map(app.MapGroup("/api"), crm, new AuditLog(options.ViewsFile is { } auditAt
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(auditAt))!, "audit.json") : null, options.Clock), User);
        AnchorsApi.Map(app.MapGroup("/api"), crm, planner as IAnchorPlanner ?? (object)new RuleBasedPlanner() as IAnchorPlanner, tileStore, User,
            formStore, seedForms);
        return app;
    }

    private static UserContext User(HttpContext http) => (UserContext)http.Items[typeof(UserContext)]!;

    private static void MapApi(WebApplication app, CrmApp crm, IViewPlanner planner, IViewStore store, AliveOptions options)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/setup", () => (planner as IPlannerPrerequisite)?.Check() ?? new PrerequisiteStatus(true, planner.Name, "", ""));

        api.MapGet("/info", () => new { app = "Alive micro-CRM", frontend = options.FrontendName, planner = planner.Name, today = crm.Today });

        api.MapGet("/users", (HttpContext http) =>
        {
            // Before a user is chosen there is no context: the language comes from the header (English by default).
            var lang = new UserContext(0, "", "", "", 0, 0, http.Request.Headers["X-Lang"].FirstOrDefault() == "pl" ? "pl" : "en");
            return crm.Users.Select(u => new
            {
                u.Login, DisplayName = CrmModel.Schema.Text.L(u.DisplayName, lang), u.Role, roleLabel = CrmModel.Schema.Text.L(crm.Acl.Role(u.Role)?.Label ?? u.Role, lang),
            });
        });

        api.MapGet("/me", (HttpContext http) =>
        {
            var ctx = User(http);
            return new
            {
                user = new { ctx.Login, ctx.DisplayName, ctx.Role, roleLabel = CrmModel.Schema.Text.L(crm.Acl.Role(ctx.Role)?.Label ?? ctx.Role, ctx), ctx.EmployeeId, ctx.DepartmentId },
                planner = planner.Name,
                today = crm.Today,
                canCompose = crm.Acl.Role(ctx.Role)?.CanComposeViews ?? false,
                screens = crm.ScreensFor(ctx).Select(s => new { s.Id, Title = CrmModel.Schema.Text.L(s.Spec.Title, ctx), s.Section, SectionLabel = CrmModel.Schema.Text.L(s.Section, ctx), s.Spec.Component, actions = AllowedActions(crm, ctx, s.Actions) }),
                views = store.ForOwner(ctx.UserId).Select(ViewDto),
            };
        });

        api.MapGet("/catalog", (HttpContext http) => crm.Catalog(User(http)));

        api.MapPost("/screens/{id}/run", (string id, RunRequest? body, HttpContext http) =>
        {
            var ctx = User(http);
            var screen = BuiltInScreens.Find(id) ?? throw new NotFoundException($"screen {id}");
            if (!crm.ScreensFor(ctx).Contains(screen)) throw new AccessDeniedException(TilesApi.Pick(ctx,
                $"ekran '{screen.Spec.Title}' nie jest dostępny dla tej roli",
                $"screen '{CrmModel.Schema.Text.L(screen.Spec.Title, ctx)}' is not available to this role"));
            var shown = screen.Spec.Shown(CrmModel.Schema.Text, ctx);
            return new { screen = new { screen.Id, shown.Title, screen.Section, actions = AllowedActions(crm, ctx, screen.Actions) }, spec = shown, result = Run(crm, screen.Spec, ctx, body) };
        });

        // Live views: sentence -> copilot -> validator -> draft view -> engine.
        api.MapPost("/copilot", async (CopilotRequest body, HttpContext http, CancellationToken ct) =>
        {
            var ctx = User(http);
            if (crm.Acl.Role(ctx.Role)?.CanComposeViews != true) throw new AccessDeniedException(TilesApi.Pick(ctx, "ta rola nie może tworzyć własnych widoków", "this role may not create its own views"));
            if (string.IsNullOrWhiteSpace(body.Intent) || body.Intent.Length > 500) throw new BusinessRuleException(TilesApi.Pick(ctx, "opis widoku: 1–500 znaków", "view description: 1–500 characters"));
            var raw = await planner.PlanAsync(body.Intent, ctx, crm.Catalog(ctx), ct);
            ViewSpec spec;
            try { spec = crm.Validator.Validate(raw, ctx); }
            catch (SpecRejectedException e) { return Results.UnprocessableEntity(new { error = "rejected", reasons = e.Reasons, spec = raw }); }
            var view = store.Add(ctx.UserId, body.Intent, spec, planner.Name, crm.Clock.GetUtcNow());
            return Results.Ok(new { view = ViewDto(view), spec, result = Run(crm, spec, ctx, null) });
        });

        // A spec written or edited by hand (advanced users, tests). Same checks as the copilot's.
        api.MapPost("/views", (CreateViewRequest body, HttpContext http) =>
        {
            var ctx = User(http);
            if (crm.Acl.Role(ctx.Role)?.CanComposeViews != true) throw new AccessDeniedException(TilesApi.Pick(ctx, "ta rola nie może tworzyć własnych widoków", "this role may not create its own views"));
            var spec = crm.Validator.Validate(body.Spec, ctx);
            var view = store.Add(ctx.UserId, body.Intent ?? spec.Title, spec, "manual", crm.Clock.GetUtcNow());
            return Results.Ok(new { view = ViewDto(view), spec, result = Run(crm, spec, ctx, null) });
        });

        api.MapGet("/views", (HttpContext http) => store.ForOwner(User(http).UserId).Select(ViewDto));

        api.MapPost("/views/{id:int}/run", (int id, RunRequest? body, HttpContext http) =>
        {
            var ctx = User(http);
            var view = Owned(store, id, ctx);
            crm.Validator.Validate(view.Spec, ctx); // the ACL may have changed since the view was made
            var result = Run(crm, view.Spec, ctx, body);
            view = store.Update(id, v => v with { Uses = v.Uses + 1 });
            return new { view = ViewDto(view), spec = view.Spec, result };
        });

        api.MapPost("/views/{id:int}/save", (int id, SaveRequest? body, HttpContext http) =>
        {
            var ctx = User(http);
            Owned(store, id, ctx);
            var title = body?.Title?.Trim();
            if (title is { Length: 0 or > 80 }) throw new BusinessRuleException(TilesApi.Pick(ctx, "tytuł 1–80 znaków", "title: 1–80 characters"));
            var view = store.Update(id, v => v with
            {
                State = ViewState.Saved,
                Spec = title is null ? v.Spec : v.Spec with { Title = title },
            });
            return new { view = ViewDto(view) };
        });

        api.MapDelete("/views/{id:int}", (int id, HttpContext http) =>
        {
            Owned(store, id, User(http));
            store.Remove(id);
            return Results.NoContent();
        });

        // Promotion path: the view as C# source for a pull request into BuiltInScreens.
        api.MapGet("/views/{id:int}/export", (int id, HttpContext http) =>
        {
            var view = Owned(store, id, User(http));
            return Results.Text(ExportCSharp(view), "text/plain; charset=utf-8");
        });

        // Normal operations of the application.
        api.MapPost("/absences", (AbsenceRequest body, HttpContext http) =>
            new { absence = Dto(crm.Commands.RequestAbsence(User(http), body.EmployeeId, body.Type, body.From, body.To)) });

        api.MapPost("/absences/{id:int}/decision", (int id, DecisionRequest body, HttpContext http) =>
            new { absence = Dto(crm.Commands.DecideAbsence(User(http), id, body.Approve)) });

        api.MapPost("/customers", (CustomerRequest body, HttpContext http) =>
        {
            var c = crm.Commands.CreateCustomer(User(http), body.Name, body.City, body.Industry, body.OwnerId);
            return new { customer = new { c.Id, c.Name, c.City, c.Industry, c.OwnerId } };
        });

        api.MapPost("/deals/{id:int}/stage", (int id, StageRequest body, HttpContext http) =>
        {
            var d = crm.Commands.ChangeDealStage(User(http), id, body.Stage);
            return new { deal = new { d.Id, d.Title, d.Stage } };
        });
    }

    private static ViewResult Run(CrmApp crm, ViewSpec spec, UserContext ctx, RunRequest? body) =>
        crm.Engine.Execute(spec, ctx, ViewEngine.ParseArgs(body?.Args));

    private static SavedView Owned(IViewStore store, int id, UserContext ctx)
    {
        var v = store.Get(id);
        // Views are private to their owner; another user's id looks like a missing view.
        if (v is null || v.OwnerUserId != ctx.UserId) throw new NotFoundException($"view {id}");
        return v;
    }

    private static object ViewDto(SavedView v) => new
    {
        v.Id, v.Spec.Title, state = v.State.ToString().ToLowerInvariant(), v.Uses, v.Intent, v.Planner,
        v.Spec.Component, v.Spec.Entity, v.CreatedAt,
    };

    private static object Dto(Crm.Domain.Absence a) => new { a.Id, a.EmployeeId, a.Type, a.From, a.To, a.Days, a.Status };

    /// <summary>Actions of a screen the role can perform at all (the row-level check happens on the call).</summary>
    private static string[] AllowedActions(CrmApp crm, UserContext ctx, string[] actions) =>
        actions.Where(a => a switch
        {
            "requestAbsence" => crm.Acl.Scope(ctx.Role, "absences", Operation.Create) != RowScope.None,
            "decideAbsence" => crm.Acl.Scope(ctx.Role, "absences", Operation.Update) != RowScope.None,
            "createCustomer" => crm.Acl.Scope(ctx.Role, "customers", Operation.Create) != RowScope.None,
            "changeDealStage" => crm.Acl.Scope(ctx.Role, "deals", Operation.Update) != RowScope.None,
            _ => false,
        }).ToArray();

    public static string ExportCSharp(SavedView v)
    {
        var json = JsonSerializer.Serialize(v.Spec, ViewSpec.Json);
        var id = new string(v.Spec.Title.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray()).Trim('-');
        var sb = new StringBuilder();
        sb.AppendLine($"// Exported from live view #{v.Id} for review as a pull request (promotion to a built-in screen).");
        sb.AppendLine($"// Intent: {JsonSerializer.Serialize(v.Intent)}  Planner: {v.Planner}  Uses: {v.Uses}");
        sb.AppendLine("// Add to BuiltInScreens.All:");
        sb.AppendLine($"new(\"{(id.Length == 0 ? $"view-{v.Id}" : id)}\", \"Moje widoki\",");
        sb.AppendLine("    JsonSerializer.Deserialize<ViewSpec>(\"\"\"");
        foreach (var line in json.Split('\n')) sb.AppendLine("        " + line.TrimEnd('\r'));
        sb.AppendLine("        \"\"\", ViewSpec.Json)!, []),");
        return sb.ToString();
    }

    private static async Task WriteError(HttpContext http)
    {
        var e = http.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
        var (status, body) = e switch
        {
            SpecRejectedException r => (422, (object)new { error = "rejected", reasons = r.Reasons }),
            AccessDeniedException a => (403, new { error = "forbidden", message = a.Message }),
            NotFoundException n => (404, new { error = "not_found", message = n.Message }),
            ConflictException c => (409, new { error = "conflict", message = c.Message }),
            BusinessRuleException b => (409, new { error = "rule", message = b.Message }),
            PlannerRefusedException r => (422, new { error = "rejected", reasons = new[] { r.Message } }),
            PlannerException p => (502, new { error = "planner", message = p.Message }),
            BadHttpRequestException b => (400, new { error = "bad_request", message = b.Message }),
            JsonException j => (400, new { error = "bad_request", message = j.Message }),
            _ => (500, new { error = "internal", message = e?.Message ?? "error" }),
        };
        http.Response.StatusCode = status;
        await http.Response.WriteAsJsonAsync(body);
    }
}

public sealed record RunRequest(JsonElement? Args);
public sealed record CopilotRequest(string Intent);
public sealed record CreateViewRequest(JsonElement Spec, string? Intent);
public sealed record SaveRequest(string? Title);
public sealed record AbsenceRequest(string Type, DateOnly From, DateOnly To, int? EmployeeId);
public sealed record DecisionRequest(bool Approve);
public sealed record CustomerRequest(string Name, string City, string Industry, int? OwnerId);
public sealed record StageRequest(string Stage);
