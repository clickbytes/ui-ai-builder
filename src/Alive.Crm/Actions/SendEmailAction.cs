using System.Globalization;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Query;
using Alive.Core.Text;
using Alive.Core.Tiles;
using Alive.Crm.Data;
using Alive.Crm.Domain;

namespace Alive.Crm.Actions;

/// <summary>
/// E-mail to the employee of each chosen row. The address comes from the employee directory, never from the view,
/// and the recipient must lie inside the role's sendEmail scope (Self, Department or All).
/// </summary>
public sealed class SendEmailAction(SecureDataSource data, InMemoryCrmContext directory, Outbox outbox) : IActionDefinition
{
    /// <summary>The recipient is the user themself, not a relation of the row.</summary>
    public const string Me = "me";

    private static readonly IReadOnlyDictionary<string, string> Params = new Dictionary<string, string>
    {
        ["to"] = "text",
        ["subject"] = "template",
        ["body"] = "template",
    };

    public string Name => "sendEmail";

    public string Description => "E-mail do pracownika z wiersza (adres z katalogu) albo do siebie.";

    public string Label(UserContext ctx) => Localizer.Pick(ctx, "Wyślij e-mail", "Send e-mail");

    public IReadOnlyList<string> Entities =>
        data.Schema.Entities.Where(e => e.Relations.Any(r => r.Target == "employees")).Select(e => e.Name).ToList();

    public IReadOnlyDictionary<string, string> Parameters => Params;

    public IReadOnlyList<string> Check(TileSpec tile, TileAction action, UserContext ctx)
    {
        var reasons = new List<string>();
        var to = action.Params.GetValueOrDefault("to");
        if (string.IsNullOrWhiteSpace(to))
            reasons.Add(Localizer.Pick(ctx,
                "e-mail: podaj adresata w 'to' (np. \"employee\" albo \"me\")",
                "e-mail: give the recipient in 'to' (e.g. \"employee\" or \"me\")"));
        else if (to != Me)
        {
            var relation = data.Schema.Find(tile.View.Entity)?.Relation(to);
            if (relation?.Target != "employees")
                reasons.Add(Localizer.Pick(ctx,
                    $"'{to}' nie wskazuje na pracownika w źródle danych",
                    $"'{to}' does not point to an employee of the data source"));
            else if (!tile.View.Columns.Contains($"{to}.id"))
                reasons.Add(Localizer.Pick(ctx,
                    $"widok musi zawierać kolumnę '{to}.id', żeby wiedzieć, do kogo wysłać",
                    $"the view must include the column '{to}.id' to know whom to send to"));
        }

        if (string.IsNullOrWhiteSpace(action.Params.GetValueOrDefault("subject")))
            reasons.Add(Localizer.Pick(ctx, "e-mail: temat jest wymagany", "e-mail: the subject is required"));
        if (string.IsNullOrWhiteSpace(action.Params.GetValueOrDefault("body")))
            reasons.Add(Localizer.Pick(ctx, "e-mail: treść jest wymagana", "e-mail: the body is required"));
        return reasons;
    }

    public IReadOnlyList<PlannedEffect> Preview(TileSpec tile, TileAction action, IReadOnlyList<Dictionary<string, object?>> rows, UserContext ctx)
    {
        var root = data.Schema.Get(tile.View.Entity);
        var to = action.Params.GetValueOrDefault("to") ?? Me;
        var subjectTemplate = data.Schema.Text.L(action.Params.GetValueOrDefault("subject") ?? "", ctx);
        var bodyTemplate = data.Schema.Text.L(action.Params.GetValueOrDefault("body") ?? "", ctx);

        var effects = new List<PlannedEffect>();
        foreach (var row in rows)
        {
            if (Recipient(to, row, ctx) is not { } recipient || !InScope(recipient, ctx)) continue;

            var shown = TileTemplates.Display(data.Schema, root, row);
            var subject = TileTemplates.Render(subjectTemplate, shown, data.Schema.Text, ctx);
            var body = TileTemplates.Render(bodyTemplate, shown, data.Schema.Text, ctx);
            effects.Add(new PlannedEffect(
                (int)row[ViewEngine.KeyColumn]!,
                "email",
                Localizer.Pick(ctx, $"E-mail do {recipient.FullName}: {subject}", $"Email to {recipient.FullName}: {subject}"),
                new Dictionary<string, string>
                {
                    ["employeeId"] = recipient.Id.ToString(CultureInfo.InvariantCulture),
                    ["to"] = recipient.FullName,
                    ["email"] = recipient.Email,
                    ["subject"] = subject,
                    ["body"] = body,
                }));
        }
        return effects;
    }

    public ActionOutcome Execute(TileSpec tile, TileAction action, IReadOnlyList<PlannedEffect> effects, UserContext ctx, int tileId)
    {
        var queued = new List<OutboxMessage>();
        foreach (var effect in effects.Take(TileEngine.MaxRowsPerRun))
        {
            var recipient = int.TryParse(effect.Details["employeeId"], CultureInfo.InvariantCulture, out var id)
                ? directory.Find(typeof(Employee), id) as Employee
                : null;
            if (recipient is null || !InScope(recipient, ctx)) continue;

            queued.Add(outbox.Enqueue(ctx, tileId, "email",
                new MailRecipient(recipient.Id, recipient.FullName, recipient.Email),
                effect.Details["subject"], effect.Details["body"]));
        }

        var messages = new List<string>();
        var skipped = effects.Count - queued.Count;
        if (skipped > 0)
            messages.Add(Localizer.Pick(ctx,
                $"pominięto {skipped} wiadomości: odbiorca poza zakresem roli",
                $"skipped {skipped} messages: recipient outside the role's scope"));
        return new ActionOutcome(
            queued.Count,
            queued.Select(m => m.Id).ToList(),
            queued.Count == 0 ? null : queued.Max(m => m.SendAfter),
            messages);
    }

    private Employee? Recipient(string to, IReadOnlyDictionary<string, object?> row, UserContext ctx)
    {
        if (to == Me) return directory.Find(typeof(Employee), ctx.EmployeeId) as Employee;
        return row.GetValueOrDefault($"{to}.id") is int id ? directory.Find(typeof(Employee), id) as Employee : null;
    }

    private bool InScope(Employee recipient, UserContext ctx) => data.Acl.ActionScope(ctx.Role, Name) switch
    {
        RowScope.All => true,
        RowScope.Department => recipient.DepartmentId == ctx.DepartmentId,
        RowScope.Self => recipient.Id == ctx.EmployeeId,
        _ => false,
    };
}
