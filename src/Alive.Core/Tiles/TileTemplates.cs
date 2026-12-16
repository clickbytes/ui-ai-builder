using System.Globalization;
using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Metadata;
using Alive.Core.Query;
using Alive.Core.Text;

namespace Alive.Core.Tiles;

/// <summary>Message templates: <c>{{path}}</c> names a column of the sensor view, e.g. <c>{{employee.fullName}}</c>.</summary>
public static partial class TileTemplates
{
    public static IReadOnlyList<string> Placeholders(string template) =>
        Placeholder().Matches(template).Select(m => m.Groups[1].Value).Distinct().ToList();

    /// <summary>Fills the placeholders; a missing value renders as "none" in the user's language.</summary>
    public static string Render(string template, IReadOnlyDictionary<string, object?> values, Localizer text, UserContext ctx) =>
        Placeholder().Replace(template, m => Format(values.GetValueOrDefault(m.Groups[1].Value), text, ctx));

    /// <summary>The row with enum codes replaced by their Polish labels, so messages do not show "annual".</summary>
    public static Dictionary<string, object?> Display(DataSchema schema, EntityMeta root, IReadOnlyDictionary<string, object?> row)
    {
        var shown = new Dictionary<string, object?>(row.Count);
        foreach (var (key, value) in row)
        {
            shown[key] = value;
            if (key == ViewEngine.KeyColumn || value is not string code) continue;
            if (schema.Resolve(root, key) is { Field.Type: FieldType.Enum } field)
                shown[key] = field.Field.Values?.FirstOrDefault(v => v.Value == code)?.Label ?? code;
        }
        return shown;
    }

    /// <summary>One value as text: text values go through the English dictionary, dates follow the user's language.</summary>
    public static string Format(object? value, Localizer text, UserContext ctx) => value switch
    {
        null => Localizer.Pick(ctx, "brak", "none"),
        bool b => Localizer.Pick(ctx, b ? "tak" : "nie", b ? "yes" : "no"),
        DateOnly d => d.ToString(ctx.English ? "yyyy-MM-dd" : "dd.MM.yyyy", CultureInfo.InvariantCulture),
        string s => text.L(s, ctx),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture) ?? "",
        _ => value.ToString() ?? "",
    };

    [GeneratedRegex(@"\{\{\s*([A-Za-z][A-Za-z0-9]*(?:\.[A-Za-z][A-Za-z0-9]*)*)\s*\}\}")]
    private static partial Regex Placeholder();
}
