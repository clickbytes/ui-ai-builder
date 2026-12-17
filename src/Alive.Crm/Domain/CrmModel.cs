using Alive.Core.Metadata;
using Alive.Core.Text;

namespace Alive.Crm.Domain;

/// <summary>The micro-CRM's data model as the framework sees it: what can be composed into views.</summary>
public static class CrmModel
{
    /// <summary>
    /// English versions of every Polish label, description, relation, enum value, sensitivity note and role
    /// label of the model (keyed by the Polish text). Declared before <see cref="Schema"/>, which reads it.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Entities
        ["Działy"] = "Departments",
        ["Pracownicy"] = "Employees",
        ["Nieobecności"] = "Absences",
        ["Klienci"] = "Customers",
        ["Kontakty"] = "Contacts",
        ["Adresy"] = "Addresses",
        ["Szanse sprzedaży"] = "Deals",
        ["Umowy"] = "Contracts",
        ["Wypłaty"] = "Payslips",
        ["Saldo urlopu"] = "Leave balance",

        // Entity descriptions
        ["Działy firmy."] = "Company departments.",
        ["Pracownicy: dział, stanowisko, e-mail, data zatrudnienia."] = "Employees: department, position, e-mail, hire date.",
        ["Urlopy i inne nieobecności z okresem od–do i statusem wniosku."] = "Leave and other absences with a from–to period and request status.",
        ["Klienci firmy z opiekunem handlowym."] = "Company customers with their sales owner.",
        ["Osoby kontaktowe klientów: imię i nazwisko, e-mail, telefony, rola i kontakt główny."] =
            "Customer contacts: full name, e-mail, phones, role and primary contact.",
        ["Adresy klientów i kontaktów: korespondencyjny, do faktur i dostawy."] =
            "Customer and contact addresses: correspondence, billing and delivery.",
        ["Szanse sprzedaży: etap, wartość, planowane zamknięcie."] = "Sales deals: stage, value, planned close.",
        ["Umowy pracowników i wynagrodzenie brutto."] = "Employee contracts and gross pay.",
        ["Lista płac: miesiąc, brutto, netto."] = "Payroll list: month, gross, net.",
        ["Saldo urlopu wypoczynkowego pracowników w bieżącym roku: należne, wykorzystane, zaplanowane i pozostałe dni."] =
            "Annual leave balance of employees in the current year: entitled, used, planned and remaining days.",

        // Fields
        ["ID"] = "ID",
        ["Dział"] = "Department",
        ["Imię i nazwisko"] = "Full name",
        ["Stanowisko"] = "Position",
        ["E-mail"] = "E-mail",
        ["Zatrudniony od"] = "Hired on",
        ["Typ"] = "Type",
        ["Od"] = "From",
        ["Do"] = "To",
        ["Dni"] = "Days",
        ["Status"] = "Status",
        ["Klient"] = "Customer",
        ["Miasto"] = "City",
        ["Branża"] = "Industry",
        ["NIP"] = "Tax ID",
        ["Telefon"] = "Phone",
        ["Telefon komórkowy"] = "Mobile phone",
        ["Rola"] = "Role",
        ["Kontakt główny"] = "Primary contact",
        ["Ulica"] = "Street",
        ["Kod pocztowy"] = "Postal code",
        ["Kraj"] = "Country",
        ["Szansa"] = "Deal",
        ["Etap"] = "Stage",
        ["Wartość"] = "Value",
        ["Planowane zamknięcie"] = "Planned close",
        ["Rodzaj"] = "Kind",
        ["Brutto"] = "Gross",
        ["Netto"] = "Net",
        ["Miesiąc"] = "Month",
        ["Rok"] = "Year",
        ["Należne dni"] = "Entitled days",
        ["Wykorzystane dni"] = "Used days",
        ["Zaplanowane dni"] = "Planned days",
        ["Pozostało dni"] = "Remaining days",

        // Relations
        ["Pracownik"] = "Employee",
        ["Opiekun"] = "Owner",
        ["Handlowiec"] = "Sales rep",

        // Enum values
        ["wypoczynkowy"] = "annual leave",
        ["macierzyński"] = "maternity leave",
        ["rodzicielski"] = "parental leave",
        ["chorobowy"] = "sick leave",
        ["bezpłatny"] = "unpaid leave",
        ["okolicznościowy"] = "special occasion leave",
        ["nieobecność"] = "absence",
        ["wniosek"] = "request",
        ["zatwierdzony"] = "approved",
        ["odrzucony"] = "rejected",
        ["kontakt"] = "lead",
        ["oferta"] = "proposal",
        ["negocjacje"] = "negotiation",
        ["wygrana"] = "won",
        ["przegrana"] = "lost",
        ["umowa o pracę"] = "employment contract",
        ["zlecenie"] = "mandate contract",
        ["B2B"] = "B2B",
        ["firma"] = "company",
        ["osoba prywatna"] = "private person",
        ["decydent"] = "decision maker",
        ["użytkownik"] = "user",
        ["rozliczenia"] = "billing",
        ["korespondencyjny"] = "correspondence",
        ["do faktur"] = "billing",
        ["dostawy"] = "delivery",
        ["alternatywny"] = "alternative",

