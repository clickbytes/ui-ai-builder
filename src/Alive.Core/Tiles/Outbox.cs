using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Text;

namespace Alive.Core.Tiles;

public enum OutboxStatus { Queued, Sent, Cancelled }

public sealed record OutboxMessage(
    int Id,
    int CreatorUserId,
    int TileId,
    int? ToEmployeeId,
    string ToName,
    string ToEmail,
    string Subject,
    string Body,
    string Kind,
    DateTimeOffset CreatedAt,
    DateTimeOffset SendAfter,
    OutboxStatus Status);

/// <summary>Who a message goes to: an employee from the directory, never a value typed by the client.</summary>
public sealed record MailRecipient(int? EmployeeId, string Name, string Email);

/// <summary>
/// Thread-safe in-memory outbox. A message stays queued for <see cref="UndoWindow"/> and can be undone by its
/// creator; after that it counts as sent. There is no SMTP in the prototype.
/// </summary>
public sealed class Outbox(TimeProvider clock)
{
    public static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly Dictionary<int, OutboxMessage> _messages = [];
    private int _next = 1;

    public OutboxMessage Enqueue(UserContext creator, int tileId, string kind, MailRecipient to, string subject, string body)
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            var message = new OutboxMessage(_next++, creator.UserId, tileId, to.EmployeeId, to.Name, to.Email,
                subject, body, kind, now, now + UndoWindow, OutboxStatus.Queued);
            _messages[message.Id] = message;
            return Current(message, now);
        }
    }

    /// <summary>Cancels a queued message. Only its creator may, and only before it counts as sent.</summary>
    public OutboxMessage Undo(int id, UserContext ctx)
    {
        lock (_lock)
        {
            if (!_messages.TryGetValue(id, out var message)) throw new NotFoundException($"outbox {id}");
            if (message.CreatorUserId != ctx.UserId)
                throw new AccessDeniedException(Localizer.Pick(ctx, "tylko autor może cofnąć tę wiadomość", "only the author can undo this message"));

            var now = clock.GetUtcNow();
            var current = Current(message, now);
            if (current.Status == OutboxStatus.Cancelled) return current;
            if (current.Status == OutboxStatus.Sent)
                throw new ConflictException(Localizer.Pick(ctx,
                    "wiadomość została już wysłana, cofnięcie jest możliwe tylko przez 60 s",
                    "the message was already sent; it can be undone only within 60 seconds"));

            _messages[id] = message with { Status = OutboxStatus.Cancelled };
            return Current(_messages[id], now);
        }
    }

    /// <summary>The user's own messages, newest first.</summary>
    public IReadOnlyList<OutboxMessage> For(UserContext ctx)
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            return _messages.Values
                .Where(m => m.CreatorUserId == ctx.UserId)
                .OrderByDescending(m => m.Id)
                .Select(m => Current(m, now))
                .ToList();
        }
    }

    private static OutboxMessage Current(OutboxMessage message, DateTimeOffset now) =>
        message.Status == OutboxStatus.Queued && now >= message.SendAfter
            ? message with { Status = OutboxStatus.Sent }
            : message;
}
