using Alive.Core.Access;
using Alive.Core.Specs;
using Alive.Crm.App;

namespace Alive.Tests;

/// <summary>The same sentence, different roles: the ACL decides what each user's live view shows.</summary>
public class LiveViewScenarios
{
    private const string Leave = "pokaż osoby na urlopie wypoczynkowym i macierzyńskim";

    [Fact]
    public async Task Hr_sees_everyone_on_leave_with_the_leave_type()
    {
        var r = await T.App().Plan("anna", Leave);
        Assert.Equal(
            ["Ewa Szymańska:annual", "Marta Wiśniewska:maternity", "Tomasz Wójcik:annual"],
            r.Cells("employee.fullName", "type"));
    }

    [Fact]
    public async Task Manager_filtering_by_a_masked_type_is_refused_with_an_explanation_not_an_empty_list()
    {
        var e = await T.App().PlanRejected("piotr", Leave);
        var reason = Assert.Single(e.Reasons);
        Assert.Contains("niewidoczne", reason);
        Assert.Contains("mogę pokazać wszystkie pozycje", reason);
    }

    [Fact]
    public async Task Manager_without_the_type_filter_sees_his_department_with_the_type_masked()
    {
        var r = await T.App().Plan("piotr", "kto jest dziś nieobecny");
        Assert.Equal(
            ["Katarzyna Lewandowska:absence", "Marta Wiśniewska:absence", "Tomasz Wójcik:absence"],
            r.Cells("employee.fullName", "type"));
    }

    [Fact]
    public async Task Employee_sees_only_herself_with_her_own_type()
    {
        var r = await T.App().Plan("marta", Leave);
        Assert.Equal(["Marta Wiśniewska:maternity"], r.Cells("employee.fullName", "type"));
    }

    [Fact]
    public async Task Payslips_employee_and_manager_see_only_their_own_sales_has_no_customers_for_employee()
    {
        var app = T.App();
        var mine = await app.Plan("marta", "moje wypłaty");
        Assert.Equal(3, mine.Rows.Count);
        Assert.All(mine.Rows, row => Assert.Equal("Marta Wiśniewska", row["employee.fullName"]));

        var team = await app.Plan("piotr", "wypłaty mojego zespołu");
        Assert.All(team.Rows, row => Assert.Equal("Piotr Nowak", row["employee.fullName"]));

        var e = await app.PlanRejected("marta", "klienci z Gdańska");
        Assert.Contains(e.Reasons, r => r.Contains("nie ma dostępu do źródła 'Klienci'"));
    }

    [Fact]
    public async Task Summary_counts_absences_this_month_by_type()
    {
        var r = await T.App().Plan("anna", "ile osób jest na urlopie w tym miesiącu według typu");
        var counts = r.Rows.ToDictionary(x => (string)x["type"]!, x => (int)x["count"]!);
        Assert.Equal(2, counts["annual"]);
        Assert.Equal(1, counts["maternity"]);
        Assert.Equal(1, counts["parental"]);
        Assert.Equal(1, counts["sick"]);
        Assert.False(counts.ContainsKey("occasional")); // starts next month
    }

    [Fact]
    public async Task Sales_sees_only_own_deals_manager_sees_the_department()
    {
        var app = T.App();
        var ewa = await app.Plan("ewa", "moje szanse sprzedaży");
        Assert.All(ewa.Rows, r => Assert.Equal("Ewa Szymańska", r["owner.fullName"]));
        var jan = await app.Plan("jan", "szanse sprzedaży w negocjacjach");
        Assert.Equal(["Abonament serwisowy", "Licencje roczne"], jan.Cells("title"));
        var piotr = await app.Plan("piotr", "szanse sprzedaży");
        Assert.Empty(piotr.Rows); // IT manager: department scope, no IT deals
    }

