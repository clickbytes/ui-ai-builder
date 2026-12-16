using System.Text.Json;
using Alive.Core.Access;

namespace Alive.Core.Planning;

/// <summary>An action of the catalog as the copilot sees it: name, what it does, for whom this role may run it.</summary>
public sealed record ActionInfo(string Name, string Description, string Scope);

/// <summary>
/// Turns a sentence into a raw tile spec (sensor view + rule + face + actions). Untrusted like a view plan:
/// it always goes through the tile validator, and actions check the ACL again when they run.
/// </summary>
public interface ITilePlanner
{
    string Name { get; }

    Task<JsonElement> PlanTileAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, CancellationToken ct = default);
}
