using System.Collections;
using Alive.Core.Data;
using Alive.Crm.Domain;

namespace Alive.Crm.Data;

/// <summary>
/// The stand-in "DbContext": seeded lists behind <see cref="IDataSource"/>. Each read returns a
/// snapshot, so queries never see a list change under them. Replace with an EF Core context
/// later; the engine's expression trees stay the same.
/// </summary>
public sealed class InMemoryCrmContext : IDataSource
{
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.SupportsRecursion);
    private readonly Dictionary<Type, IList> _sets;

    public InMemoryCrmContext(CrmData data)
    {
        Data = data;
        _sets = new()
        {
            [typeof(Department)] = data.Departments,
            [typeof(Employee)] = data.Employees,
            [typeof(Absence)] = data.Absences,
            [typeof(Customer)] = data.Customers,
            [typeof(Contact)] = data.Contacts,
            [typeof(Address)] = data.Addresses,
            [typeof(Deal)] = data.Deals,
            [typeof(Contract)] = data.Contracts,
            [typeof(Payslip)] = data.Payslips,
            [typeof(LeaveBalance)] = data.LeaveBalances,
        };
    }

    /// <summary>A fresh context over freshly seeded data (one per test, one per app run).</summary>
    public static InMemoryCrmContext Seeded(DateOnly today) => new(CrmSeed.Create(today));

    internal CrmData Data { get; }

    public IQueryable Set(Type clrType)
    {
        var list = List(clrType);
        _lock.EnterReadLock();
        try
        {
            var snapshot = Array.CreateInstance(clrType, list.Count);
            list.CopyTo(snapshot, 0);
            return snapshot.AsQueryable();
        }
        finally { _lock.ExitReadLock(); }
    }

    public object? Find(Type clrType, int id)
    {
        var key = clrType.GetProperty("Id")!;
        _lock.EnterReadLock();
        try { return List(clrType).Cast<object>().FirstOrDefault(r => (int)key.GetValue(r)! == id); }
        finally { _lock.ExitReadLock(); }
    }

    public void Add(object row)
    {
        var type = row.GetType();
        var key = type.GetProperty("Id")!;
        _lock.EnterWriteLock();
        try
        {
            var list = List(type);
            var next = list.Count == 0 ? 1 : list.Cast<object>().Max(r => (int)key.GetValue(r)!) + 1;
            key.SetValue(row, next);
            list.Add(row);
        }
        finally { _lock.ExitWriteLock(); }
    }

    public void Remove(object row)
    {
        _lock.EnterWriteLock();
        try { List(row.GetType()).Remove(row); }
        finally { _lock.ExitWriteLock(); }
    }

    public void Transaction(Action body)
    {
        _lock.EnterWriteLock();
        try { body(); }
        finally { _lock.ExitWriteLock(); }
    }

    public void Update(Action mutation)
    {
        _lock.EnterWriteLock();
        try { mutation(); }
        finally { _lock.ExitWriteLock(); }
    }

    public Employee Employee(int id) => (Employee)(Find(typeof(Employee), id) ?? throw new NotFoundException($"employee #{id}"));
    public Customer Customer(int id) => (Customer)(Find(typeof(Customer), id) ?? throw new NotFoundException($"customer #{id}"));

    private IList List(Type t) => _sets.TryGetValue(t, out var l) ? l : throw new InvalidOperationException($"no set for {t.Name}");
}
