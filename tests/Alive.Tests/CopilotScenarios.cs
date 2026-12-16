using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alive.Copilot;
using Alive.Core.Access;
using Alive.Core.Planning;
using Alive.Server;
using Microsoft.AspNetCore.TestHost;

namespace Alive.Tests;

/// <summary>LLM planners: parsing answers, plan-to-spec conversion and refusals. No model is called here.</summary>
public class CopilotScenarios
{
    [Theory]
    [InlineData("> build · deepseek-v4.1-flash-free\n{\"entity\":\"absences\",\"title\":\"x\"}\n")]
    [InlineData("Here it is:\n```json\n{\"entity\": \"absences\", \"title\": \"x\"}\n```\nDone.")]
    [InlineData("\u001b[0m\n{\"entity\":\"absences\"}")]
    public void OpenCode_answers_are_parsed(string output)
    {
        Assert.True(OpenCodePlanner.TryParsePlan(output.Replace("\u001b[0m", ""), out var plan));
        Assert.Equal("absences", plan!["entity"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("I cannot do that.")]
    [InlineData("{ not json }")]
    [InlineData("{\"title\": \"no entity\"}")]
    public void OpenCode_answers_without_a_plan_are_not_taken(string output) =>
        Assert.False(OpenCodePlanner.TryParsePlan(output, out _));

    [Fact]
    public void A_plan_becomes_a_spec_that_the_validator_accepts()
    {
        var plan = JsonNode.Parse("""
            { "title": "Urlopy w moim dziale", "component": "table", "entity": "absences",
              "columns": ["employee.fullName", "from", "to"],
              "filters": [ { "field": "period", "op": "overlaps", "valueJson": "{\"param\":\"range\"}" },
                           { "field": "employee.department.id", "op": "eq", "valueJson": "\"$myDepartment\"" } ],
              "groupBy": null, "sortField": "from", "sortDirection": "asc", "limit": 50,
              "dateRangeDefault": "thisMonth", "refusal": null }
            """)!.AsObject();
        var app = T.App();
        var anna = app.User("anna"); // HR sees everyone; the token narrows to her own department (Kadry)
        var spec = app.Validator.Validate(ClaudePlanner.PlanToSpec(plan), anna);
        Assert.Equal("thisMonth", spec.Parameters["range"].Default);
        var rows = app.Engine.Execute(spec, anna).Rows;
        Assert.Empty(rows); // nobody from Kadry is absent this month

        var piotr = app.User("piotr");
        var it = app.Engine.Execute(app.Validator.Validate(ClaudePlanner.PlanToSpec(plan), piotr), piotr);
        Assert.Equal(["Katarzyna Lewandowska", "Marta Wiśniewska", "Tomasz Wójcik"], it.Cells("employee.fullName"));
    }

    [Fact]
    public void A_refusal_in_the_plan_is_a_refusal_not_a_failure()
    {
        var plan = JsonNode.Parse("""{ "refusal": "Pole „Typ” jest dla Twojej roli niewidoczne.", "entity": "absences" }""")!.AsObject();
        var e = Assert.Throws<PlannerRefusedException>(() => ClaudePlanner.PlanToSpec(plan));
        Assert.Contains("niewidoczne", e.Message);
    }

    [Fact]
    public async Task Planner_refusal_reaches_the_user_as_422_with_the_reason()
    {
        await using var app = AliveServer.Build(new AliveOptions { Clock = FixedClock.At(), Planner = new RefusingPlanner() }, h => h.UseTestServer());
        await app.StartAsync();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/copilot") { Content = JsonContent.Create(new { intent = "x" }) };
        req.Headers.Add("X-User", "piotr");
        var res = await app.GetTestClient().SendAsync(req);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        Assert.Equal("typ niewidoczny", body["reasons"]![0]!.GetValue<string>());
    }

    [Fact]
    public void The_opencode_prompt_carries_only_the_users_catalog()
    {
        var app = T.App();
        var prompt = OpenCodePlanner.Prompt("pokaż klientów", app.Catalog(app.User("marta")));
        Assert.DoesNotContain("customers", prompt);
        Assert.DoesNotContain("hiredOn", prompt);
        Assert.Contains("payslips", prompt);
    }

    private sealed class RefusingPlanner : IViewPlanner
    {
        public string Name => "refusing";
        public Task<JsonElement> PlanAsync(string intent, UserContext ctx, CatalogView catalog, CancellationToken ct = default) =>
            throw new PlannerRefusedException("typ niewidoczny");
    }
}
