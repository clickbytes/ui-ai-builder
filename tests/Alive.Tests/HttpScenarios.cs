using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alive.Core.Access;
using Alive.Core.Planning;
using Alive.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Alive.Tests;

/// <summary>End to end through HTTP: copilot, draft, save, menu, privacy of views, export.</summary>
public sealed class HttpScenarios : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _app = AliveServer.Build(new AliveOptions { Clock = FixedClock.At() }, h => h.UseTestServer());
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task<(HttpStatusCode Status, JsonNode Body)> Send(string login, HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-User", login);
        if (body is not null) req.Content = JsonContent.Create(body);
        using var res = await _http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) ?? new JsonObject());
    }

    [Fact]
    public async Task Unknown_user_is_unauthorized()
    {
        var (status, _) = await Send("mallory", HttpMethod.Get, "/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Lifecycle_draft_then_saved_in_my_menu_private_to_me_exportable()
    {
        var (status, created) = await Send("anna", HttpMethod.Post, "/api/copilot", new { intent = "pokaż osoby na L4" });
        Assert.Equal(HttpStatusCode.OK, status);
        var id = created["view"]!["id"]!.GetValue<int>();
        Assert.Equal("draft", created["view"]!["state"]!.GetValue<string>());
        Assert.Equal("Katarzyna Lewandowska", created["result"]!["rows"]![0]!["employee.fullName"]!.GetValue<string>());

        var (_, me) = await Send("anna", HttpMethod.Get, "/api/me");
        Assert.Contains(me["views"]!.AsArray(), v => v!["id"]!.GetValue<int>() == id);

        var (_, saved) = await Send("anna", HttpMethod.Post, $"/api/views/{id}/save", new { title = "Na zwolnieniu lekarskim" });
        Assert.Equal("saved", saved["view"]!["state"]!.GetValue<string>());
        Assert.Equal("Na zwolnieniu lekarskim", saved["view"]!["title"]!.GetValue<string>());

        var (runStatus, run) = await Send("anna", HttpMethod.Post, $"/api/views/{id}/run", new { });
        Assert.Equal(HttpStatusCode.OK, runStatus);
        Assert.Equal(1, run["view"]!["uses"]!.GetValue<int>());

        // Another user, even with more rights, does not see it.
        Assert.Equal(HttpStatusCode.NotFound, (await Send("barbara", HttpMethod.Post, $"/api/views/{id}/run", new { })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send("barbara", HttpMethod.Delete, $"/api/views/{id}")).Status);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/views/{id}/export");
        req.Headers.Add("X-User", "anna");
        var export = await (await _http.SendAsync(req)).Content.ReadAsStringAsync();
        Assert.Contains("BuiltInScreens.All", export);
        Assert.Contains("\"entity\": \"absences\"", export);
    }

    [Fact]
    public async Task Refusal_explains_instead_of_returning_an_empty_view()
    {
        var (status, body) = await Send("piotr", HttpMethod.Post, "/api/copilot", new { intent = "pokaż osoby na urlopie wypoczynkowym i macierzyńskim" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("not visible", body["reasons"]![0]!.GetValue<string>()); // the server answers in English by default
    }

    [Fact]
    public async Task Hand_written_spec_goes_through_the_same_checks()
    {
        var spec = new { title = "x", component = "table", entity = "customers", columns = new[] { "name" } };
        var (status, _) = await Send("marta", HttpMethod.Post, "/api/views", new { spec });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        var (ok, _) = await Send("ewa", HttpMethod.Post, "/api/views", new { spec });
        Assert.Equal(HttpStatusCode.OK, ok);
    }

    [Fact]
    public async Task Normal_operations_work_through_http_with_acl_errors_mapped()
    {
        var (status, body) = await Send("marta", HttpMethod.Post, "/api/absences", new { type = "annual", from = "2027-01-10", to = "2027-01-12" });
        Assert.Equal(HttpStatusCode.OK, status);
        var id = body["absence"]!["id"]!.GetValue<int>();

        Assert.Equal(HttpStatusCode.Forbidden, (await Send("marta", HttpMethod.Post, "/api/absences", new { type = "annual", from = "2027-01-10", to = "2027-01-12", employeeId = 4 })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send("jan", HttpMethod.Post, $"/api/absences/{id}/decision", new { approve = true })).Status);
        var (approved, decision) = await Send("piotr", HttpMethod.Post, $"/api/absences/{id}/decision", new { approve = true });
        Assert.Equal(HttpStatusCode.OK, approved);
        Assert.Equal("approved", decision["absence"]!["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await Send("piotr", HttpMethod.Post, $"/api/absences/{id}/decision", new { approve = false })).Status);

        var (screen, run) = await Send("marta", HttpMethod.Post, "/api/screens/my-absences/run", new { });
        Assert.Equal(HttpStatusCode.OK, screen);
        Assert.Contains(run["result"]!["rows"]!.AsArray(), r => r!["_id"]!.GetValue<int>() == id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("piotr", HttpMethod.Post, "/api/screens/payroll/run", new { })).Status);
    }

    [Fact]
    public async Task Planner_failure_is_reported_not_swallowed()
    {
        await using var app = AliveServer.Build(new AliveOptions { Clock = FixedClock.At(), Planner = new FailingPlanner() }, h => h.UseTestServer());
        await app.StartAsync();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/copilot") { Content = JsonContent.Create(new { intent = "cokolwiek" }) };
        req.Headers.Add("X-User", "anna");
        var res = await app.GetTestClient().SendAsync(req);
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
    }

    private sealed class FailingPlanner : IViewPlanner
    {
        public string Name => "failing";
        public Task<JsonElement> PlanAsync(string intent, UserContext ctx, CatalogView catalog, CancellationToken ct = default) =>
            throw new PlannerException("copilot niedostępny");
    }
}
