using System.Text.Json;
using Alive.Core.Access;

namespace Alive.Core.Planning;

/// <summary>
/// Turns a sentence into a raw spec. The result is untrusted whatever the implementation:
/// it always goes through the validator, and the data layer enforces the ACL again.
/// </summary>
public interface IViewPlanner
{
    string Name { get; }

    /// <param name="catalog">The part of the data model this user may see.</param>
    Task<JsonElement> PlanAsync(string intent, UserContext ctx, CatalogView catalog, CancellationToken ct = default);
}

public class PlannerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The planner itself judged the request impossible for this role and says why (user-facing).</summary>
public sealed class PlannerRefusedException(string reason) : PlannerException(reason);
