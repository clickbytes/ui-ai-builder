using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Query;
using Alive.Core.Text;
using Alive.Core.Tiles;
using Alive.Crm.App;
using Alive.Crm.Domain;

namespace Alive.Crm.Actions;

/// <summary>
/// Approves or rejects requested absences. Every decision goes through <see cref="CrmCommands.DecideAbsence"/>,
/// so the ACL and the business rules (no deciding one's own request) apply exactly as in the app.
/// </summary>
public sealed class DecideAbsenceAction(CrmCommands commands, SecureDataSource data) : IActionDefinition
{
    private static readonly IReadOnlyDictionary<string, string> Params = new Dictionary<string, string>
    {
        ["approve"] = "bool",
    };

    public string Name => "decideAbsence";

    public string Description => "Zatwierdza albo odrzuca wnioski o nieobecność; reguły sprawdza CrmCommands.";

    public string Label(UserContext ctx) => Localizer.Pick(ctx, "Rozpatrz wniosek", "Decide request");

    public IReadOnlyList<string> Entities => ["absences"];

    public IReadOnlyDictionary<string, string> Parameters => Params;

    public IReadOnlyList<string> Check(TileSpec tile, TileAction action, UserContext ctx)
    {
        var reasons = new List<string>();
        if (tile.View.Entity != "absences")
            reasons.Add(Localizer.Pick(ctx,
                "decyzje dotyczą tylko źródła 'Nieobecności'", "decisions apply only to the absences source"));
        if (action.Params.GetValueOrDefault("approve") is not ("true" or "false"))
            reasons.Add(Localizer.Pick(ctx,
                "parametr 'approve' to \"true\" albo \"false\"", "'approve' must be \"true\" or \"false\""));
        if (!tile.View.Columns.Contains("status"))
            reasons.Add(Localizer.Pick(ctx,
                "widok musi zawierać kolumnę 'status', żeby wiedzieć, które wnioski czekają",
                "the view must include the 'status' column to know which requests are waiting"));
        return reasons;
    }

    public IReadOnlyList<PlannedEffect> Preview(TileSpec tile, TileAction action, IReadOnlyList<Dictionary<string, object?>> rows, UserContext ctx)
    {
        var approve = action.Params.GetValueOrDefault("approve") == "true";
        var root = data.Schema.Get("absences");
        var effects = new List<PlannedEffect>();
        foreach (var row in rows)
        {
            if (row.GetValueOrDefault("status") as string != AbsenceStatuses.Requested) continue;

            var id = (int)row[ViewEngine.KeyColumn]!;
            var shown = TileTemplates.Display(data.Schema, root, row);
            var who = row.GetValueOrDefault("employee.fullName") as string ?? $"#{id}";
            var period = row.ContainsKey("from") && row.ContainsKey("to")
                ? " " + TileTemplates.Render("{{from}} – {{to}}", shown, data.Schema.Text, ctx)
                : "";
            var own = row.GetValueOrDefault("employee.id") is int employee && employee == ctx.EmployeeId;
            var note = own
                ? Localizer.Pick(ctx, " (Twój wniosek: nie można go rozpatrzyć)", " (your own request: it cannot be decided)")
                : "";

            var summary = approve
                ? Localizer.Pick(ctx, $"Zatwierdź wniosek: {who}{period}{note}", $"Approve request: {who}{period}{note}")
                : Localizer.Pick(ctx, $"Odrzuć wniosek: {who}{period}{note}", $"Reject request: {who}{period}{note}");
            effects.Add(new PlannedEffect(id, "decision", summary,
                new Dictionary<string, string> { ["approve"] = approve ? "true" : "false" }));
        }
        return effects;
    }

    public ActionOutcome Execute(TileSpec tile, TileAction action, IReadOnlyList<PlannedEffect> effects, UserContext ctx, int tileId)
    {
        var executed = 0;
        var messages = new List<string>();
        foreach (var effect in effects.Take(TileEngine.MaxRowsPerRun))
        {
            try
            {
                commands.DecideAbsence(ctx, effect.RowId, effect.Details["approve"] == "true");
                executed++;
            }
            catch (Exception e) when (e is BusinessRuleException or AccessDeniedException or NotFoundException)
            {
                messages.Add($"{effect.Summary}: {e.Message}");
            }
        }
        return new ActionOutcome(executed, [], null, messages);
    }
}
