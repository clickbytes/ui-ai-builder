using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Crm.App;

namespace Alive.Tests;

/// <summary>A clock frozen at a fixed date, so seeded data and "today" agree.</summary>
public sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public static readonly DateOnly Today = new(2026, 12, 16);
    public static FixedClock At() => new(new DateTimeOffset(Today.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero));
    public override DateTimeOffset GetUtcNow() => now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

public static class T
{
    public static CrmApp App(string? acl = null) => new(FixedClock.At(), acl);

    public static UserContext User(this CrmApp app, string login) =>
        app.Login(login) ?? throw new InvalidOperationException($"no user {login}");

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static async Task<ViewResult> Plan(this CrmApp app, string login, string intent)
    {
        var ctx = app.User(login);
        var raw = await new RuleBasedPlanner().PlanAsync(intent, ctx, app.Catalog(ctx));
        var spec = app.Validator.Validate(raw, ctx);
        return app.Engine.Execute(spec, ctx);
    }

    public static async Task<SpecRejectedException> PlanRejected(this CrmApp app, string login, string intent)
    {
        var ctx = app.User(login);
        var raw = await new RuleBasedPlanner().PlanAsync(intent, ctx, app.Catalog(ctx));
        return Assert.Throws<SpecRejectedException>(() => app.Validator.Validate(raw, ctx));
    }

    public static string[] Cells(this ViewResult r, params string[] fields) =>
        r.Rows.Select(row => string.Join(":", fields.Select(f => row[f]?.ToString()))).Order().ToArray();
}
