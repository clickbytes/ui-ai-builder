using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Text;

namespace Alive.Crm.Commands;

/// <summary>Typed reads of command arguments. A missing or differently typed argument reads as null.</summary>
internal static class CommandArgs
{
    public static string? Text(IReadOnlyDictionary<string, JsonElement?> args, string name) =>
        args.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;

    public static int? Number(IReadOnlyDictionary<string, JsonElement?> args, string name) =>
        args.GetValueOrDefault(name) is { ValueKind: JsonValueKind.Number } e && e.TryGetInt32(out var n) ? n : null;

    /// <summary>The ASCII digits of a text, in order.</summary>
    public static string Digits(string? text) => new((text ?? "").Where(c => c is >= '0' and <= '9').ToArray());
}

/// <summary>
/// A command is granted by the same <c>actions</c> entries of acl.json as the tile actions. Each command checks its
/// grant itself, so a direct call is refused as well as a call through the catalog.
/// </summary>
internal static class CommandGuard
{
    public static RowScope Require(AccessPolicy acl, UserContext ctx, string command)
    {
        var scope = acl.ActionScope(ctx.Role, command);
        if (scope == RowScope.None)
            throw new AccessDeniedException(Localizer.Pick(ctx,
                $"rola '{ctx.Role}' nie ma prawa do polecenia '{command}'",
                $"role '{ctx.Role}' may not run the command '{command}'"));
        return scope;
    }
}
