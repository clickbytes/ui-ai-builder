using Alive.Core.Access;
using Alive.Core.Text;

namespace Alive.Core.Specs;

public static class ViewSpecText
{
    /// <summary>
    /// The spec as shown to the user: title and parameter labels go through the dictionary, so app-provided
    /// texts follow the language and the user's own words (not in the dictionary) stay as written.
    /// </summary>
    public static ViewSpec Shown(this ViewSpec spec, Localizer text, UserContext ctx) => spec with
    {
        Title = text.L(spec.Title, ctx),
        Parameters = spec.Parameters.ToDictionary(p => p.Key,
            p => p.Value.Label is { } label ? p.Value with { Label = text.L(label, ctx) } : p.Value),
    };
}
