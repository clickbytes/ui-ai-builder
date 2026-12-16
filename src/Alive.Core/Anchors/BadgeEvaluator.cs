using Alive.Core.Access;
using Alive.Core.Query;
using Alive.Core.Specs;

namespace Alive.Core.Anchors;

/// <summary>
/// Computes the badges of a column anchor. For each row of the list, the first case whose conditions all hold
/// gives the row its tone and text; rows with no matching case get none. Deterministic, no model involved.
/// The values are the rows of the sensor view, already masked by the secure data layer, so a condition can only
/// use what the user sees. The row matching is shared with <see cref="ShowWhen"/> (<see cref="RowMatcher"/>).
/// </summary>
public sealed class BadgeEvaluator
{
    public IReadOnlyList<BadgeValue> Evaluate(BadgeRule rule, ViewResult result, UserContext ctx, DateOnly today)
    {
        var badges = new List<BadgeValue>();
        foreach (var row in result.Rows)
        {
            if (row.GetValueOrDefault(ViewEngine.KeyColumn) is not int rowId) continue;
            var hit = rule.Cases.FirstOrDefault(c => RowMatcher.Matches(c.When, row, result.Columns, ctx, today));
            if (hit is null) continue;
            var text = ctx.English && !string.IsNullOrWhiteSpace(hit.TextEn) ? hit.TextEn : hit.Text;
            badges.Add(new BadgeValue(rowId, hit.Tone, text));
        }
        return badges;
    }
}
