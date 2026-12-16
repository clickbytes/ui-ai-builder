namespace Alive.Core.Access;

/// <summary>Who is asking. Built by the host from the authenticated user, never from a spec.</summary>
public sealed record UserContext(
    int UserId,
    string Login,
    string DisplayName,
    string Role,
    int EmployeeId,
    int DepartmentId);

/// <summary>The data layer refused: the role has no right to this entity, column or row.</summary>
public sealed class AccessDeniedException(string message) : Exception(message);
