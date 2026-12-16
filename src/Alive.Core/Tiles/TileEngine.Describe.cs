using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Metadata;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Core.Tiles;

/// <summary>Plain-language descriptions of a tile, built deterministically from its spec and the ACL (no model involved).</summary>
public sealed partial class TileEngine
{
    /// <summary>What the tile reads, what it may do and what it does not see, for this user.</summary>
    public TileManifest Manifest(TileSpec tile, UserContext ctx)
    {
        var reads = new List<string>();
        var cannotSee = new List<string>();
        foreach (var entity in ReadsOf(tile))
        {
            var scope = data.Acl.Scope(ctx.Role, entity.Name, Operation.Read);
            reads.Add($"{L(entity.Label, ctx)}: {ScopeWords(scope, ctx)}");
            if (scope == RowScope.None) continue;

            foreach (var field in entity.Fields)
            {
                var rule = data.Acl.Column(ctx.Role, entity.Name, field.Name);
                if (rule == ColumnRule.Visible) continue;
                var name = $"{L(entity.Label, ctx)}: {L(field.Label, ctx)}";
                var reason = field.Sensitivity is { } s
                    ? Localizer.Pick(ctx, $" (powód: {L(s, ctx)})", $" (reason: {L(s, ctx)})")
                    : "";
                cannotSee.Add(rule == ColumnRule.Masked
                    ? Localizer.Pick(ctx,
                        $"{name} — zamaskowane dla Twojej roli, poza Twoimi wierszami{reason}",
                        $"{name} — masked for your role, except your own rows{reason}")
                    : Localizer.Pick(ctx,
                        $"{name} — ukryte dla Twojej roli", $"{name} — hidden for your role"));
            }
        }

        var can = new List<string>();
        if (tile.Autonomy == 0)
        {
            can.Add(Localizer.Pick(ctx, "nic nie wykonuje, tylko pokazuje dane", "runs nothing, only shows data"));
        }
        else
        {
            foreach (var action in tile.Actions)
            {
                var definition = actions.Find(action.Action);
                var scope = definition is null ? RowScope.None : data.Acl.ActionScope(ctx.Role, definition.Name);
                can.Add(scope == RowScope.None
                    ? Localizer.Pick(ctx,
                        $"{action.LabelFor(ctx)}: niedostępne dla Twojej roli", $"{action.LabelFor(ctx)}: not available for your role")
                    : Localizer.Pick(ctx,
                        $"{action.LabelFor(ctx)}: {TargetWords(scope, ctx)}, po Twoim potwierdzeniu",
                        $"{action.LabelFor(ctx)}: {TargetWords(scope, ctx)}, after your confirmation"));
            }
        }
        return new TileManifest(reads, can, cannotSee);
    }

