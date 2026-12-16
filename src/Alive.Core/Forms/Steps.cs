namespace Alive.Core.Forms;

/// <summary>
/// Server side of the wizard (N10 of docs/FORMS-PLAN.md). A step is a list of sections. A step is visible when one of
/// its fields is visible in the evaluation, so a step's or a section's visibleWhen hides all of its fields at once.
/// Next is blocked by the errors of the visible fields of the steps walked so far; the form is checked again at submit.
/// Pass the form as the role sees it (<see cref="FormValidationResult.Filtered"/>): step indexes refer to that form.
/// </summary>
public static class FormSteps
{
    /// <summary>How many steps the user walks through: the form's steps, or one page when it has none.</summary>
    public static int Count(FormSpec form) => form.Steps is { Count: > 0 } steps ? steps.Count : 1;

    /// <summary>Indexes of the steps with at least one visible field. A form without steps has the single step 0.</summary>
    public static IReadOnlyList<int> Visible(FormSpec form, FormEvaluation eval)
    {
        if (form.Steps is not { Count: > 0 } steps) return [0];
        var visible = new List<int>();
        for (var i = 0; i < steps.Count; i++)
            if (Fields(form, steps[i].Sections).Any(f => IsVisible(eval, f.Part, f.Field)))
                visible.Add(i);
        return visible;
    }

    /// <summary>
    /// The errors that block Next at <paramref name="step"/>: the errors of the visible fields of steps 0..step. Form-level
    /// checks (path <c>form</c>) are not field errors, so they wait for the submit, like the errors of other steps.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="step"/> is not a step of the form.</exception>
    public static IReadOnlyList<FormError> Validate(FormSpec form, FormEvaluation eval, int step)
    {
        if (step < 0 || step >= Count(form))
            throw new ArgumentOutOfRangeException(nameof(step), $"the form has {Count(form)} step(s)");

        var sectionIds = form.Steps is { Count: > 0 } steps
            ? steps.Take(step + 1).SelectMany(s => s.Sections)
            : form.Sections.Select(s => s.Id);
        var fields = Fields(form, sectionIds).ToList();
        return eval.Errors
            .Where(e => eval.States.TryGetValue(e.Path, out var state) && state.Visible
                && fields.Any(f => Targets(e.Path, f.Part, f.Field)))
            .ToList();
    }

    /// <summary>The (part, field) pairs of the given sections, in form order.</summary>
    private static IEnumerable<(string Part, string Field)> Fields(FormSpec form, IEnumerable<string> sectionIds)
    {
        var ids = sectionIds.ToHashSet(StringComparer.Ordinal);
        foreach (var section in form.Sections.Where(s => ids.Contains(s.Id)))
            foreach (var field in section.Fields)
                yield return (section.Part, field.Field);
    }

    /// <summary>True when some row of the part shows the field (keys are <c>part.field</c>, or <c>part[i].field</c> in a list).</summary>
    private static bool IsVisible(FormEvaluation eval, string part, string field) =>
        eval.States.Any(kv => kv.Value.Visible && Targets(kv.Key, part, field));

    /// <summary>True when the state or error path belongs to the field: <c>part.field</c>, or <c>part[index].field</c> of a list.</summary>
    private static bool Targets(string path, string part, string field)
    {
        if (path == part + "." + field) return true;
        var prefix = part + "[";
        var suffix = "]." + field;
        if (path.Length < prefix.Length + suffix.Length
            || !path.StartsWith(prefix, StringComparison.Ordinal)
            || !path.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        var index = path[prefix.Length..^suffix.Length];
        return index.Length > 0 && index.All(char.IsAsciiDigit);
    }
}
