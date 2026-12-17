namespace Alive.Crm.Domain;

// Plain entities of the micro-CRM. Enum-like fields are strings (like text columns in a
// database), with their allowed values listed in the metadata and in the constants below.

public sealed class Department
{
    public int Id { get; set; }
    public required string Name { get; set; }
}

public sealed class Employee
{
    public int Id { get; set; }
    public required string FullName { get; set; }
    public int DepartmentId { get; set; }
    public Department Department { get; set; } = null!;
    public required string Position { get; set; }
    public required string Email { get; set; }
    public DateOnly HiredOn { get; set; }
}

public static class AbsenceTypes
{
    public const string Annual = "annual", Maternity = "maternity", Parental = "parental",
        Sick = "sick", Unpaid = "unpaid", Occasional = "occasional", Masked = "absence";
}

public static class AbsenceStatuses
{
    public const string Requested = "requested", Approved = "approved", Rejected = "rejected";
}

public sealed class Absence
{
    public int Id { get; set; }
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public required string Type { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public int Days { get; set; }
    public string Status { get; set; } = AbsenceStatuses.Requested;
}

public static class CustomerKinds
{
    public const string Company = "company", Person = "person";
}

public sealed class Customer
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required string City { get; set; }
    public required string Industry { get; set; }
    /// <summary><see cref="CustomerKinds"/>: a company (has a tax ID) or a private person (no tax ID).</summary>
    public string Kind { get; set; } = CustomerKinds.Company;
    /// <summary>Polish tax ID (NIP), ten digits; empty for a private person.</summary>
    public string TaxId { get; set; } = "";
    public int OwnerId { get; set; }
    public Employee Owner { get; set; } = null!;
    /// <summary>Optimistic concurrency (not a form field): bumped on every write.</summary>
    public int Version { get; set; } = 1;
}

public static class ContactRoles
{
    public const string DecisionMaker = "decisionMaker", User = "user", Billing = "billing";
}

/// <summary>A person at a customer. Owned through the customer (row scope follows <see cref="Customer.OwnerId"/>).</summary>
public sealed class Contact
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;
    public required string FullName { get; set; }
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    /// <summary>Private mobile number: personal data, masked for managers (acl.json).</summary>
    public string MobilePhone { get; set; } = "";
    /// <summary><see cref="ContactRoles"/>.</summary>
    public string Role { get; set; } = ContactRoles.User;
    public bool IsPrimary { get; set; }
    public int Version { get; set; } = 1;
}

public static class AddressKinds
{
    public const string Correspondence = "correspondence", Billing = "billing", Delivery = "delivery", Alternative = "alternative";
}

/// <summary>An address of a customer, optionally of one of its contacts (e.g. the warehouse of a delivery).</summary>
public sealed class Address
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;
    /// <summary>Only a child foreign key (contacts.addresses): no navigation and not a form field, so expressions never see null.</summary>
    public int? ContactId { get; set; }
    /// <summary><see cref="AddressKinds"/>.</summary>
    public string Kind { get; set; } = AddressKinds.Correspondence;
    public string Street { get; set; } = "";
    public string PostalCode { get; set; } = "";
    public string City { get; set; } = "";
    public string Country { get; set; } = "Polska";
    public int Version { get; set; } = 1;
}

public static class DealStages
{
    public const string Lead = "lead", Proposal = "proposal", Negotiation = "negotiation", Won = "won", Lost = "lost";
    public static readonly string[] All = [Lead, Proposal, Negotiation, Won, Lost];
}

public sealed class Deal
{
    public int Id { get; set; }
    public required string Title { get; set; }
    public int CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;
    public required string Stage { get; set; }
    public decimal Value { get; set; }
    public DateOnly ExpectedClose { get; set; }
    public int OwnerId { get; set; }
    public Employee Owner { get; set; } = null!;
}

public sealed class Contract
{
    public int Id { get; set; }
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public required string Kind { get; set; }
    public DateOnly From { get; set; }
    public DateOnly? To { get; set; }
    public decimal GrossSalary { get; set; }
}

public sealed class Payslip
{
    public int Id { get; set; }
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public DateOnly Month { get; set; }
    public decimal Gross { get; set; }
    public decimal Net { get; set; }
}

/// <summary>Annual leave of an employee for one year: entitled, used, planned and remaining days.</summary>
public sealed class LeaveBalance
{
    public int Id { get; set; }
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public int Year { get; set; }
    public int EntitledDays { get; set; }
    public int UsedDays { get; set; }
    public int PlannedDays { get; set; }
    public int RemainingDays { get; set; }
}

/// <summary>An application user: an employee with a role. Not part of the composable model.</summary>
public sealed record AppUser(int Id, string Login, string DisplayName, string Role, int EmployeeId);
