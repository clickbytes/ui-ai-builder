namespace Alive.Core.Tiles;

/// <summary>The request conflicts with the current state, e.g. undoing a message that was already sent (409).</summary>
public sealed class ConflictException(string message) : Exception(message);
