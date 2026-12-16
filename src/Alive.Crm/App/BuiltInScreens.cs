using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Specs;

namespace Alive.Crm.App;

/// <summary>A screen shipped with the application. It is a spec like any user view, only reviewed and versioned in code.</summary>
/// <summary>
/// A screen shipped with the application. It is a spec like any user view, only reviewed and versioned in code.
/// <see cref="MinScope"/>: the screen is offered only to roles whose read scope on its entity is at least this
/// (a payroll list makes sense for HR, not for someone who sees only their own payslips).
/// </summary>
public sealed record Screen(string Id, string Section, ViewSpec Spec, string[] Actions, RowScope MinScope = RowScope.Self);

/// <summary>
/// The normal application: its screens are specs too. A user view that proves itself can be
/// exported and added here through a pull request.
/// </summary>
public static class BuiltInScreens
{
    private static JsonElement V(object value) => JsonSerializer.SerializeToElement(value);

    private static readonly FilterSpec Me = new() { Field = "employee.id", Op = "eq", Value = V("$me") };

    private static readonly Dictionary<string, ParameterSpec> Today = new() { ["range"] = new() { Label = "Okres", Default = "today" } };
    private static readonly Dictionary<string, ParameterSpec> Month = new() { ["range"] = new() { Label = "Okres", Default = "thisMonth" } };

    /// <summary>The built-in screens. Ids are stable: anchors refer to them.</summary>
    public static readonly Screen[] All =
    [
        new("employees", "Firma", new ViewSpec
        {
            Title = "Pracownicy", Component = "table", Entity = "employees",
            Columns = ["fullName", "department.name", "position", "email"],
            Sort = new() { Field = "fullName" },
        }, []),
        new("absences-today", "Nieobecności", new ViewSpec
        {
            Title = "Kto jest dziś nieobecny", Component = "table", Entity = "absences",
            Columns = ["employee.fullName", "employee.department.name", "type", "from", "to", "status"],
            Filters = [new() { Field = "period", Op = "overlaps", Value = V(new { param = "range" }) }],
            Sort = new() { Field = "from" }, Parameters = Today,
        }, []),
        new("absences-requests", "Nieobecności", new ViewSpec
        {
            Title = "Wnioski urlopowe", Component = "table", Entity = "absences",
            Columns = ["employee.fullName", "type", "from", "to", "days", "status"],
            Filters = [new() { Field = "status", Op = "eq", Value = V("requested") }],
            Sort = new() { Field = "from" },
        }, ["decideAbsence"], RowScope.Department),
        new("my-absences", "Moje sprawy", new ViewSpec
        {
            Title = "Moje nieobecności", Component = "table", Entity = "absences",
            Columns = ["type", "from", "to", "days", "status"],
            Filters = [Me],
            Sort = new() { Field = "from", Direction = "desc" },
        }, ["requestAbsence"]),
        new("my-payslips", "Moje sprawy", new ViewSpec
        {
            Title = "Moje wypłaty", Component = "table", Entity = "payslips",
            Columns = ["month", "gross", "net"],
            Filters = [Me],
            Sort = new() { Field = "month", Direction = "desc" },
        }, []),
        new("customers", "Sprzedaż", new ViewSpec
        {
            Title = "Klienci", Component = "table", Entity = "customers",
            Columns = ["name", "city", "industry", "owner.fullName"],
            Sort = new() { Field = "name" },
        }, ["createCustomer"]),
        new("deals", "Sprzedaż", new ViewSpec
        {
            Title = "Szanse sprzedaży", Component = "table", Entity = "deals",
            Columns = ["title", "customer.name", "stage", "value", "expectedClose", "owner.fullName"],
            Sort = new() { Field = "expectedClose" },
        }, ["changeDealStage"]),
        new("pipeline", "Sprzedaż", new ViewSpec
        {
            Title = "Lejek: szanse według etapu", Component = "summary", Entity = "deals",
            Columns = ["stage"], GroupBy = "stage",
        }, []),
        new("payroll", "Kadry i płace", new ViewSpec
        {
            Title = "Lista płac", Component = "table", Entity = "payslips",
            Columns = ["employee.fullName", "employee.department.name", "month", "gross", "net"],
            Sort = new() { Field = "month", Direction = "desc" }, Limit = 200,
        }, [], RowScope.All),
        new("absences-month", "Kadry i płace", new ViewSpec
        {
            Title = "Nieobecności w tym miesiącu według typu", Component = "summary", Entity = "absences",
            Columns = ["type"], GroupBy = "type",
            Filters = [new() { Field = "period", Op = "overlaps", Value = V(new { param = "range" }) }],
            Parameters = Month,
        }, [], RowScope.All),
    ];

    public static Screen? Find(string id) => All.FirstOrDefault(s => s.Id == id);
}