    /// <summary>Plain-language lines about the sensor, rule, face, actions and autonomy.</summary>
    public IReadOnlyList<string> Recipe(TileSpec tile, UserContext ctx)
    {
        var root = data.Schema.Get(tile.View.Entity);
        var summary = tile.View.Component == "summary";
        var lines = new List<string>
        {
            Localizer.Pick(ctx,
                $"Patrzy na: {L(root.Label, ctx)} ({(summary ? "podsumowanie" : "tabela")}).",
                $"Watches: {L(root.Label, ctx)} ({(summary ? "summary" : "table")})."),
        };
        lines.AddRange(tile.View.Filters.Select(f => FilterLine(f, tile.View, root, ctx)));
        if (tile.View.Sort is { } sort)
        {
            var field = FieldLabel(root, sort.Field, ctx);
            var desc = sort.Direction == "desc";
            lines.Add(Localizer.Pick(ctx,
                $"Sortowanie: {field} {(desc ? "malejąco" : "rosnąco")}.",
                $"Sorted by {field} {(desc ? "descending" : "ascending")}."));
        }
        lines.Add(Localizer.Pick(ctx,
            $"Wymaga uwagi, gdy wierszy jest co najmniej {tile.Rule.MinRows}.",
            $"Needs attention when at least {tile.Rule.MinRows} row(s) match."));
        lines.Add(FaceLine(tile, root, ctx));
        foreach (var action in tile.Actions)
        {
            var definition = actions.Find(action.Action);
            var kind = definition is null ? action.Action : definition.Label(ctx);
            lines.Add(Localizer.Pick(ctx,
                $"Akcja: {action.LabelFor(ctx)} ({kind}), dla każdego wybranego wiersza, po Twoim potwierdzeniu.",
                $"Action: {action.LabelFor(ctx)} ({kind}), for each chosen row, after your confirmation."));
        }
        lines.Add(tile.Autonomy switch
        {
            0 => Localizer.Pick(ctx, "Autonomia 0: tylko pokazuje, nic nie proponuje.", "Autonomy 0: only shows, proposes nothing."),
            1 => Localizer.Pick(ctx, "Autonomia 1: proponuje akcję przy każdym wierszu, Ty klikasz.",
                "Autonomy 1: proposes the action for each row, you click."),
            _ => Localizer.Pick(ctx, "Autonomia 2: jedna akcja dla wielu wierszy, z jednym potwierdzeniem.",
                "Autonomy 2: one action for many rows, with one confirmation."),
        });
        return lines;
    }

    /// <summary>The entities the sensor reads: its own and those reached through relations in its columns, filters and face.</summary>
    private IEnumerable<EntityMeta> ReadsOf(TileSpec tile)
    {
        var root = data.Schema.Get(tile.View.Entity);
        var paths = new List<string>(tile.View.Columns);
        paths.AddRange(tile.View.Filters.Where(f => f.Field != "period").Select(f => f.Field));
        if (tile.View.Sort is { } sort) paths.Add(sort.Field);
        if (tile.View.GroupBy is { } group) paths.Add(group);
        if (tile.Face.DateField is { } date) paths.Add(date);
        if (tile.Face.LabelField is { } label) paths.Add(label);

        var entities = new List<EntityMeta> { root };
        foreach (var path in paths)
        {
            if (data.Schema.Resolve(root, path) is not { } resolved) continue;
            foreach (var (_, target) in resolved.Hops)
                if (entities.All(e => e.Name != target.Name)) entities.Add(target);
        }
        return entities;
    }

    private string FilterLine(FilterSpec filter, ViewSpec view, EntityMeta root, UserContext ctx)
    {
        if (filter.Field == "period")
        {
            var span = Value(filter.Value, view, ctx, null);
            return Localizer.Pick(ctx, $"Okres: nakłada się na {span}.", $"Period: overlaps {span}.");
        }

        var resolved = data.Schema.Resolve(root, filter.Field);
        var field = FieldLabel(root, filter.Field, ctx);
        var (pl, en) = filter.Op switch
        {
            "eq" => ("jest", "is"),
            "in" => ("jest jednym z", "is one of"),
            "contains" => ("zawiera", "contains"),
            "gt" => ("jest większe niż", "is greater than"),
            "gte" => ("jest co najmniej", "is at least"),
            "lt" => ("jest mniejsze niż", "is less than"),
            "lte" => ("jest co najwyżej", "is at most"),
            _ => (filter.Op, filter.Op),
        };
        var value = Value(filter.Value, view, ctx, resolved);
        return Localizer.Pick(ctx, $"Filtr: {field} {pl} {value}.", $"Filter: {field} {en} {value}.");
    }

