using System.Globalization;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Metadata;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Core.Anchors;

/// <summary>
/// Checks the badge rule of a column anchor, and the row conditions of an anchor (<c>ShowWhen</c>).
/// A condition is a view filter evaluated over the row values the user already sees, so its field must be
/// a column of the view (when a view is given) and visible to the role: masked and hidden fields cannot be
/// inputs. Ops and value shapes follow <see cref="SpecValidator"/>; badges and row conditions also accept the
/// date token <c>$weekEnd</c> (today + 7 days) and no runtime parameters. All reasons are collected, in the user's language.
/// </summary>
public sealed class BadgeValidator(DataSchema schema, AccessPolicy acl)
{
    public const int MaxCases = 3;
    public const int MaxConditions = 3;
    public const int MaxTextLength = 24;

    /// <summary>Date tokens accepted in row conditions, besides a literal <c>YYYY-MM-DD</c>.</summary>
    public static readonly string[] DateTokens = ["$today", "$monthStart", "$monthEnd", "$weekEnd"];

    /// <summary>Returns the rule when valid; throws <see cref="SpecRejectedException"/> with the reasons otherwise.</summary>
    public BadgeRule Validate(BadgeRule rule, ViewSpec view, UserContext ctx)
    {
        var reasons = Check(rule, view, ctx);
        if (reasons.Count > 0) throw new SpecRejectedException(reasons);
        return rule;
    }

    /// <summary>The reasons the badge rule is refused for this view (empty when it is valid).</summary>
    public IReadOnlyList<string> Check(BadgeRule rule, ViewSpec view, UserContext ctx)
    {
        var reasons = new List<string>();
        if (schema.Find(view.Entity) is not { } entity)
        {
            reasons.Add(Localizer.Pick(ctx,
                $"nieznane źródło danych '{view.Entity}'", $"unknown data source '{view.Entity}'"));
            return reasons;
        }

        if (rule.Cases.Count is < 1 or > MaxCases)
            reasons.Add(Localizer.Pick(ctx,
                $"odznaka ma od 1 do {MaxCases} przypadków", $"a badge has 1 to {MaxCases} cases"));

        for (var i = 0; i < rule.Cases.Count; i++)
        {
            var c = rule.Cases[i];
            var n = i + 1;
            if (!BadgeCase.Tones.Contains(c.Tone))
                reasons.Add(Localizer.Pick(ctx,
                    $"przypadek {n}: nieznany ton '{c.Tone}' (dostępne: {string.Join(", ", BadgeCase.Tones)})",
                    $"case {n}: unknown tone '{c.Tone}' (available: {string.Join(", ", BadgeCase.Tones)})"));
            if (!TextFits(c.Text))
                reasons.Add(Localizer.Pick(ctx,
                    $"przypadek {n}: tekst odznaki musi mieć od 1 do {MaxTextLength} znaków",
                    $"case {n}: the badge text must be 1 to {MaxTextLength} characters"));
            if (c.TextEn is not null && !TextFits(c.TextEn))
                reasons.Add(Localizer.Pick(ctx,
                    $"przypadek {n}: angielski tekst odznaki musi mieć od 1 do {MaxTextLength} znaków",
                    $"case {n}: the English badge text must be 1 to {MaxTextLength} characters"));
            if (c.When.Count > MaxConditions)
                reasons.Add(Localizer.Pick(ctx,
                    $"przypadek {n}: co najwyżej {MaxConditions} warunki", $"case {n}: at most {MaxConditions} conditions"));
            if (c.When.Count == 0 && i < rule.Cases.Count - 1)
                reasons.Add(Localizer.Pick(ctx,
                    $"przypadek {n}: przypadek bez warunków może być tylko ostatni",
                    $"case {n}: a case without conditions must be the last one"));

            reasons.AddRange(CheckConditions(c.When, entity, view.Columns, ctx));
        }
        return reasons;
    }

    /// <summary>
    /// Checks row conditions over an entity. When <paramref name="columns"/> is given, each field must be one of
    /// them (the view's columns, which are the values a badge sees); null means any visible field of the entity.
    /// Does not check the number of conditions; the caller does.
    /// </summary>
    public IReadOnlyList<string> CheckConditions(IReadOnlyList<FilterSpec> conditions, EntityMeta entity,
        IReadOnlyCollection<string>? columns, UserContext ctx)
    {
        var reasons = new List<string>();
        foreach (var f in conditions) CheckCondition(f, entity, columns, ctx, reasons);
        return reasons;
    }

