using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Crm.Data;
using Alive.Crm.Domain;

namespace Alive.Crm.App;

/// <summary>A business rule refused the command (as opposed to the ACL).</summary>
public sealed class BusinessRuleException(string message) : Exception(message);

/// <summary>
/// The normal operations of the application. Every write goes through
/// <see cref="SecureDataSource"/>, so the ACL decides who may do what to which rows.
/// </summary>
public sealed class CrmCommands(SecureDataSource data, InMemoryCrmContext context)
{
    private static readonly string[] RequestableTypes =
        [AbsenceTypes.Annual, AbsenceTypes.Maternity, AbsenceTypes.Parental, AbsenceTypes.Sick, AbsenceTypes.Unpaid, AbsenceTypes.Occasional];

    public Absence RequestAbsence(UserContext ctx, int? employeeId, string type, DateOnly from, DateOnly to)
    {
        if (!RequestableTypes.Contains(type)) throw new BusinessRuleException($"nieznany typ nieobecności '{type}'");
        if (to < from) throw new BusinessRuleException("data końcowa przed początkową");
        if (to.DayNumber - from.DayNumber > 365) throw new BusinessRuleException("nieobecność dłuższa niż rok");
        var employee = context.Employee(employeeId ?? ctx.EmployeeId);
        var absence = new Absence
        {
            EmployeeId = employee.Id, Employee = employee, Type = type, From = from, To = to,
            Days = to.DayNumber - from.DayNumber + 1, Status = AbsenceStatuses.Requested,
        };
        data.Create("absences", absence, ctx);
        return absence;
    }

    public Absence DecideAbsence(UserContext ctx, int id, bool approve)
    {
        return data.Update<Absence>("absences", id, ctx, ["status"], a =>
        {
            if (a.EmployeeId == ctx.EmployeeId) throw new BusinessRuleException("nie można rozpatrzyć własnego wniosku");
            if (a.Status != AbsenceStatuses.Requested) throw new BusinessRuleException("wniosek został już rozpatrzony");
            a.Status = approve ? AbsenceStatuses.Approved : AbsenceStatuses.Rejected;
        });
    }

    public Customer CreateCustomer(UserContext ctx, string name, string city, string industry, int? ownerId)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw new BusinessRuleException("nazwa klienta 1–120 znaków");
        var owner = context.Employee(ownerId ?? ctx.EmployeeId);
        var customer = new Customer { Name = name.Trim(), City = city.Trim(), Industry = industry.Trim(), OwnerId = owner.Id, Owner = owner };
        data.Create("customers", customer, ctx);
        return customer;
    }

    public Deal ChangeDealStage(UserContext ctx, int id, string stage)
    {
        if (!DealStages.All.Contains(stage)) throw new BusinessRuleException($"nieznany etap '{stage}'");
        return data.Update<Deal>("deals", id, ctx, ["stage"], d => d.Stage = stage);
    }
}
