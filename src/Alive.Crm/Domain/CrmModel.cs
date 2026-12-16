using Alive.Core.Metadata;

namespace Alive.Crm.Domain;

/// <summary>The micro-CRM's data model as the framework sees it: what can be composed into views.</summary>
public static class CrmModel
{
    private static FieldMeta F(string name, string label, FieldType type, string property,
        EnumValue[]? values = null, string? sensitivity = null, string? mask = null) =>
        new(name, label, type, property, values, sensitivity, mask);

    private static readonly EnumValue[] AbsenceTypeValues =
    [
        new(AbsenceTypes.Annual, "wypoczynkowy"),
        new(AbsenceTypes.Maternity, "macierzyński"),
        new(AbsenceTypes.Parental, "rodzicielski"),
        new(AbsenceTypes.Sick, "chorobowy"),
        new(AbsenceTypes.Unpaid, "bezpłatny"),
        new(AbsenceTypes.Occasional, "okolicznościowy"),
        new(AbsenceTypes.Masked, "nieobecność"),
    ];

    private static readonly EnumValue[] AbsenceStatusValues =
    [
        new(AbsenceStatuses.Requested, "wniosek"),
        new(AbsenceStatuses.Approved, "zatwierdzony"),
        new(AbsenceStatuses.Rejected, "odrzucony"),
    ];

    private static readonly EnumValue[] StageValues =
    [
        new(DealStages.Lead, "kontakt"),
        new(DealStages.Proposal, "oferta"),
        new(DealStages.Negotiation, "negocjacje"),
        new(DealStages.Won, "wygrana"),
        new(DealStages.Lost, "przegrana"),
    ];

    public static DataSchema Schema { get; } = new(
    [
        new EntityMeta
        {
            Name = "departments", Label = "Działy", Description = "Działy firmy.",
            ClrType = typeof(Department),
            Fields = [F("id", "ID", FieldType.Number, "Id"), F("name", "Dział", FieldType.Text, "Name")],
            DepartmentPath = "Id",
        },
        new EntityMeta
        {
            Name = "employees", Label = "Pracownicy", Description = "Pracownicy: dział, stanowisko, e-mail, data zatrudnienia.",
            ClrType = typeof(Employee),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("fullName", "Imię i nazwisko", FieldType.Text, "FullName"),
                F("position", "Stanowisko", FieldType.Text, "Position"),
                F("email", "E-mail", FieldType.Text, "Email"),
                F("hiredOn", "Zatrudniony od", FieldType.Date, "HiredOn"),
            ],
            Relations = [new("department", "Dział", "departments", "Department")],
            OwnerPath = "Id",
            DepartmentPath = "DepartmentId",
        },
        new EntityMeta
        {
            Name = "absences", Label = "Nieobecności", Description = "Urlopy i inne nieobecności z okresem od–do i statusem wniosku.",
            ClrType = typeof(Absence),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("type", "Typ", FieldType.Enum, "Type", AbsenceTypeValues,
                    sensitivity: "zdrowie/rodzicielstwo, widoczne tylko dla kadr i samego zainteresowanego", mask: AbsenceTypes.Masked),
                F("from", "Od", FieldType.Date, "From"),
                F("to", "Do", FieldType.Date, "To"),
                F("days", "Dni", FieldType.Number, "Days"),
                F("status", "Status", FieldType.Enum, "Status", AbsenceStatusValues),
            ],
            Relations = [new("employee", "Pracownik", "employees", "Employee")],
            OwnerPath = "EmployeeId",
            DepartmentPath = "Employee.DepartmentId",
            Period = new("from", "to"),
        },
        new EntityMeta
        {
            Name = "customers", Label = "Klienci", Description = "Klienci firmy z opiekunem handlowym.",
            ClrType = typeof(Customer),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("name", "Klient", FieldType.Text, "Name"),
                F("city", "Miasto", FieldType.Text, "City"),
                F("industry", "Branża", FieldType.Text, "Industry"),
            ],
            Relations = [new("owner", "Opiekun", "employees", "Owner")],
            OwnerPath = "OwnerId",
            DepartmentPath = "Owner.DepartmentId",
        },
        new EntityMeta
        {
            Name = "deals", Label = "Szanse sprzedaży", Description = "Szanse sprzedaży: etap, wartość, planowane zamknięcie.",
            ClrType = typeof(Deal),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("title", "Szansa", FieldType.Text, "Title"),
                F("stage", "Etap", FieldType.Enum, "Stage", StageValues),
                F("value", "Wartość", FieldType.Number, "Value"),
                F("expectedClose", "Planowane zamknięcie", FieldType.Date, "ExpectedClose"),
            ],
            Relations =
            [
                new("customer", "Klient", "customers", "Customer"),
                new("owner", "Handlowiec", "employees", "Owner"),
            ],
            OwnerPath = "OwnerId",
            DepartmentPath = "Owner.DepartmentId",
        },
        new EntityMeta
        {
            Name = "contracts", Label = "Umowy", Description = "Umowy pracowników i wynagrodzenie brutto.",
            ClrType = typeof(Contract),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("kind", "Rodzaj", FieldType.Enum, "Kind", [new("employment", "umowa o pracę"), new("mandate", "zlecenie"), new("b2b", "B2B")]),
                F("from", "Od", FieldType.Date, "From"),
                F("to", "Do", FieldType.Date, "To"),
                F("grossSalary", "Brutto", FieldType.Number, "GrossSalary", sensitivity: "płace"),
            ],
            Relations = [new("employee", "Pracownik", "employees", "Employee")],
            OwnerPath = "EmployeeId",
            DepartmentPath = "Employee.DepartmentId",
            Period = new("from", "to"),
        },
        new EntityMeta
        {
            Name = "payslips", Label = "Wypłaty", Description = "Lista płac: miesiąc, brutto, netto.",
            ClrType = typeof(Payslip),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("month", "Miesiąc", FieldType.Date, "Month"),
                F("gross", "Brutto", FieldType.Number, "Gross", sensitivity: "płace"),
                F("net", "Netto", FieldType.Number, "Net", sensitivity: "płace"),
            ],
            Relations = [new("employee", "Pracownik", "employees", "Employee")],
            OwnerPath = "EmployeeId",
            DepartmentPath = "Employee.DepartmentId",
        },
    ]);
}
