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

        (int Id, string Name, string City, string Industry, int Owner)[] customers =
        [
            (1, "Hurtownia Bałtyk", "Gdańsk", "handel", 7),
            (2, "Mazowieckie Młyny", "Warszawa", "spożywcza", 7),
            (3, "Tatra Logistics", "Kraków", "logistyka", 8),
            (4, "Odra Energia", "Wrocław", "energetyka", 8),
            (5, "Warta Software", "Poznań", "IT", 6),
            (6, "Wisła Meble", "Toruń", "produkcja", 7),
        ];
        foreach (var c in customers)
            d.Customers.Add(new Customer { Id = c.Id, Name = c.Name, City = c.City, Industry = c.Industry, OwnerId = c.Owner, Owner = E(c.Owner) });

        (string Title, int Customer, string Stage, decimal Value, int Close)[] deals =
        [
            ("Dostawa regałów", 1, DealStages.Proposal, 48_000m, 20),
            ("Abonament serwisowy", 2, DealStages.Negotiation, 120_000m, 10),
            ("Flota GPS", 3, DealStages.Lead, 35_000m, 45),
            ("Audyt energetyczny", 4, DealStages.Won, 62_000m, -5),
            ("Licencje roczne", 5, DealStages.Negotiation, 90_000m, 15),
            ("Wyposażenie biura", 6, DealStages.Lost, 18_000m, -12),
            ("Rozbudowa magazynu", 3, DealStages.Proposal, 210_000m, 60),
            ("Szkolenia", 1, DealStages.Lead, 12_000m, 30),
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
    public List<Deal> Deals { get; } = [];
    public List<Contract> Contracts { get; } = [];
    public List<Payslip> Payslips { get; } = [];
}