    private string Value(JsonElement value, ViewSpec view, UserContext ctx, ResolvedField? field)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                return string.Join(", ", value.EnumerateArray().Select(v => Value(v, view, ctx, field)));
            case JsonValueKind.Number:
                return value.GetRawText();
            case JsonValueKind.True:
                return Localizer.Pick(ctx, "tak", "yes");
            case JsonValueKind.False:
                return Localizer.Pick(ctx, "nie", "no");
            case JsonValueKind.Object when DateValue.TryParam(value, out var param):
                var label = view.Parameters.TryGetValue(param ?? "", out var p) && p.Label is { } l ? l : param ?? "";
                return Localizer.Pick(ctx, $"parametr „{label}”", $"parameter “{label}”");
            case JsonValueKind.Object:
                return string.Join(" – ", value.EnumerateObject().Select(bound => Value(bound.Value, view, ctx, field)));
            case JsonValueKind.String:
                return StringValue(value.GetString() ?? "", ctx, field);
            default:
                return value.GetRawText();
        }
    }

    private string StringValue(string text, UserContext ctx, ResolvedField? field)
    {
        switch (text)
        {
            case "$me": return Localizer.Pick(ctx, "Ty", "you");
            case "$myDepartment": return Localizer.Pick(ctx, "Twój dział", "your department");
            case "$today": return Localizer.Pick(ctx, "dziś", "today");
            case "$monthStart": return Localizer.Pick(ctx, "początek miesiąca", "start of the month");
            case "$monthEnd": return Localizer.Pick(ctx, "koniec miesiąca", "end of the month");
        }
        if (field?.Field.Type == FieldType.Enum && field.Field.Values?.FirstOrDefault(v => v.Value == text) is { } option)
            return L(option.Label, ctx);
        return text;
    }

    private string FaceLine(TileSpec tile, EntityMeta root, UserContext ctx)
    {
        var face = tile.Face;
        return face.Kind switch
        {
            "counter" => Localizer.Pick(ctx,
                "Tarcza: licznik wierszy" + (face.Unit is null ? "" : $" ({face.Unit})"),
                "Face: row counter" + (face.Unit is null ? "" : $" ({face.Unit})")),
            "sentence" => Localizer.Pick(ctx,
                $"Tarcza: zdanie „{face.Template}”", $"Face: sentence “{face.Template}”"),
            "bars" => Localizer.Pick(ctx,
                "Tarcza: słupki, pięć największych grup", "Face: bars, the five largest groups"),
            "countdown" => Localizer.Pick(ctx,
                $"Tarcza: dni do najbliższej daty ({FieldLabel(root, face.DateField ?? "", ctx)})",
                $"Face: days to the nearest date ({FieldLabel(root, face.DateField ?? "", ctx)})"),
            "list" => Localizer.Pick(ctx,
                $"Tarcza: pierwsze 3 wartości ({FieldLabel(root, face.LabelField ?? "", ctx)})",
                $"Face: first 3 values ({FieldLabel(root, face.LabelField ?? "", ctx)})"),
            _ => Localizer.Pick(ctx, $"Tarcza: {face.Kind}", $"Face: {face.Kind}"),
        };
    }

    private string FieldLabel(EntityMeta root, string path, UserContext ctx) =>
        data.Schema.Resolve(root, path) is { } resolved ? L(resolved.Field.Label, ctx) : path;

    private string L(string polish, UserContext ctx) => data.Schema.Text.L(polish, ctx);

    private static string ScopeWords(RowScope scope, UserContext ctx) => scope switch
    {
        RowScope.Self => Localizer.Pick(ctx, "tylko Twoje", "only yours"),
        RowScope.Department => Localizer.Pick(ctx, "Twój dział", "your department"),
        RowScope.All => Localizer.Pick(ctx, "cała firma", "the whole company"),
        _ => Localizer.Pick(ctx, "brak dostępu", "no access"),
    };

    private static string TargetWords(RowScope scope, UserContext ctx) => scope switch
    {
        RowScope.Self => Localizer.Pick(ctx, "tylko do siebie", "only to yourself"),
        RowScope.Department => Localizer.Pick(ctx, "do osób z Twojego działu", "to people in your department"),
        RowScope.All => Localizer.Pick(ctx, "do każdego pracownika", "to any employee"),
        _ => Localizer.Pick(ctx, "bez zakresu", "no scope"),
    };
}
