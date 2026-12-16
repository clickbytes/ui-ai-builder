using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Crm.App;
using Alive.Crm.Domain;

namespace Alive.Tests;

/// <summary>The application keeps working normally: writes go through the same ACL.</summary>
public class OperationScenarios
{
    private static readonly DateOnly Day = FixedClock.Today.AddDays(30);

    [Fact]
    public void Employee_requests_own_leave_but_not_for_someone_else()
    {
        var app = T.App();
        var marta = app.User("marta");
        var a = app.Commands.RequestAbsence(marta, null, AbsenceTypes.Annual, Day, Day.AddDays(4));
        Assert.Equal(5, a.Days);
        Assert.Equal(AbsenceStatuses.Requested, a.Status);
        Assert.Throws<AccessDeniedException>(() => app.Commands.RequestAbsence(marta, 4, AbsenceTypes.Annual, Day, Day));
    }

    [Fact]
    public void Manager_decides_department_requests_but_not_own_or_other_departments()
    {
        var app = T.App();
        var marta = app.User("marta");
        var piotr = app.User("piotr");
        var jan = app.User("jan");
        var request = app.Commands.RequestAbsence(marta, null, AbsenceTypes.Annual, Day, Day);

        Assert.Throws<NotFoundException>(() => app.Commands.DecideAbsence(jan, request.Id, true)); // Sales manager, IT row: not visible
        Assert.Equal(AbsenceStatuses.Approved, app.Commands.DecideAbsence(piotr, request.Id, true).Status);
        Assert.Throws<BusinessRuleException>(() => app.Commands.DecideAbsence(piotr, request.Id, false));

        var own = app.Commands.RequestAbsence(piotr, null, AbsenceTypes.Annual, Day, Day);
        Assert.Throws<BusinessRuleException>(() => app.Commands.DecideAbsence(piotr, own.Id, true));
    }

    [Fact]
    public void Employee_cannot_approve_and_unknown_rows_look_missing()
    {
        var app = T.App();
        var marta = app.User("marta");
        Assert.Throws<NotFoundException>(() => app.Commands.DecideAbsence(marta, 2, true)); // Tomasz's absence: not visible
        Assert.Throws<NotFoundException>(() => app.Commands.DecideAbsence(marta, 999, true));
    }

    [Fact]
    public void Sales_moves_own_deal_but_not_a_colleagues()
    {
        var app = T.App();
        var ewa = app.User("ewa");
        Assert.Equal(DealStages.Negotiation, app.Commands.ChangeDealStage(ewa, 1, DealStages.Negotiation).Stage);
        Assert.Throws<NotFoundException>(() => app.Commands.ChangeDealStage(ewa, 3, DealStages.Won)); // Michał's deal
        Assert.Throws<BusinessRuleException>(() => app.Commands.ChangeDealStage(ewa, 1, "drop table"));
    }

    [Fact]
    public void New_rows_show_up_in_live_views_at_once()
    {
        var app = T.App();
        var ewa = app.User("ewa");
        app.Commands.CreateCustomer(ewa, "Nowy Klient", "Łódź", "usługi", null);
        var marta = app.User("marta");
        Assert.Throws<AccessDeniedException>(() => app.Commands.CreateCustomer(marta, "X", "Y", "Z", null));

        var spec = app.Validator.Validate(T.Json("""{ "title": "Klienci z Łodzi", "component": "table", "entity": "customers", "columns": ["name", "owner.fullName"], "filters": [{ "field": "city", "op": "eq", "value": "Łódź" }] }"""), ewa);
        Assert.Equal(["Nowy Klient:Ewa Szymańska"], app.Engine.Execute(spec, ewa).Cells("name", "owner.fullName"));
    }

    [Fact]
    public void Updates_cannot_touch_columns_the_role_cannot_see()
    {
        var app = T.App();
        var piotr = app.User("piotr");
        Assert.Throws<AccessDeniedException>(() =>
            app.Data.Update<Absence>("absences", 1, piotr, ["type"], a => a.Type = AbsenceTypes.Annual));
    }
}
