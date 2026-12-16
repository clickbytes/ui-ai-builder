using Alive.Core.Access;

namespace Alive.Core.Text;

/// <summary>
/// User-language text. Polish is the source language of labels and messages; the application supplies
/// an English dictionary keyed by the Polish text (labels, enum labels, entity labels, role labels).
/// Messages built by the framework use <see cref="Pick"/> with both versions inline.
/// </summary>
public sealed class Localizer(IReadOnlyDictionary<string, string>? english = null)
{
    private readonly IReadOnlyDictionary<string, string> _en = english ?? new Dictionary<string, string>();

    public static readonly Localizer Polish = new();

    /// <summary>A label in the user's language; falls back to the Polish text.</summary>
    public string L(string polish, UserContext ctx) =>
        ctx.English && _en.TryGetValue(polish, out var en) ? en : polish;

    /// <summary>Chooses between an inline Polish and English message.</summary>
    public static string Pick(UserContext ctx, string pl, string en) => ctx.English ? en : pl;

    public IReadOnlyDictionary<string, string> English => _en;
}
