using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Crm.Commands;

/// <summary>
/// Contacts with the same e-mail or the same phone as the form's, among the contacts the user can see. The rows come
/// from <see cref="ViewEngine"/>, which opens them through <see cref="SecureDataSource"/>, so the ACL applies to every
/// column. The mobile phone is never read. A column the role cannot see is not compared. Warnings name the contact and
/// the customer, and each customer gets a link.
/// </summary>
public sealed class CheckDuplicatesCommand(SecureDataSource data, ViewEngine engine) : ICommandDefinition
{
    private const string Entity = "contacts";

    public string Name => "checkDuplicates";

    public string Description => "Kontakty widoczne dla użytkownika o tym samym e-mailu lub telefonie (bez komórkowego): ostrzeżenia z linkami.";

    public string Label(UserContext ctx) => Localizer.Pick(ctx, "Sprawdź duplikaty", "Check duplicates");

    public IReadOnlyDictionary<string, string> Args { get; } = new Dictionary<string, string>
    {
        ["email"] = "text",
        ["phone"] = "text",
        ["excludeId"] = "number",
    };

    public IReadOnlyList<string> Results { get; } = [];

    public Task<CommandResult> RunAsync(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx, CancellationToken ct = default) =>
        Task.Run(() => Run(args, ctx), ct);

    private CommandResult Run(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx)
    {
        CommandGuard.Require(data.Acl, ctx, Name);

        var email = CommandArgs.Text(args, "email")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email)) email = null;
        var phone = PhoneKey(CommandArgs.Text(args, "phone"));
        var exclude = CommandArgs.Number(args, "excludeId");

        var compareEmail = email is not null && data.Acl.Column(ctx.Role, Entity, "email") == ColumnRule.Visible;
        var comparePhone = phone is not null && data.Acl.Column(ctx.Role, Entity, "phone") == ColumnRule.Visible;
        if (!compareEmail && !comparePhone) return CommandResult.Nothing;

        var columns = new List<string> { "fullName", "customer.id", "customer.name" };
        if (compareEmail) columns.Add("email");
        if (comparePhone) columns.Add("phone");
        var result = engine.Execute(new ViewSpec
        {
            Title = "duplicates",
            Component = "table",
            Entity = Entity,
            Columns = columns,
            Limit = SpecValidator.MaxLimit,
        }, ctx);

        var warnings = new List<string>();
        var links = new List<CommandLink>();
        foreach (var row in result.Rows)
        {
            if (row[ViewEngine.KeyColumn] is int id && id == exclude) continue;

            var sameEmail = compareEmail && row.GetValueOrDefault("email") is string e && e.Trim().ToLowerInvariant() == email;
            var samePhone = comparePhone && PhoneKey(row.GetValueOrDefault("phone") as string) == phone;
            if (!sameEmail && !samePhone) continue;

            var name = (string)row["fullName"]!;
            var customerName = (string)row["customer.name"]!;
            var customerId = (int)row["customer.id"]!;
            var what = (sameEmail, samePhone) switch
            {
                (true, true) => Localizer.Pick(ctx, "e-mail i telefon", "e-mail and phone"),
                (true, false) => "e-mail",
                _ => Localizer.Pick(ctx, "telefon", "phone"),
            };
            warnings.Add(Localizer.Pick(ctx,
                $"{name} ({customerName}) ma ten sam {what}",
                $"{name} ({customerName}) has the same {what}"));
            if (!links.Any(l => l.RowId == customerId))
                links.Add(new CommandLink(customerName, "customers", customerId));
        }

        if (result.Rows.Count >= SpecValidator.MaxLimit)
            warnings.Add(Localizer.Pick(ctx,
                $"sprawdzono tylko pierwsze {SpecValidator.MaxLimit} kontaktów: lista może być niepełna",
                $"only the first {SpecValidator.MaxLimit} contacts were checked: the list may be incomplete"));

        return new CommandResult { Warnings = warnings, Links = links };
    }

    /// <summary>The last nine digits of a phone, which identify a Polish number; null when there are fewer than nine.</summary>
    private static string? PhoneKey(string? phone)
    {
        var digits = CommandArgs.Digits(phone);
        return digits.Length >= 9 ? digits[^9..] : null;
    }
}
