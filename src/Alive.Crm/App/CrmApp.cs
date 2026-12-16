using System.Reflection;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Core.Planning;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Anchors;
using Alive.Core.Tiles;
using Alive.Crm.Actions;
using Alive.Crm.Commands;
using Alive.Crm.Data;
using Alive.Crm.Domain;

namespace Alive.Crm.App;

/// <summary>Composition root of the micro-CRM: model, ACL, data, secure layer, validator and engine.</summary>
public sealed class CrmApp
{
    public CrmApp(TimeProvider clock, string? aclJson = null, InMemoryCrmContext? context = null)
    {
        Clock = clock;
        Acl = AccessPolicy.FromJson(aclJson ?? DefaultAcl());
        var problems = CrmModel.Schema.CheckDrift().Concat(Acl.Check(CrmModel.Schema)).ToList();
        if (problems.Count > 0)
            throw new InvalidOperationException("model or ACL inconsistent: " + string.Join("; ", problems));

        Context = context ?? InMemoryCrmContext.Seeded(Today);
        Data = new SecureDataSource(Context, CrmModel.Schema, Acl);
        Validator = new SpecValidator(CrmModel.Schema, Acl);
        Engine = new ViewEngine(Data, clock);
        Commands = new CrmCommands(Data, Context);

        Outbox = new Outbox(clock);
        ActionLog = new ActionLog(clock);
        Actions = new ActionCatalog([
            new SendEmailAction(Data, Context, Outbox),
            new DecideAbsenceAction(Commands, Data),
            new CreateReminderAction(Data, Context, Outbox),
        ]);
        FormCommands = new CommandCatalog([
            new LookupPostalCodeCommand(Acl),
            new CheckDuplicatesCommand(Data, Engine),
            new NormalizePhoneCommand(Acl),
            new NotifyOwnerCommand(Data, Engine, Outbox),
        ]);
        AnchorTargets = new CrmAnchorTargets(CrmModel.Schema, Acl, ScreensFor);
        if (AnchorTargets.Check() is { Count: > 0 } drift)
            throw new InvalidOperationException("anchor targets inconsistent: " + string.Join("; ", drift));
        FormValidator = new FormValidator(CrmModel.Schema, Acl, FormCommands, AnchorTargets);
        Forms = new FormEngine(Data, Engine, FormValidator, FormCommands, clock);
        Binder = new AnchorBinder(Data);
        Badges = new BadgeEvaluator();
        TileValidator = new TileValidator(Validator, Actions, CrmModel.Schema, Acl, AnchorTargets);
        Tiles = new TileEngine(Data, Engine, Actions, ActionLog, AnchorTargets);
    }

    public CrmAnchorTargets AnchorTargets { get; }
    public AnchorBinder Binder { get; }
    public BadgeEvaluator Badges { get; }

    public Screen? Screen(string id, UserContext ctx) => ScreensFor(ctx).FirstOrDefault(s => s.Id == id);

    /// <summary>
    /// Validates an anchored tile with its place bound: row targets bind <paramref name="rowIds"/> (or, when none
    /// are given, as for starter tiles, the first row of the screen the user can see), so "$row"/"$rows" are checked
    /// against a real row of the user's scope. Returns the validated tile and the bound context.
    /// </summary>
    public (TileSpec Tile, UserContext Ctx) ValidateAnchored(TileSpec tile, UserContext ctx, IReadOnlyList<int>? rowIds = null)
    {
        var bound = BindFor(tile, ctx, rowIds);
        return (TileValidator.Validate(tile, bound), bound);
    }

    public UserContext BindFor(TileSpec tile, UserContext ctx, IReadOnlyList<int>? rowIds)
    {
        if (tile.Anchor is not { } anchor || anchor.Screen is null) return ctx;
        if (anchor.Target is not (Core.Anchors.AnchorTargets.RowDetail or Core.Anchors.AnchorTargets.RowAction or Core.Anchors.AnchorTargets.Selection)) return ctx;
        var screen = Screen(anchor.Screen, ctx) ?? throw new NotFoundException($"screen {anchor.Screen}");
        var ids = rowIds is { Count: > 0 }
            ? rowIds
            : Engine.Execute(screen.Spec with { Limit = 1 }, ctx).Rows.Select(r => (int)r[ViewEngine.KeyColumn]!).ToList();
        return ids.Count == 0 ? ctx : Binder.Bind(ctx, screen.Spec.Entity, ids);
    }

    public Outbox Outbox { get; }
    public ActionLog ActionLog { get; }
    public ActionCatalog Actions { get; }
    public TileValidator TileValidator { get; }
    public TileEngine Tiles { get; }

    /// <summary>Commands a form may call (N5). Named <c>FormCommands</c>: <see cref="Commands"/> is the app's own operations.</summary>
    public CommandCatalog FormCommands { get; }
    public FormValidator FormValidator { get; }
    public FormEngine Forms { get; }

    /// <summary>The actions this role may compose into tiles, as the copilot sees them.</summary>
    public IReadOnlyList<Core.Planning.ActionInfo> ActionsFor(UserContext ctx) =>
        Actions.For(ctx, Acl).Select(a => new Core.Planning.ActionInfo(a.Name, a.Description, Acl.ActionScope(ctx.Role, a.Name).ToString())).ToList();

    public TimeProvider Clock { get; }
    public DateOnly Today => DateOnly.FromDateTime(Clock.GetLocalNow().DateTime);
    public AccessPolicy Acl { get; }
    public InMemoryCrmContext Context { get; }
    public SecureDataSource Data { get; }
    public SpecValidator Validator { get; }
    public ViewEngine Engine { get; }
    public CrmCommands Commands { get; }

    public IReadOnlyList<AppUser> Users => CrmSeed.Users;

    public UserContext? Login(string? login)
    {
        var u = CrmSeed.Users.FirstOrDefault(x => x.Login == login);
        if (u is null) return null;
        var employee = Context.Employee(u.EmployeeId);
        return new UserContext(u.Id, u.Login, u.DisplayName, u.Role, employee.Id, employee.DepartmentId);
    }

    public CatalogView Catalog(UserContext ctx) => CatalogView.For(CrmModel.Schema, Acl, ctx);

    /// <summary>Built-in screens the user's role can open: those whose spec passes validation.</summary>
    public IReadOnlyList<Screen> ScreensFor(UserContext ctx) =>
        BuiltInScreens.All.Where(s =>
        {
            if (Acl.Scope(ctx.Role, s.Spec.Entity, Operation.Read) < s.MinScope) return false;
            try { Validator.Validate(s.Spec, ctx); return true; }
            catch (SpecRejectedException) { return false; }
        }).ToList();

    public static string DefaultAcl()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Alive.Crm.acl.json")
            ?? throw new InvalidOperationException("embedded acl.json missing");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
