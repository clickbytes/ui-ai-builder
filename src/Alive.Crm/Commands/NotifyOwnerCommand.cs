using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Text;
using Alive.Core.Tiles;

namespace Alive.Crm.Commands;

/// <summary>
/// E-mail to the sales owner of a customer, queued in the outbox (undoable for 60 s, like SendEmailAction). The customer
/// is read through <see cref="ViewEngine"/>, so it must be visible to the role (else not found). Its owner must lie
/// inside the role's <c>notifyOwner</c> scope (Self, Department or All), else access is denied. The owner's address
/// comes from the data, never from the client. Queues only: the form calls it after a successful submit.
/// </summary>
public sealed class NotifyOwnerCommand(SecureDataSource data, ViewEngine engine, Outbox outbox) : ICommandDefinition
{
    /// <summary>Outbox messages of a form command have no tile; 0 marks that.</summary>
    public const int NoTile = 0;

    public string Name => "notifyOwner";

    public string Description =>
        "Wysyła e-mail do opiekuna klienta przez skrzynkę wyjściową (do cofnięcia przez 60 s). Opiekun musi być w zakresie roli. Wywoływane po zapisie.";

    public string Label(UserContext ctx) => Localizer.Pick(ctx, "Powiadom opiekuna", "Notify the owner");

    public IReadOnlyDictionary<string, string> Args { get; } = new Dictionary<string, string>
    {
        ["customerId"] = "number",
        ["subject"] = "text",
        ["body"] = "text",
    };

    public IReadOnlyList<string> Results { get; } = [];

    public Task<CommandResult> RunAsync(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx, CancellationToken ct = default) =>
        Task.Run(() => Run(args, ctx), ct);

    private CommandResult Run(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx)
    {
        var scope = CommandGuard.Require(data.Acl, ctx, Name);

        if (CommandArgs.Number(args, "customerId") is not { } customerId)
            return Refuse(ctx, "nie wskazano klienta", "no customer given");
        var subject = CommandArgs.Text(args, "subject")?.Trim();
        if (string.IsNullOrEmpty(subject))
            return Refuse(ctx, "temat jest wymagany", "the subject is required");
        var body = CommandArgs.Text(args, "body")?.Trim();
        if (string.IsNullOrEmpty(body))
            return Refuse(ctx, "treść jest wymagana", "the body is required");

        // The starter form composes its text from Polish literals; show the app-provided parts in the user's language.
        const string newAddress = " – nowy adres: ";
        subject = data.Schema.Text.L(subject, ctx);
        body = body.Replace(newAddress, data.Schema.Text.L(newAddress, ctx));

        var row = engine.Execute(new ViewSpec
        {
            Title = "owner",
            Component = "table",
            Entity = "customers",
            Columns = ["name", "owner.id", "owner.fullName", "owner.email", "owner.department.id"],
            Filters = [new FilterSpec { Field = "id", Op = "eq", Value = JsonSerializer.SerializeToElement(customerId) }],
            Limit = 1,
        }, ctx).Rows.FirstOrDefault() ?? throw new NotFoundException($"customer #{customerId}");

        var ownerId = (int)row["owner.id"]!;
        var inScope = scope switch
        {
            RowScope.All => true,
            RowScope.Department => (int)row["owner.department.id"]! == ctx.DepartmentId,
            RowScope.Self => ownerId == ctx.EmployeeId,
            _ => false,
        };
        if (!inScope)
            throw new AccessDeniedException(Localizer.Pick(ctx,
                "opiekun klienta jest poza zakresem roli", "the customer's owner is outside the role's scope"));

        var ownerName = (string)row["owner.fullName"]!;
        outbox.Enqueue(ctx, NoTile, "email", new MailRecipient(ownerId, ownerName, (string)row["owner.email"]!), subject, body);

        return new CommandResult
        {
            Warnings = [Localizer.Pick(ctx, $"powiadomię opiekuna: {ownerName}", $"notifying the owner: {ownerName}")],
        };
    }

    private static CommandResult Refuse(UserContext ctx, string pl, string en) =>
        new() { Warnings = [Localizer.Pick(ctx, $"powiadomienie pominięte: {pl}", $"owner not notified: {en}")] };
}
