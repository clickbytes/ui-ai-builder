using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Forms;
using Alive.Core.Text;

namespace Alive.Crm.Commands;

/// <summary>Polish mobile number to the form <c>+48 XXX XXX XXX</c>. Pure: no data is read.</summary>
public sealed class NormalizePhoneCommand(AccessPolicy acl) : ICommandDefinition
{
    public string Name => "normalizePhone";

    public string Description => "Numer telefonu do formatu +48 XXX XXX XXX (bez 0048, 48 i +48); inaczej ostrzeżenie.";

    public string Label(UserContext ctx) => Localizer.Pick(ctx, "Normalizuj telefon", "Normalize phone");

    public IReadOnlyDictionary<string, string> Args { get; } = new Dictionary<string, string> { ["phone"] = "text" };

    public IReadOnlyList<string> Results { get; } = ["phone"];

    public Task<CommandResult> RunAsync(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx, CancellationToken ct = default) =>
        Task.Run(() => Run(args, ctx), ct);

    private CommandResult Run(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx)
    {
        CommandGuard.Require(acl, ctx, Name);

        var raw = CommandArgs.Text(args, "phone");
        if (string.IsNullOrWhiteSpace(raw)) return CommandResult.Nothing;

        var digits = CommandArgs.Digits(raw);
        var national = digits switch
        {
            { Length: 13 } d when d.StartsWith("0048", StringComparison.Ordinal) => d[4..],
            { Length: 11 } d when d.StartsWith("48", StringComparison.Ordinal) => d[2..],
            _ => digits,
        };
        if (national.Length != 9)
            return new CommandResult
            {
                Warnings = [Localizer.Pick(ctx,
                    "nieprawidłowy numer telefonu: oczekiwano 9 cyfr (bez +48)",
                    "invalid phone number: expected 9 digits (without +48)")],
            };

        var formatted = $"+48 {national[..3]} {national[3..6]} {national[6..]}";
        return new CommandResult
        {
            Set = new Dictionary<string, JsonElement?> { ["phone"] = JsonSerializer.SerializeToElement(formatted) },
        };
    }
}