    [Fact]
    public void Date_range_argument_overrides_the_default()
    {
        var app = T.App();
        var ctx = app.User("anna");
        var spec = app.Validator.Validate(T.Json("""
            { "title": "Urlopy", "component": "table", "entity": "absences",
              "columns": ["employee.fullName"],
              "filters": [{ "field": "type", "op": "eq", "value": "annual" },
                          { "field": "period", "op": "overlaps", "value": { "param": "range" } }],
              "parameters": { "range": { "type": "dateRange", "default": "today" } } }
            """), ctx);
        var today = app.Engine.Execute(spec, ctx);
        Assert.Equal(["Ewa Szymańska", "Tomasz Wójcik"], today.Cells("employee.fullName"));
        var past = app.Engine.Execute(spec, ctx, new Dictionary<string, DateRange>
        {
            ["range"] = new(FixedClock.Today.AddDays(-70), FixedClock.Today.AddDays(-45)),
        });
        Assert.Equal(["Piotr Nowak"], past.Cells("employee.fullName"));
    }

    [Fact]
    public void Built_in_screens_follow_the_acl()
    {
        var app = T.App();
        string[] Ids(string login) => app.ScreensFor(app.User(login)).Select(s => s.Id).ToArray();
        Assert.Contains("payroll", Ids("anna"));
        Assert.DoesNotContain("payroll", Ids("piotr"));
        Assert.DoesNotContain("absences-month", Ids("piotr")); // groups by the masked type
        Assert.Contains("absences-today", Ids("piotr"));
        Assert.DoesNotContain("customers", Ids("marta"));
        Assert.Contains("deals", Ids("ewa"));
        Assert.Equal(BuiltInScreens.All.Length, Ids("barbara").Length);
    }

    [Fact]
    public void Catalog_for_a_role_omits_what_it_cannot_read()
    {
        var app = T.App();
        var marta = app.Catalog(app.User("marta"));
        Assert.DoesNotContain(marta.Entities, e => e.Name is "customers" or "deals");
        var employees = marta.Entities.Single(e => e.Name == "employees");
        Assert.DoesNotContain(employees.Fields, f => f.Path == "hiredOn");

        var piotr = app.Catalog(app.User("piotr"));
        Assert.True(piotr.Entities.Single(e => e.Name == "absences").Fields.Single(f => f.Path == "type").Masked);
        Assert.DoesNotContain(piotr.Entities, e => e.Name == "payslips" && e.Fields.Any(f => f.Path == "employee.hiredOn" && f.Masked));

        Assert.Contains(piotr.Entities.Single(e => e.Name == "absences").Fields, f => f.Path == "employee.department.name");

        var schema = piotr.JsonSchema().ToJsonString();
        Assert.DoesNotContain("hiredOnX", schema);
        Assert.Contains("\"absences\"", schema);
    }

    [Fact]
    public void Model_and_acl_are_consistent()
    {
        Assert.Empty(Crm.Domain.CrmModel.Schema.CheckDrift());
        var app = T.App();
        Assert.Empty(app.Acl.Check(Crm.Domain.CrmModel.Schema));
    }

    [Fact]
    public void An_inconsistent_acl_is_refused_at_startup()
    {
        var acl = """{ "roles": [ { "name": "x", "label": "X", "grants": [ { "entity": "absences", "read": "All", "columns": { "days": "Masked" } } ] } ] }""";
        var e = Assert.Throws<InvalidOperationException>(() => T.App(acl));
        Assert.Contains("only text/enum fields with a mask value can be masked", e.Message);
    }

    [Fact]
    public void Self_scope_without_an_owner_is_refused_at_startup()
    {
        var acl = """{ "roles": [ { "name": "x", "label": "X", "grants": [ { "entity": "departments", "read": "Self" } ] } ] }""";
        Assert.Throws<InvalidOperationException>(() => T.App(acl));
    }

    [Fact]
    public void Unknown_role_sees_nothing()
    {
        var app = T.App();
        var ghost = new UserContext(99, "ghost", "Ghost", "nobody", 3, 1);
        Assert.Throws<AccessDeniedException>(() => app.Data.Open("employees", ghost));
        Assert.Empty(app.Catalog(ghost).Entities);
    }
}
