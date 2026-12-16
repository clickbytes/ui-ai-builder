using System.Globalization;
using Alive.Core.Access;
using Alive.Core.Metadata;

namespace Alive.Core.Forms;

/// <summary>An editable, visible field of a form that paste-and-fill may suggest a value for.</summary>
public sealed record FillField(string Path, string Label, string Type, IReadOnlyList<EnumValue>? Values);

/// <summary>
/// An <see cref="IFormFiller"/> that is also told the type and the allowed values of each field (the plain
/// <see cref="IFormFiller.FillAsync"/> only gets the spec, which has no types). Suggestions only: nothing is written.
/// </summary>
public interface IFormFieldFiller : IFormFiller
{
    Task<IReadOnlyDictionary<string, string>> FillAsync(string text, IReadOnlyList<FillField> fields, FormSpec form,
        UserContext ctx, CancellationToken ct = default);
}

/// <summary>Which fields paste-and-fill may touch, and the server-side cleaning of what a filler returns (never trusted).</summary>
public static class FormFill
{
    public const int MaxText = 4000, MaxValue = 200;

    /// <summary>
    /// The fields of the role's filtered form a person could type into: visible, not masked, not read-only, not computed, and
    /// in a one-part (sub-list rows are not addressable by a plain path).
    /// </summary>
    public static IReadOnlyList<FillField> Fields(FormValidationResult validation)
    {
        var form = validation.Filtered;
        var list = new List<FillField>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in form.Sections)
        {
            if (form.Parts.FirstOrDefault(p => p.Name == s.Part)?.Kind == PartKinds.Many) continue;
            foreach (var f in s.Fields)
            {
                var key = $"{s.Part}.{f.Field}";
                if (!validation.States.TryGetValue(key, out var st)) continue;
                if (st.ReadOnly || st.Masked || f.ReadOnly || f.Compute is not null || !seen.Add(key)) continue;
                list.Add(new FillField(key, st.Label, st.Type, st.Values));
            }
        }
        return list;
    }

    /// <summary>
    /// Keeps only suggestions for paths in <paramref name="fields"/>, as clean strings that fit the field's type
    /// (enum: a member, or a label mapped to its value; number; date YYYY-MM-DD; bool true/false; text up to 200 characters).
    /// </summary>
    public static Dictionary<string, string> Sanitize(IReadOnlyDictionary<string, string> raw, IReadOnlyList<FillField> fields)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (!raw.TryGetValue(f.Path, out var value) || value is null) continue;
            var v = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (v.Length == 0 || v.Length > MaxValue) continue;
            switch (f.Type)
            {
                case "enum":
                    var hit = f.Values?.FirstOrDefault(x => x.Value == v)
                        ?? f.Values?.FirstOrDefault(x => string.Equals(x.Label, v, StringComparison.OrdinalIgnoreCase));
                    if (hit is null) continue;
                    v = hit.Value;
                    break;
                case "number":
                    if (!double.TryParse(v.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d)) continue;
                    v = ExprRules.FormatNumber(d);
                    break;
                case "date":
                    if (ExprRules.ParseDate(v) is null) continue;
                    break;
                case "bool":
                    var lower = v.ToLowerInvariant();
                    if (lower is "true" or "yes" or "tak") v = "true";
                    else if (lower is "false" or "no" or "nie") v = "false";
                    else continue;
                    break;
            }
            result[f.Path] = v;
        }
        return result;
    }
}
