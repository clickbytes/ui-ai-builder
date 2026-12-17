using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Metadata;
using Alive.Core.Query;
using Alive.Core.Text;
using Alive.Core.Tiles;
using Alive.Crm.Data;

namespace Alive.Crm.Actions;

/// <summary>A reminder for the user themself, one per chosen row; it goes to the outbox like an e-mail.</summary>
public sealed class CreateReminderAction(SecureDataSource data, InMemoryCrmContext directory, Outbox outbox) : IActionDefinition
{
    private static readonly IReadOnlyDictionary<string, string> Params = new Dictionary<string, string>
    {
        ["subject"] = "template",
        ["body"] = "template",
        ["dateField"] = "text",
    };

    public string Name => "createReminder";

    public string Description => "Przypomnienie dla Ciebie, po jednym na wiersz; można je cofnąć przez 60 s.";

    public string Label(UserContext ctx) => Localizer.Pick(ctx, "Przypomnij mi", "Remind me");

    /// <summary>A reminder needs no particular source: it is about the rows the user sees.</summary>
    public IReadOnlyList<string> Entities => [];

    public IReadOnlyDictionary<string, string> Parameters => Params;

    public IReadOnlyList<string> Check(TileSpec tile, TileAction action, UserContext ctx)
    {
        var reasons = new List<string>();
        if (string.IsNullOrWhiteSpace(action.Params.GetValueOrDefault("subject")))
            reasons.Add(Localizer.Pick(ctx, "przypomnienie: temat jest wymagany", "reminder: the subject is required"));
        if (string.IsNullOrWhiteSpace(action.Params.GetValueOrDefault("body")))
            reasons.Add(Localizer.Pick(ctx, "przypomnienie: treść jest wymagana", "reminder: the body is required"));
        if (action.Params.GetValueOrDefault("dateField") is { } dateField)
        {
            if (!tile.View.Columns.Contains(dateField))
                reasons.Add(Localizer.Pick(ctx,
                    $"pole daty '{dateField}' musi być kolumną widoku", $"the date field '{dateField}' must be a column of the view"));
            else if (data.Schema.Resolve(data.Schema.Get(tile.View.Entity), dateField) is not { Field.Type: FieldType.Date })
                reasons.Add(Localizer.Pick(ctx,
                    $"'{dateField}' nie jest polem daty", $"'{dateField}' is not a date field"));
        }
        return reasons;
    }

    public IReadOnlyList<PlannedEffect> Preview(TileSpec tile, TileAction action, IReadOnlyList<Dictionary<string, object?>> rows, UserContext ctx)
    {
        var root = data.Schema.Get(tile.View.Entity);
        var subjectTemplate = data.Schema.Text.L(action.Params.GetValueOrDefault("subject") ?? "", ctx);
        var bodyTemplate = data.Schema.Text.L(action.Params.GetValueOrDefault("body") ?? "", ctx);
        var dateField = action.Params.GetValueOrDefault("dateField");

        var effects = new List<PlannedEffect>();
        foreach (var row in rows)
        {
            var shown = TileTemplates.Display(data.Schema, root, row);
            var subject = TileTemplates.Render(subjectTemplate, shown, data.Schema.Text, ctx);
            var body = TileTemplates.Render(bodyTemplate, shown, data.Schema.Text, ctx);
            var due = dateField is null ? null : TileTemplates.Render("{{" + dateField + "}}", shown, data.Schema.Text, ctx);
            if (due is not null)
                body += "\n" + Localizer.Pick(ctx, $"Termin: {due}", $"Due: {due}");

            var summary = Localizer.Pick(ctx, $"Przypomnienie: {subject}", $"Reminder: {subject}")
                          + (due is null ? "" : Localizer.Pick(ctx, $" (termin {due})", $" (due {due})"));
            effects.Add(new PlannedEffect((int)row[ViewEngine.KeyColumn]!, "reminder", summary,
                new Dictionary<string, string> { ["subject"] = subject, ["body"] = body }));
        }
        return effects;
    }

    public ActionOutcome Execute(TileSpec tile, TileAction action, IReadOnlyList<PlannedEffect> effects, UserContext ctx, int tileId)
    {
        var me = directory.Employee(ctx.EmployeeId);
        var queued = effects.Take(TileEngine.MaxRowsPerRun)
            .Select(e => outbox.Enqueue(ctx, tileId, "reminder",
                new MailRecipient(me.Id, me.FullName, me.Email), e.Details["subject"], e.Details["body"]))
            .ToList();
        return new ActionOutcome(
            queued.Count,
            queued.Select(m => m.Id).ToList(),
            queued.Count == 0 ? null : queued.Max(m => m.SendAfter),
            []);
    }
}
