using System.Reflection;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Planning;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Tiles;
using Alive.Crm.Actions;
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
        TileValidator = new TileValidator(Validator, Actions, CrmModel.Schema, Acl);
        Tiles = new TileEngine(Data, Engine, Actions, ActionLog);
    }

    public Outbox Outbox { get; }
    public ActionLog ActionLog { get; }
    public ActionCatalog Actions { get; }
    public TileValidator TileValidator { get; }
    public TileEngine Tiles { get; }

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
