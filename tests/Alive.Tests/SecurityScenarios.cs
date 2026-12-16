using Alive.Core.Access;
using Alive.Core.Specs;

namespace Alive.Tests;

/// <summary>Three layers: the spec format, the validator's policies and the secure data layer, each holding on its own.</summary>
public class SecurityScenarios
{
    private const string Base = """ "title": "x", "component": "table", """;

    public static TheoryData<string, string, string> Malicious => new()
    {
        { "unknown entity (raw table)", $$"""{ {{Base}} "entity": "kadry.pracownik", "columns": ["id"] }""", "nieznane źródło" },
        { "unknown column", $$"""{ {{Base}} "entity": "employees", "columns": ["pesel"] }""", "nieznane pole" },
        { "hidden column", $$"""{ {{Base}} "entity": "employees", "columns": ["hiredOn"] }""", "nie jest dostępne" },
        { "hidden column via a relation", $$"""{ {{Base}} "entity": "absences", "columns": ["employee.hiredOn"] }""", "nie jest dostępne" },
        { "SQL in an enum value", $$"""{ {{Base}} "entity": "absences", "columns": ["type"], "filters": [{ "field": "status", "op": "eq", "value": "x' or 1=1 --" }] }""", "dozwolone wartości" },
        { "unknown operator", $$"""{ {{Base}} "entity": "employees", "columns": ["fullName"], "filters": [{ "field": "fullName", "op": "raw", "value": "1=1" }] }""", "nieznany operator" },
        { "limit above the cap", $$"""{ {{Base}} "entity": "employees", "columns": ["fullName"], "limit": 100000 }""", "limit" },
        { "extra property", $$"""{ {{Base}} "entity": "employees", "columns": ["fullName"], "sql": "select * from payslips" }""", "niepoprawny format" },
        { "source without access", $$"""{ {{Base}} "entity": "customers", "columns": ["name"], "filters": [] }""", "nie ma dostępu do źródła 'Klienci'" },
        { "undeclared parameter", $$"""{ {{Base}} "entity": "absences", "columns": ["from"], "filters": [{ "field": "period", "op": "overlaps", "value": { "param": "r" } }] }""", "niezadeklarowany parametr" },
        { "unknown component", """{ "title": "x", "component": "script", "entity": "employees", "columns": ["fullName"] }""", "nieznany komponent" },
    };

    [Theory]
    [MemberData(nameof(Malicious))]
    public void Specs_outside_the_catalog_are_rejected(string name, string json, string? expected)
    {
        var app = T.App();
        var marta = app.User("marta");
        var e = Assert.Throws<SpecRejectedException>(() => app.Validator.Validate(T.Json(json), marta));
        if (expected is not null) Assert.Contains(e.Reasons, r => r.Contains(expected));
        Assert.NotEmpty(name);
    }

    [Fact]
    public void Bypassing_the_validator_an_employee_still_gets_no_customers_and_a_manager_only_own_payslips()
    {
        var app = T.App();
        var customers = new ViewSpec { Title = "x", Component = "table", Entity = "customers", Columns = ["name"] };
        Assert.Throws<AccessDeniedException>(() => app.Engine.Execute(customers, app.User("marta")));

        var payslips = new ViewSpec { Title = "x", Component = "table", Entity = "payslips", Columns = ["employee.fullName", "gross"] };
        Assert.All(app.Engine.Execute(payslips, app.User("piotr")).Rows, r => Assert.Equal("Piotr Nowak", r["employee.fullName"]));
    }

    [Fact]
    public void Bypassing_the_validator_a_hidden_column_cannot_be_read()
    {
        var app = T.App();
        var spec = new ViewSpec { Title = "x", Component = "table", Entity = "absences", Columns = ["employee.hiredOn"] };
        Assert.Throws<AccessDeniedException>(() => app.Engine.Execute(spec, app.User("marta")));
    }

    [Fact]
    public void Bypassing_the_validator_the_masked_type_stays_masked_and_filters_find_nothing()
    {
        var app = T.App();
        var piotr = app.User("piotr");
        var filter = new ViewSpec
        {
            Title = "x", Component = "table", Entity = "absences", Columns = ["employee.fullName", "type"],
            Filters = [new FilterSpec { Field = "type", Op = "eq", Value = T.Json("\"maternity\"") }],
        };
        Assert.Empty(app.Engine.Execute(filter, piotr).Rows);

        var group = new ViewSpec { Title = "x", Component = "summary", Entity = "absences", Columns = ["type"], GroupBy = "type" };
        var rows = app.Engine.Execute(group, piotr).Rows;
        var only = Assert.Single(rows, r => (string?)r["type"] != "annual"); // Piotr's own past leave keeps its type
        Assert.Equal("absence", only["type"]);
    }

    [Fact]
    public void Row_scope_holds_even_with_a_filter_reaching_outside()
    {
        var app = T.App();
        var spec = new ViewSpec
        {
            Title = "x", Component = "table", Entity = "payslips", Columns = ["employee.fullName", "gross"],
            Filters = [new FilterSpec { Field = "employee.fullName", Op = "eq", Value = T.Json("\"Barbara Kamińska\"") }],
        };
        Assert.Empty(app.Engine.Execute(spec, app.User("marta")).Rows);
        Assert.Equal(3, app.Engine.Execute(spec, app.User("anna")).Rows.Count);
    }

    [Fact]
    public void A_saved_view_is_revalidated_when_the_acl_changes()
    {
        var acl = Crm.App.CrmApp.DefaultAcl();
        var app = T.App(acl);
        var anna = app.User("anna");
        var spec = app.Validator.Validate(T.Json("""{ "title": "Płace", "component": "table", "entity": "payslips", "columns": ["gross"] }"""), anna);

        var stricter = T.App(acl.Replace("""{ "entity": "payslips", "read": "All" }""", """{ "entity": "payslips", "read": "Self", "columns": { "gross": "Hidden" } }"""));
        var e = Assert.Throws<SpecRejectedException>(() => stricter.Validator.Validate(spec, stricter.User("anna")));
        Assert.Contains(e.Reasons, r => r.Contains("Brutto"));
    }
}
