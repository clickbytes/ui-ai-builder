using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alive.Core.Specs;

/// <summary>
/// A view composition: data, never code. Produced by the copilot (untrusted), checked by
/// <see cref="SpecValidator"/>, executed by <see cref="Query.ViewEngine"/>.
/// </summary>
public sealed record ViewSpec
{
    public required string Title { get; init; }

    /// <summary><c>table</c> or <c>summary</c> (count per group).</summary>
    public required string Component { get; init; }

    public required string Entity { get; init; }
    public required List<string> Columns { get; init; }
    public List<FilterSpec> Filters { get; init; } = [];
    public string? GroupBy { get; init; }
    public SortSpec? Sort { get; init; }
    public int Limit { get; init; } = 100;
    public Dictionary<string, ParameterSpec> Parameters { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };
}

/// <summary>
/// A filter. <see cref="Value"/> depends on the field type: a string, a number, a boolean,
/// an array of strings (op <c>in</c>), a date (<c>YYYY-MM-DD</c>, <c>$today</c>,
/// <c>$monthStart</c>, <c>$monthEnd</c>, <c>{"param": "name"}</c>) or, for
/// <c>period overlaps</c>, <c>{"from": date, "to": date}</c> or <c>{"param": "name"}</c>.
/// </summary>
public sealed record FilterSpec
{
    public required string Field { get; init; }
    public required string Op { get; init; }
    public required JsonElement Value { get; init; }
}

public sealed record SortSpec
{
    public required string Field { get; init; }
    public string Direction { get; init; } = "asc";
}

/// <summary>A runtime parameter of the view; only date ranges for now.</summary>
public sealed record ParameterSpec
{
    public string Type { get; init; } = "dateRange";
    public string? Label { get; init; }

    /// <summary><c>today</c>, <c>thisMonth</c> or <c>last30Days</c>.</summary>
    public string Default { get; init; } = "today";
}

/// <summary>The validator refused the spec; <see cref="Reasons"/> are user-facing explanations.</summary>
public sealed class SpecRejectedException(IReadOnlyList<string> reasons)
    : Exception("spec rejected: " + string.Join("; ", reasons))
{
    public IReadOnlyList<string> Reasons { get; } = reasons;
}