    private void CheckCondition(FilterSpec f, EntityMeta entity, IReadOnlyCollection<string>? columns, UserContext ctx,
        List<string> reasons)
    {
        var resolved = schema.Resolve(entity, f.Field);
        if (resolved is null)
        {
            reasons.Add(Localizer.Pick(ctx,
                $"warunek: nieznane pole '{f.Field}' w źródle '{Label(entity.Label, ctx)}'",
                $"condition: unknown field '{f.Field}' in the source '{Label(entity.Label, ctx)}'"));
            return;
        }
        var meta = resolved.Field;
        var label = Label(meta.Label, ctx);
        if (columns is not null && !columns.Contains(f.Field))
        {
            reasons.Add(Localizer.Pick(ctx,
                $"warunek: pole '{label}' musi być kolumną widoku", $"condition: the field '{label}' must be a column of the view"));
            return;
        }
        switch (acl.Column(ctx.Role, resolved))
        {
            case ColumnRule.Masked:
                reasons.Add(Localizer.Pick(ctx,
                    $"pole '{label}' jest dla roli '{RoleLabel(ctx)}' niewidoczne ({Sensitivity(meta, ctx)}); warunek nie może z niego korzystać",
                    $"the field '{label}' is not visible to role '{RoleLabel(ctx)}' ({Sensitivity(meta, ctx)}); a condition cannot use it"));
                return;
            case ColumnRule.Hidden:
                reasons.Add(Localizer.Pick(ctx,
                    $"pole '{label}' nie jest dostępne dla roli '{RoleLabel(ctx)}'",
                    $"the field '{label}' is not available to role '{RoleLabel(ctx)}'"));
                return;
        }

        switch (meta.Type)
        {
            case FieldType.Text:
                if (f.Op is "eq" or "contains")
                {
                    if (!IsString(f.Value, 200))
                        reasons.Add(Localizer.Pick(ctx,
                            $"'{label}': wartość musi być tekstem (maks. 200 znaków)",
                            $"'{label}': the value must be text (max. 200 characters)"));
                }
                else if (f.Op == "in")
                {
                    if (!IsStringArray(f.Value, 50, null))
                        reasons.Add(Localizer.Pick(ctx, $"'{label}': 'in' wymaga listy 1–50 tekstów", $"'{label}': 'in' requires a list of 1–50 texts"));
                }
                else reasons.Add(BadOp(ctx, label, f.Op, "eq, contains, in"));
                break;

            case FieldType.Enum:
                var allowed = (meta.Values ?? []).Select(v => v.Value).ToHashSet();
                if (f.Op == "eq")
                {
                    if (!(IsString(f.Value, 200) && allowed.Contains(f.Value.GetString()!))) reasons.Add(BadEnum(ctx, label, allowed));
                }
                else if (f.Op == "in")
                {
                    if (!IsStringArray(f.Value, 50, allowed)) reasons.Add(BadEnum(ctx, label, allowed));
                }
                else reasons.Add(BadOp(ctx, label, f.Op, "eq, in"));
                break;

            case FieldType.Number:
                if (f.Op is not ("eq" or "gt" or "gte" or "lt" or "lte"))
                    reasons.Add(BadOp(ctx, label, f.Op, "eq, gt, gte, lt, lte"));
                else if (!IsNumber(f.Value))
                    reasons.Add(Localizer.Pick(ctx,
                        $"'{label}': wartość musi być liczbą (albo \"$me\", \"$myDepartment\")",
                        $"'{label}': the value must be a number (or \"$me\", \"$myDepartment\")"));
                break;

            case FieldType.Date:
                if (f.Op is not ("eq" or "gte" or "lte")) reasons.Add(BadOp(ctx, label, f.Op, "eq, gte, lte"));
                else if (!IsDate(f.Value))
                    reasons.Add(Localizer.Pick(ctx,
                        $"'{label}': data w formacie RRRR-MM-DD albo {string.Join(", ", DateTokens)}",
                        $"'{label}': a date as YYYY-MM-DD or {string.Join(", ", DateTokens)}"));
                break;

            case FieldType.Bool:
                if (f.Op != "eq") reasons.Add(BadOp(ctx, label, f.Op, "eq"));
                else if (f.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    reasons.Add(Localizer.Pick(ctx, $"'{label}': wartość true albo false", $"'{label}': the value is true or false"));
                break;
        }
    }

    private static bool TextFits(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= MaxTextLength;

    private static bool IsDate(JsonElement e) =>
        e.ValueKind == JsonValueKind.String
        && (DateTokens.Contains(e.GetString()!)
            || DateOnly.TryParseExact(e.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

    private static bool IsNumber(JsonElement e) =>
        (e.ValueKind == JsonValueKind.Number && e.TryGetDecimal(out _))
        || (e.ValueKind == JsonValueKind.String && e.GetString() is "$me" or "$myDepartment");

    private static bool IsString(JsonElement e, int max) =>
        e.ValueKind == JsonValueKind.String && e.GetString()!.Length <= max;

    private static bool IsStringArray(JsonElement e, int max, HashSet<string>? allowed) =>
        e.ValueKind == JsonValueKind.Array
        && e.GetArrayLength() is >= 1 and var n && n <= max
        && e.EnumerateArray().All(x => IsString(x, 200) && (allowed is null || allowed.Contains(x.GetString()!)));

    private static string BadOp(UserContext ctx, string label, string op, string allowed) =>
        Localizer.Pick(ctx,
            $"'{label}': nieznany operator '{op}' (dozwolone: {allowed})",
            $"'{label}': unknown operator '{op}' (allowed: {allowed})");

    private static string BadEnum(UserContext ctx, string label, IEnumerable<string> allowed) =>
        Localizer.Pick(ctx,
            $"'{label}': dozwolone wartości to {string.Join(", ", allowed)}",
            $"'{label}': the allowed values are {string.Join(", ", allowed)}");

    private string RoleLabel(UserContext ctx) => Label(acl.Role(ctx.Role)?.Label ?? ctx.Role, ctx);

    private string Label(string polish, UserContext ctx) => schema.Text.L(polish, ctx);

    private string Sensitivity(FieldMeta field, UserContext ctx) => Label(field.Sensitivity ?? "", ctx);
}
