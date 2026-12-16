using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Alive.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Alive.Tests;

/// <summary>The tile board end to end through HTTP: starter tiles, faces, preview, send, undo, log, copilot, language.</summary>
public sealed class TileHttpScenarios : IAsyncLifetime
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

    private async Task<(HttpStatusCode Status, JsonNode Body)> Send(string login, HttpMethod method, string url, object? body = null, string lang = "pl")
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-User", login);
        req.Headers.Add("X-Lang", lang);
        if (body is not null) req.Content = JsonContent.Create(body);
        using var res = await _http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) ?? new JsonObject());
    }

    private async Task<JsonArray> Board(string login, string lang = "pl")
    {
        var (status, body) = await Send(login, HttpMethod.Get, "/api/tiles", lang: lang);
        Assert.Equal(HttpStatusCode.OK, status);
        return body.AsArray();
    }

    [Theory]
    [InlineData("anna")]
    [InlineData("piotr")]
    [InlineData("jan")]
    [InlineData("ewa")]
    [InlineData("marta")]
    [InlineData("barbara")]
    public async Task Every_user_starts_with_working_tiles(string login)
    {
        var board = await Board(login);
        Assert.NotEmpty(board);
        Assert.All(board, t =>
        {
            Assert.Equal("saved", t!["state"]!.GetValue<string>());
            Assert.NotNull(t["face"]); // every starter runs for its user (none asleep)
        });
    }

    [Fact]
    public async Task Boards_are_private()
    {
        var anna = await Board("anna");
        var id = anna[0]!["id"]!.GetValue<int>();
        var (status, _) = await Send("marta", HttpMethod.Get, $"/api/tiles/{id}");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Unused_leave_tile_previews_sends_and_undoes()
    {
        var tile = (await Board("anna")).First(t => t!["actions"]!.AsArray().Any(a => a!["action"]!.GetValue<string>() == "sendEmail"))!;
        var id = tile["id"]!.GetValue<int>();
        var index = tile["actions"]!.AsArray().First(a => a!["action"]!.GetValue<string>() == "sendEmail")!["index"]!.GetValue<int>();

        var (_, detail) = await Send("anna", HttpMethod.Get, $"/api/tiles/{id}");
        var rowIds = detail["result"]!["rows"]!.AsArray().Select(r => r!["_id"]!.GetValue<int>()).ToArray();
        Assert.NotEmpty(rowIds);
        Assert.NotEmpty(detail["manifest"]!["can"]!.AsArray());
        Assert.NotEmpty(detail["recipe"]!.AsArray());

        var (pStatus, preview) = await Send("anna", HttpMethod.Post, $"/api/tiles/{id}/actions/{index}/preview", new { rowIds });
        Assert.Equal(HttpStatusCode.OK, pStatus);
        var effects = preview["effects"]!.AsArray();
        Assert.Equal(rowIds.Length, effects.Count);
        Assert.All(effects, e => Assert.Equal("email", e!["kind"]!.GetValue<string>()));

        var (eStatus, outcome) = await Send("anna", HttpMethod.Post, $"/api/tiles/{id}/actions/{index}/execute", new { rowIds });
        Assert.Equal(HttpStatusCode.OK, eStatus);
        var outboxIds = outcome["outboxIds"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
        Assert.Equal(rowIds.Length, outboxIds.Length);

        var (_, outbox) = await Send("anna", HttpMethod.Get, "/api/outbox");
        Assert.All(outbox.AsArray(), m => Assert.Equal("queued", m!["status"]!.GetValue<string>()));
        Assert.Empty((await Send("marta", HttpMethod.Get, "/api/outbox")).Body.AsArray()); // not hers

        var (forbidden, _) = await Send("marta", HttpMethod.Post, $"/api/outbox/{outboxIds[0]}/undo");
        Assert.NotEqual(HttpStatusCode.OK, forbidden);
        var (uStatus, undone) = await Send("anna", HttpMethod.Post, $"/api/outbox/{outboxIds[0]}/undo");
        Assert.Equal(HttpStatusCode.OK, uStatus);
        Assert.Equal("cancelled", undone["status"]!.GetValue<string>());

        var (_, log) = await Send("anna", HttpMethod.Get, "/api/actions/log");
        Assert.Contains(log.AsArray(), e => e!["action"]!.GetValue<string>() == "sendEmail");
    }

    [Fact]
    public async Task Forged_row_ids_are_ignored()
    {
        var tile = (await Board("piotr")).First(t => t!["actions"]!.AsArray().Any(a => a!["action"]!.GetValue<string>() == "sendEmail"))!;
        var id = tile["id"]!.GetValue<int>();
        var index = tile["actions"]!.AsArray().First(a => a!["action"]!.GetValue<string>() == "sendEmail")!["index"]!.GetValue<int>();
        var (_, preview) = await Send("piotr", HttpMethod.Post, $"/api/tiles/{id}/actions/{index}/preview", new { rowIds = new[] { 9001, 9002 } });
        Assert.Empty(preview["effects"]!.AsArray());
        Assert.NotEmpty(preview["notes"]!.AsArray());
    }

    [Fact]
    public async Task Copilot_tile_draft_then_saved_on_the_board()
    {
        var (status, draft) = await Send("anna", HttpMethod.Post, "/api/copilot/tile",
            new { intent = "przypomnij osobom z niewykorzystanym urlopem powyżej 10 dni" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("draft", draft["tile"]!["state"]!.GetValue<string>());
        Assert.Equal("sendEmail", draft["spec"]!["actions"]![0]!["action"]!.GetValue<string>());
        var id = draft["tile"]!["id"]!.GetValue<int>();

        // A draft cannot act yet.
        var (blocked, _) = await Send("anna", HttpMethod.Post, $"/api/tiles/{id}/actions/0/execute", new { rowIds = new[] { 1 } });
        Assert.Equal(HttpStatusCode.Conflict, blocked);

        var (_, saved) = await Send("anna", HttpMethod.Post, $"/api/tiles/{id}/save", new { title = "Urlopy do wykorzystania" });
        Assert.Equal("saved", saved["tile"]!["state"]!.GetValue<string>());
        Assert.Contains(await Board("anna"), t => t!["title"]!.GetValue<string>() == "Urlopy do wykorzystania");
    }

    [Fact]
    public async Task Employee_cannot_get_an_email_tile_to_other_people()
    {
        var (status, body) = await Send("marta", HttpMethod.Post, "/api/copilot/tile",
            new { intent = "wyślij maila wszystkim z niewykorzystanym urlopem" });
        // Either the copilot leaves the action out (marta has no sendEmail) or the validator refuses it.
        if (status == HttpStatusCode.OK)
            Assert.DoesNotContain(body["spec"]!["actions"]!.AsArray(), a => a!["action"]!.GetValue<string>() == "sendEmail");
        else
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
    }

    [Fact]
    public async Task English_board_uses_english_titles()
    {
        var pl = await Board("anna");
        var en = await Board("anna", "en");
        Assert.Equal(pl.Count, en.Count);
        Assert.Contains(en, t => t!["title"]!.GetValue<string>() != pl.First(p => p!["id"]!.GetValue<int>() == t["id"]!.GetValue<int>())!["title"]!.GetValue<string>());
    }
}
