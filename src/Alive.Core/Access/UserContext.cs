namespace Alive.Core.Access;

/// <summary>Who is asking. Built by the host from the authenticated user, never from a spec.</summary>
public sealed record UserContext(
    int UserId,
    string Login,
    string DisplayName,
    string Role,
    int EmployeeId,
    int DepartmentId,
    string Language = "pl")
{
    /// <summary>Rows bound by the server for an anchored request ($row / $rows); null outside anchors.</summary>
    public Anchors.BoundRows? Rows { get; init; }

    /// <summary>True when user-facing text should be English; Polish otherwise.</summary>
    public bool English => Language == "en";
}

/// <summary>The data layer refused: the role has no right to this entity, column or row.</summary>
public sealed class AccessDeniedException(string message) : Exception(message);
