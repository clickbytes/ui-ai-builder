using Alive.Core.Access;

namespace Alive.Core.Tiles;

/// <summary>The application's action catalog: what tiles may run, looked up by name.</summary>
public interface IActionCatalog
{
    IReadOnlyList<IActionDefinition> All { get; }
    IActionDefinition? Find(string name);

    /// <summary>The actions the role may run at all (its ACL grant is not None).</summary>
    IReadOnlyList<IActionDefinition> For(UserContext ctx, AccessPolicy acl);
}

public sealed class ActionCatalog : IActionCatalog
{
    private readonly Dictionary<string, IActionDefinition> _byName;

    public ActionCatalog(IEnumerable<IActionDefinition> actions)
    {
        All = actions.ToList();
        _byName = new Dictionary<string, IActionDefinition>(StringComparer.Ordinal);
        foreach (var action in All)
            _byName.Add(action.Name, action);
    }

    public IReadOnlyList<IActionDefinition> All { get; }

    public IActionDefinition? Find(string name) => _byName.GetValueOrDefault(name);

    public IReadOnlyList<IActionDefinition> For(UserContext ctx, AccessPolicy acl) =>
        All.Where(a => acl.ActionScope(ctx.Role, a.Name) != RowScope.None).ToList();
}