        // Sensitivity notes (shown in refusals and the catalog)
        ["zdrowie/rodzicielstwo, widoczne tylko dla kadr i samego zainteresowanego"] =
            "health/parenthood, visible only to HR and the person concerned",
        ["płace"] = "pay",
        ["dane osobowe: telefon prywatny"] = "personal data: private phone",

        // Role labels (acl.json)
        ["Administrator"] = "Administrator",
        ["Kadry"] = "HR",
        ["Kierownik"] = "Manager",
        ["Pracownik"] = "Employee",

        // Built-in screens, demo data and starter items (the stored text stays Polish).
        ["Przypomnij o urlopie"] = "Leave reminder",
        ["Przypomnij opiekunom"] = "Remind the owners",
        ["Okres"] = "Period",
        ["Firma"] = "Company",
        ["Kto jest dziś nieobecny"] = "Who is off today",
        ["Wnioski urlopowe"] = "Leave requests",
        ["Moje sprawy"] = "My stuff",
        ["Moje nieobecności"] = "My absences",
        ["Moje wypłaty"] = "My payslips",
        ["Sprzedaż"] = "Sales",
        ["Lejek: szanse według etapu"] = "Pipeline: deals by stage",
        ["Kadry i płace"] = "HR & payroll",
        ["Lista płac"] = "Payroll",
        ["Nieobecności w tym miesiącu według typu"] = "Absences this month by type",
        ["Barbara (prezes, admin)"] = "Barbara (CEO, admin)",
        ["Anna (kadry)"] = "Anna (HR)",
        ["Piotr (kierownik IT)"] = "Piotr (IT manager)",
        ["Jan (kierownik sprzedaży)"] = "Jan (sales manager)",
        ["Ewa (handlowiec)"] = "Ewa (sales rep)",
        ["Michał (handlowiec)"] = "Michał (sales rep)",
        ["Marta (programistka)"] = "Marta (developer)",
        ["Zarząd"] = "Management",
        ["Specjalistka ds. kadr"] = "HR specialist",
        ["Kierownik IT"] = "IT manager",
        ["Programistka"] = "Developer",
        ["Testerka"] = "Tester",
        ["Kierownik sprzedaży"] = "Sales manager",
        ["Prezes zarządu"] = "CEO",
        ["handel"] = "trade",
        ["spożywcza"] = "food",
        ["logistyka"] = "logistics",
        ["energetyka"] = "energy",
        ["produkcja"] = "manufacturing",
        ["Polska"] = "Poland",
        ["Dostawa regałów"] = "Shelving delivery",
        ["Abonament serwisowy"] = "Service subscription",
        ["Flota GPS"] = "GPS fleet",
        ["Audyt energetyczny"] = "Energy audit",
        ["Licencje roczne"] = "Annual licences",
        ["Wyposażenie biura"] = "Office equipment",
        ["Rozbudowa magazynu"] = "Warehouse expansion",
        ["Szkolenia"] = "Training",
        ["Serwis drukarek"] = "Printer service",
        ["Dostawa lamp"] = "Lamp delivery",
        ["Modernizacja sklepu"] = "Shop refit",
        ["Wdrożenie telemetrii"] = "Telemetry rollout",
        ["Przegląd floty"] = "Fleet review",
        ["Umowa ramowa"] = "Framework agreement",
        ["Pilotaż GPS"] = "GPS pilot",
        ["Dostawa kontenerów"] = "Container delivery",
        ["Urlop do wykorzystania"] = "Leave to use",
        ["Dzień dobry {{employee.fullName}},\nzostało Ci {{remainingDays}} dni urlopu. Zaplanuj je proszę."] = "Hello {{employee.fullName}},\nyou have {{remainingDays}} days of leave left. Please plan them.",
        ["Wnioski na dłużej niż 3 dni"] = "Requests longer than 3 days",
        ["Zmiana adresu klienta"] = "Customer address change",
        [" – nowy adres: "] = " – new address: ",
        ["Niewykorzystany urlop"] = "Unused leave",
        ["Wnioski do rozpatrzenia"] = "Requests to decide",
        ["Kto dziś nieobecny w moim zespole"] = "Who is off today in my team",
        ["Wnioski mojego zespołu"] = "My team's requests",
        ["Niewykorzystany urlop w zespole"] = "Unused leave in my team",
        ["Szanse zamykane do końca miesiąca"] = "Deals closing by month end",
        ["Szansa zamykana w tym miesiącu"] = "Deal closing this month",
        ["Dzień dobry {{owner.fullName}},\nszansa „{{title}}” ma planowane zamknięcie {{expectedClose}}. Jak wygląda sprawa?"] = "Hello {{owner.fullName}},\nthe deal \"{{title}}\" is planned to close on {{expectedClose}}. How is it going?",
        ["Zaległe szanse"] = "Overdue deals",
        ["Zaległa szansa"] = "Overdue deal",
        ["Dzień dobry {{owner.fullName}},\nszansa „{{title}}” miała zamknięcie {{expectedClose}}. Co dalej?"] = "Hello {{owner.fullName}},\nthe deal \"{{title}}\" was due to close on {{expectedClose}}. What next?",
        ["Moje szanse do zamknięcia"] = "My deals to close",
        ["Zamknięcie szansy: {{title}}"] = "Closing the deal: {{title}}",
        ["Zadzwoń do klienta {{customer.name}} w sprawie „{{title}}”."] = "Call {{customer.name}} about \"{{title}}\".",
        ["Mój lejek"] = "My pipeline",
        ["Dni urlopu do wykorzystania"] = "Leave days left",
        ["Lejek całej firmy"] = "Company pipeline",
        ["Niewykorzystany urlop w firmie"] = "Unused leave in the company",
    };

    private static FieldMeta F(string name, string label, FieldType type, string property,
        EnumValue[]? values = null, string? sensitivity = null, string? mask = null, bool translated = false,
        string? lookup = null, string? compute = null, bool @internal = false) =>
        new(name, label, type, property, values, sensitivity, mask, translated, lookup, compute, @internal);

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

    private static readonly EnumValue[] CustomerKindValues =
    [
        new(CustomerKinds.Company, "firma"),
        new(CustomerKinds.Person, "osoba prywatna"),
    ];

    private static readonly EnumValue[] ContactRoleValues =
    [
        new(ContactRoles.DecisionMaker, "decydent"),
        new(ContactRoles.User, "użytkownik"),
        new(ContactRoles.Billing, "rozliczenia"),
    ];

    private static readonly EnumValue[] AddressKindValues =
    [
        new(AddressKinds.Correspondence, "korespondencyjny"),
        new(AddressKinds.Billing, "do faktur"),
        new(AddressKinds.Delivery, "dostawy"),
        new(AddressKinds.Alternative, "alternatywny"),
    ];

    // Days of a from-to period, both ends included (from..to+1): the quick-create form computes an absence's days with it.
    private const string DaysOfPeriod =
        """{"op":"coalesce","args":[{"op":"daysBetween","args":[{"ref":"root.from"},{"op":"addDays","args":[{"ref":"root.to"},{"lit":1}]}]},{"lit":0}]}""";

    public static DataSchema Schema { get; } = new(
    [
        new EntityMeta
        {
            Name = "departments", Label = "Działy", Description = "Działy firmy.",
            ClrType = typeof(Department),
            Fields = [F("id", "ID", FieldType.Number, "Id"), F("name", "Dział", FieldType.Text, "Name", translated: true)],
            Display = "name",
            DepartmentPath = "Id",
        },
        new EntityMeta
        {
            Name = "employees", Label = "Pracownicy", Description = "Pracownicy: dział, stanowisko, e-mail, data zatrudnienia.",
            ClrType = typeof(Employee),
            Display = "fullName",
            Detail = "position",
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("fullName", "Imię i nazwisko", FieldType.Text, "FullName"),
                F("position", "Stanowisko", FieldType.Text, "Position", translated: true),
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
                F("days", "Dni", FieldType.Number, "Days", compute: DaysOfPeriod),
                F("status", "Status", FieldType.Enum, "Status", AbsenceStatusValues, @internal: true),
                F("employeeId", "Pracownik", FieldType.Number, "EmployeeId", lookup: "employees"),
            ],
            Display = "type",
            Detail = "employee.fullName",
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
                F("industry", "Branża", FieldType.Text, "Industry", translated: true),
                F("kind", "Rodzaj", FieldType.Enum, "Kind", CustomerKindValues),
                F("taxId", "NIP", FieldType.Text, "TaxId"),
            ],
            Display = "name",
            Detail = "city",
            Relations = [new("owner", "Opiekun", "employees", "Owner")],
            Children =
            [
                new("contacts", "Kontakty", "contacts", "CustomerId"),
                new("addresses", "Adresy", "addresses", "CustomerId"),
            ],
            OwnerPath = "OwnerId",
            DepartmentPath = "Owner.DepartmentId",
            VersionProperty = "Version",
        },
        new EntityMeta
        {
            Name = "contacts", Label = "Kontakty",
            Description = "Osoby kontaktowe klientów: imię i nazwisko, e-mail, telefony, rola i kontakt główny.",
            ClrType = typeof(Contact),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("fullName", "Imię i nazwisko", FieldType.Text, "FullName"),
                F("email", "E-mail", FieldType.Text, "Email"),
                F("phone", "Telefon", FieldType.Text, "Phone"),
                F("mobilePhone", "Telefon komórkowy", FieldType.Text, "MobilePhone",
                    sensitivity: "dane osobowe: telefon prywatny", mask: "•••"),
                F("role", "Rola", FieldType.Enum, "Role", ContactRoleValues),
                F("isPrimary", "Kontakt główny", FieldType.Bool, "IsPrimary"),
                F("customerId", "Klient", FieldType.Number, "CustomerId", lookup: "customers"),
            ],
            Display = "fullName",
            Detail = "customer.name",
            Relations = [new("customer", "Klient", "customers", "Customer")],
            Children = [new("addresses", "Adresy", "addresses", "ContactId")],
            OwnerPath = "Customer.OwnerId",
            DepartmentPath = "Customer.Owner.DepartmentId",
            VersionProperty = "Version",
        },
        new EntityMeta
        {
            Name = "addresses", Label = "Adresy",
            Description = "Adresy klientów i kontaktów: korespondencyjny, do faktur i dostawy.",
            ClrType = typeof(Address),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("kind", "Rodzaj", FieldType.Enum, "Kind", AddressKindValues),
                F("street", "Ulica", FieldType.Text, "Street"),
                F("postalCode", "Kod pocztowy", FieldType.Text, "PostalCode"),
                F("city", "Miasto", FieldType.Text, "City"),
                F("country", "Kraj", FieldType.Text, "Country", translated: true),
                F("customerId", "Klient", FieldType.Number, "CustomerId", lookup: "customers"),
            ],
            Display = "street",
            Detail = "customer.name",
            Relations = [new("customer", "Klient", "customers", "Customer")],
            OwnerPath = "Customer.OwnerId",
            DepartmentPath = "Customer.Owner.DepartmentId",
            VersionProperty = "Version",
        },
        new EntityMeta
        {
            Name = "deals", Label = "Szanse sprzedaży", Description = "Szanse sprzedaży: etap, wartość, planowane zamknięcie.",
            ClrType = typeof(Deal),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("title", "Szansa", FieldType.Text, "Title", translated: true),
                F("stage", "Etap", FieldType.Enum, "Stage", StageValues),
                F("value", "Wartość", FieldType.Number, "Value"),
                F("expectedClose", "Planowane zamknięcie", FieldType.Date, "ExpectedClose"),
                F("customerId", "Klient", FieldType.Number, "CustomerId", lookup: "customers"),
            ],
            Display = "title",
            Detail = "customer.name",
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
            Display = "kind",
            Detail = "employee.fullName",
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
            Display = "month",
            Detail = "employee.fullName",
            Relations = [new("employee", "Pracownik", "employees", "Employee")],
            OwnerPath = "EmployeeId",
            DepartmentPath = "Employee.DepartmentId",
        },
        new EntityMeta
        {
            Name = "leaveBalances", Label = "Saldo urlopu",
            Description = "Saldo urlopu wypoczynkowego pracowników w bieżącym roku: należne, wykorzystane, zaplanowane i pozostałe dni.",
            ClrType = typeof(LeaveBalance),
            Fields =
            [
                F("id", "ID", FieldType.Number, "Id"),
                F("year", "Rok", FieldType.Number, "Year"),
                F("entitledDays", "Należne dni", FieldType.Number, "EntitledDays"),
                F("usedDays", "Wykorzystane dni", FieldType.Number, "UsedDays"),
                F("plannedDays", "Zaplanowane dni", FieldType.Number, "PlannedDays"),
                F("remainingDays", "Pozostało dni", FieldType.Number, "RemainingDays"),
            ],
            Display = "year",
            Detail = "employee.fullName",
            Relations = [new("employee", "Pracownik", "employees", "Employee")],
            OwnerPath = "EmployeeId",
            DepartmentPath = "Employee.DepartmentId",
        },
    ], new Localizer(English));
}
