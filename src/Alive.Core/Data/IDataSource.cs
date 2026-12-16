namespace Alive.Core.Data;

/// <summary>
/// The adapter in front of the data: a DbContext-like set provider. The in-memory
/// implementation reads seeded lists; a later EF Core implementation can serve the same
/// expression trees from SQL without changes to the engine.
/// </summary>
public interface IDataSource
{
    /// <summary>A queryable snapshot of all rows of the CLR type. Never filtered: only
    /// <see cref="SecureDataSource"/> may hand rows to the rest of the framework.</summary>
    IQueryable Set(Type clrType);

    /// <summary>Finds a row by key, or null.</summary>
    object? Find(Type clrType, int id);

    /// <summary>Adds a new row and assigns its key.</summary>
    void Add(object row);

    /// <summary>Removes a row (the instance previously returned by this source).</summary>
    void Remove(object row);

    /// <summary>Runs <paramref name="body"/> under one write lock; Add, Remove and Update inside it do not deadlock.</summary>
    void Transaction(Action body);

    /// <summary>Runs a mutation of existing rows atomically with respect to readers.</summary>
    void Update(Action mutation);
}
