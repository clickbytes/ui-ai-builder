using Alive.Crm.Domain;

namespace Alive.Crm.Data;

/// <summary>Sample data, with dates relative to <c>today</c> so "today" and "this month" always return rows.</summary>
public static class CrmSeed
{
    public static readonly AppUser[] Users =
    [
        new(1, "barbara", "Barbara (prezes, admin)", "admin", 9),
        new(2, "anna", "Anna (kadry)", "hr", 1),
        new(3, "piotr", "Piotr (kierownik IT)", "manager", 2),
        new(4, "jan", "Jan (kierownik sprzedaży)", "manager", 6),
        new(5, "ewa", "Ewa (handlowiec)", "sales", 7),
        new(6, "michal", "Michał (handlowiec)", "sales", 8),
        new(7, "marta", "Marta (programistka)", "employee", 3),
    ];

    public static CrmData Create(DateOnly today)
    {
        var d = new CrmData();
        var departments = new[] { (1, "IT"), (2, "Sprzedaż"), (3, "Kadry"), (4, "Zarząd") };
        foreach (var (id, name) in departments) d.Departments.Add(new Department { Id = id, Name = name });

        (int Id, string Name, int Dept, string Position, string Hired)[] people =
        [
            (1, "Anna Kowalska", 3, "Specjalistka ds. kadr", "2019-03-01"),
            (2, "Piotr Nowak", 1, "Kierownik IT", "2018-06-15"),
            (3, "Marta Wiśniewska", 1, "Programistka", "2021-01-10"),
            (4, "Tomasz Wójcik", 1, "Administrator", "2020-09-01"),
            (5, "Katarzyna Lewandowska", 1, "Testerka", "2022-04-04"),
            (6, "Jan Zieliński", 2, "Kierownik sprzedaży", "2017-02-01"),
            (7, "Ewa Szymańska", 2, "Handlowiec", "2021-11-02"),
            (8, "Michał Dąbrowski", 2, "Handlowiec", "2023-05-15"),
            (9, "Barbara Kamińska", 4, "Prezes zarządu", "2015-01-01"),
        ];
        foreach (var p in people)
            d.Employees.Add(new Employee
            {
                Id = p.Id, FullName = p.Name, DepartmentId = p.Dept, Department = d.Departments.Single(x => x.Id == p.Dept),
                Position = p.Position, Email = Mail(p.Name), HiredOn = DateOnly.Parse(p.Hired),
            });
        Employee E(int id) => d.Employees.Single(e => e.Id == id);

        (int Emp, string Type, int From, int To, string Status)[] absences =
        [
            (3, AbsenceTypes.Maternity, -40, 100, AbsenceStatuses.Approved),
            (4, AbsenceTypes.Annual, -2, 5, AbsenceStatuses.Approved),
            (5, AbsenceTypes.Sick, -1, 3, AbsenceStatuses.Approved),
            (7, AbsenceTypes.Annual, 0, 9, AbsenceStatuses.Approved),
            (8, AbsenceTypes.Occasional, 20, 21, AbsenceStatuses.Requested),
            (5, AbsenceTypes.Annual, 20, 24, AbsenceStatuses.Requested),
            (2, AbsenceTypes.Annual, -60, -50, AbsenceStatuses.Approved),
            (6, AbsenceTypes.Parental, -5, 30, AbsenceStatuses.Approved),
        ];
        var aid = 1;
        foreach (var a in absences)
            d.Absences.Add(new Absence
            {
                Id = aid++, EmployeeId = a.Emp, Employee = E(a.Emp), Type = a.Type,
                From = today.AddDays(a.From), To = today.AddDays(a.To), Days = a.To - a.From + 1, Status = a.Status,
            });

        // Companies 1, 3, 4, 5 (with NIP) and two private persons, 2 and 6 (no NIP).
        (int Id, string Name, string City, string Industry, int Owner, string Kind, string TaxId)[] customers =
        [
            (1, "Hurtownia Bałtyk", "Gdańsk", "handel", 7, CustomerKinds.Company, "0000011179"),
            (2, "Zofia Krawczyk", "Warszawa", "spożywcza", 7, CustomerKinds.Person, ""),
            (3, "Tatra Logistics", "Kraków", "logistyka", 8, CustomerKinds.Company, "0000022349"),
            (4, "Odra Energia", "Wrocław", "energetyka", 8, CustomerKinds.Company, "0000033519"),
            (5, "Warta Software", "Poznań", "IT", 6, CustomerKinds.Company, "0000044687"),
            (6, "Wiesław Sikora", "Toruń", "produkcja", 7, CustomerKinds.Person, ""),
        ];
        foreach (var c in customers)
            d.Customers.Add(new Customer
            {
                Id = c.Id, Name = c.Name, City = c.City, Industry = c.Industry, Kind = c.Kind, TaxId = c.TaxId,
                OwnerId = c.Owner, Owner = E(c.Owner), Version = 1,
            });

        // Two to three contacts per customer, exactly one primary (the first decision maker). The e-mail of
        // Marek Zieliński (an external accountant) is deliberately the same at customers 1 and 3, whose owners are
        // Ewa (7) and Michał (8): the duplicate check must warn about it.
        const string DecisionMaker = ContactRoles.DecisionMaker, User = ContactRoles.User, Billing = ContactRoles.Billing;
        (int Customer, string FullName, string Email, string Role, bool Primary, string Phone, string Mobile)[] contacts =
        [
            (1, "Adam Nowicki", "adam.nowicki@baltyk.example", DecisionMaker, true, "+48 601 234 567", "601234568"),
            (1, "Marek Zieliński", "marek.zielinski@zielinski-ksiegowosc.example", Billing, false, "602-345-678", "603 456 789"),
            (2, "Zofia Krawczyk", "zofia.krawczyk@krawczyk.example", DecisionMaker, true, "+48 604 567 890", "604567891"),
            (2, "Grzegorz Krawczyk", "grzegorz.krawczyk@krawczyk.example", User, false, "605 678 901", "+48 605 678 902"),
            (3, "Ryszard Kubiak", "ryszard.kubiak@tatra-logistics.example", DecisionMaker, true, "+48 606 789 012", "0048 606 789 013"),
            (3, "Magdalena Wróbel", "magdalena.wrobel@tatra-logistics.example", User, false, "607 890 123", "+48 607 890 124"),
            (3, "Marek Zieliński", "marek.zielinski@zielinski-ksiegowosc.example", Billing, false, "608 901 234", "+48 608 901 235"),
            (4, "Halina Dudek", "halina.dudek@odra-energia.example", DecisionMaker, true, "+48 609 012 345", "609012346"),
            (4, "Bartosz Kaczmarek", "bartosz.kaczmarek@odra-energia.example", User, false, "610-111-222", "+48 611 222 333"),
            (5, "Krzysztof Jankowski", "krzysztof.jankowski@warta-software.example", DecisionMaker, true, "+48 612 333 444", "612 333 445"),
            (5, "Natalia Adamska", "natalia.adamska@warta-software.example", User, false, "613444555", "+48 613 444 556"),
            (5, "Dariusz Maciejewski", "dariusz.maciejewski@warta-software.example", Billing, false, "614-555-666", "+48614555667"),
            (6, "Wiesław Sikora", "wieslaw.sikora@sikora.example", DecisionMaker, true, "+48 615 666 777", "+48 615 666 778"),
            (6, "Aleksandra Sikora", "aleksandra.sikora@sikora.example", User, false, "616777888", "616 777 889"),
        ];
        var contactId = 1;
        foreach (var c in contacts)
        {
            var customer = d.Customers.Single(x => x.Id == c.Customer);
            d.Contacts.Add(new Contact
            {
                Id = contactId++, CustomerId = customer.Id, Customer = customer, FullName = c.FullName, Email = c.Email,
                Phone = c.Phone, MobilePhone = c.Mobile, Role = c.Role, IsPrimary = c.Primary, Version = 1,
            });
        }

        // A correspondence address for every customer, billing for companies 1, 3 and 4 (company 5 uses its
        // correspondence address for billing), delivery for 3 (to a contact's warehouse) and 5. City matches the customer.
        (int Customer, string Kind, string Street, string PostalCode, string City, string? ContactName)[] addresses =
        [
            (1, AddressKinds.Correspondence, "ul. Hallera 18", "80-831", "Gdańsk", null),
            (1, AddressKinds.Billing, "ul. Długa 5", "80-001", "Gdańsk", null),
            (2, AddressKinds.Correspondence, "ul. Marszałkowska 12/4", "00-950", "Warszawa", null),
            (3, AddressKinds.Correspondence, "ul. Józefa Dietla 60", "31-042", "Kraków", null),
            (3, AddressKinds.Billing, "ul. Basztowa 14", "30-001", "Kraków", null),
            (3, AddressKinds.Delivery, "ul. Magazynowa 7", "30-001", "Kraków", "Magdalena Wróbel"),
            (4, AddressKinds.Correspondence, "ul. Świdnicka 9", "50-001", "Wrocław", null),
            (4, AddressKinds.Billing, "ul. Gajowicka 22", "53-611", "Wrocław", null),
            (5, AddressKinds.Correspondence, "ul. Półwiejska 3", "60-001", "Poznań", null),
            (5, AddressKinds.Delivery, "ul. Składowa 8", "61-131", "Poznań", null),
            (6, AddressKinds.Correspondence, "ul. Szeroka 31", "87-100", "Toruń", null),
        ];
        var addressId = 1;
        foreach (var a in addresses)
        {
            var customer = d.Customers.Single(x => x.Id == a.Customer);
            var contact = a.ContactName is null
                ? null
                : d.Contacts.Single(x => x.CustomerId == customer.Id && x.FullName == a.ContactName);
            d.Addresses.Add(new Address
            {
                Id = addressId++, CustomerId = customer.Id, Customer = customer, ContactId = contact?.Id, Kind = a.Kind,
                Street = a.Street, PostalCode = a.PostalCode, City = a.City, Country = "Polska", Version = 1,
            });
        }

        // Close offsets are days from today. Owners follow the customer: 1, 2, 6 are Ewa's, 3, 4 Michał's, 5 Jan's.
        // Deals 1 (Ewa) and 3 (Michał) keep their owners; Negotiation is reserved for 2 and 5.
        (string Title, int Customer, string Stage, decimal Value, int Close)[] deals =
        [
            ("Dostawa regałów", 1, DealStages.Proposal, 48_000m, 4),
            ("Abonament serwisowy", 2, DealStages.Negotiation, 120_000m, 2),
            ("Flota GPS", 3, DealStages.Lead, 35_000m, 45),
            ("Audyt energetyczny", 4, DealStages.Won, 62_000m, -5),
            ("Licencje roczne", 5, DealStages.Negotiation, 90_000m, 15),
            ("Wyposażenie biura", 6, DealStages.Lost, 18_000m, -12),
            ("Rozbudowa magazynu", 3, DealStages.Proposal, 210_000m, 60),
            ("Szkolenia", 1, DealStages.Lead, 12_000m, 6),
            // Ewa: closing this week, and two overdue (still open, close date passed).
            ("Serwis drukarek", 1, DealStages.Proposal, 9_000m, 7),
            ("Dostawa lamp", 2, DealStages.Proposal, 25_000m, -3),
            ("Modernizacja sklepu", 6, DealStages.Lead, 15_000m, -9),
            // Michał: closing this week, and two overdue.
            ("Wdrożenie telemetrii", 4, DealStages.Proposal, 40_000m, 3),
            ("Przegląd floty", 3, DealStages.Lead, 22_000m, 5),
            ("Umowa ramowa", 4, DealStages.Proposal, 75_000m, 6),
            ("Pilotaż GPS", 3, DealStages.Lead, 8_000m, -2),
            ("Dostawa kontenerów", 4, DealStages.Lead, 30_000m, -14),
        ];
        var did = 1;
        foreach (var x in deals)
        {
            var customer = d.Customers.Single(c => c.Id == x.Customer);
            d.Deals.Add(new Deal
            {
                Id = did++, Title = x.Title, CustomerId = customer.Id, Customer = customer, Stage = x.Stage, Value = x.Value,
                ExpectedClose = today.AddDays(x.Close), OwnerId = customer.OwnerId, Owner = customer.Owner,
            });
        }

        // One row per employee for the current year. Remaining = entitled - used - planned.
        // Above 10 days left: Anna (14), Tomasz (12), Ewa (18), Michał (21), Barbara (11). Katarzyna sits exactly on 10.
        (int Emp, int Entitled, int Used, int Planned)[] leave =
        [
            (1, 26, 8, 4), (2, 26, 15, 2), (3, 26, 17, 2), (4, 26, 9, 5), (5, 26, 14, 2),
            (6, 26, 19, 2), (7, 26, 4, 4), (8, 26, 1, 4), (9, 26, 10, 5),
        ];
        var lbid = 1;
        foreach (var l in leave)
            d.LeaveBalances.Add(new LeaveBalance
            {
                Id = lbid++, EmployeeId = l.Emp, Employee = E(l.Emp), Year = today.Year,
                EntitledDays = l.Entitled, UsedDays = l.Used, PlannedDays = l.Planned, RemainingDays = l.Entitled - l.Used - l.Planned,
            });

        (int Emp, string Kind, decimal Gross)[] contracts =
        [
            (1, "employment", 9200), (2, "employment", 16500), (3, "employment", 13800), (4, "b2b", 15000),
            (5, "employment", 9800), (6, "employment", 14200), (7, "employment", 7600), (8, "mandate", 6200),
            (9, "employment", 28000),
        ];
        var cid = 1;
        var pid = 1;
        foreach (var c in contracts)
        {
            var e = E(c.Emp);
            d.Contracts.Add(new Contract { Id = cid++, EmployeeId = e.Id, Employee = e, Kind = c.Kind, From = e.HiredOn, GrossSalary = c.Gross });
            for (var m = 1; m <= 3; m++)
            {
                var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-m);
                d.Payslips.Add(new Payslip { Id = pid++, EmployeeId = e.Id, Employee = e, Month = month, Gross = c.Gross, Net = Math.Round(c.Gross * 0.71m, 2) });
            }
        }
        return d;
    }

    private static string Mail(string name)
    {
        var plain = name.ToLowerInvariant()
            .Replace('ą', 'a').Replace('ć', 'c').Replace('ę', 'e').Replace('ł', 'l').Replace('ń', 'n')
            .Replace('ó', 'o').Replace('ś', 's').Replace('ź', 'z').Replace('ż', 'z');
        return plain.Replace(' ', '.') + "@firma.example";
    }
}

/// <summary>The raw lists of the in-memory "database".</summary>
public sealed class CrmData
{
    public List<Department> Departments { get; } = [];
    public List<Employee> Employees { get; } = [];
    public List<Absence> Absences { get; } = [];
    public List<Customer> Customers { get; } = [];
    public List<Contact> Contacts { get; } = [];
    public List<Address> Addresses { get; } = [];
    public List<Deal> Deals { get; } = [];
    public List<Contract> Contracts { get; } = [];
    public List<Payslip> Payslips { get; } = [];
    public List<LeaveBalance> LeaveBalances { get; } = [];
}
