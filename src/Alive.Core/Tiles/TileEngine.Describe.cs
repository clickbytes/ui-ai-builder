using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Anchors;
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
        if (tile.Anchor is { } anchor) lines.Insert(0, PlaceLine(anchor, ctx));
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
        if (tile.Badge is { } badge) lines.AddRange(BadgeLines(badge, tile.View, root, ctx));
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

        var condition = Condition(filter, view, root, ctx);
        return Localizer.Pick(ctx, $"Filtr: {condition}.", $"Filter: {condition}.");
    }

    /// <summary>A filter as a phrase in the user's language, e.g. "Planned close is at most today".</summary>
    private string Condition(FilterSpec filter, ViewSpec view, EntityMeta root, UserContext ctx)
    {
        var field = FieldLabel(root, filter.Field, ctx);
        var verb = filter.Op switch
        {
            "eq" => Localizer.Pick(ctx, "jest", "is"),
            "in" => Localizer.Pick(ctx, "jest jednym z", "is one of"),
            "contains" => Localizer.Pick(ctx, "zawiera", "contains"),
            "gt" => Localizer.Pick(ctx, "jest większe niż", "is greater than"),
            "gte" => Localizer.Pick(ctx, "jest co najmniej", "is at least"),
            "lt" => Localizer.Pick(ctx, "jest mniejsze niż", "is less than"),
            "lte" => Localizer.Pick(ctx, "jest co najwyżej", "is at most"),
            _ => filter.Op,
        };
        var value = Value(filter.Value, view, ctx, data.Schema.Resolve(root, filter.Field));
        return $"{field} {verb} {value}";
    }

    /// <summary>One line on where the tile lives, in the user's language: the list, the row, the column or the menu.</summary>
    private string PlaceLine(Anchor anchor, UserContext ctx)
    {
        var slot = anchor.Screen is null ? null : anchors?.Find(anchor.Target, anchor.Screen, ctx);
        var entity = slot is null ? null : data.Schema.Find(slot.Entity);
        var list = entity is not null ? L(entity.Label, ctx) : anchor.Screen ?? "";
        var column = entity is not null && anchor.Field is { } field ? FieldLabel(entity, field, ctx) : anchor.Field ?? "";

        return anchor.Target switch
        {
            AnchorTargets.Board => Localizer.Pick(ctx, "Żyje w: tablicy kafelków.", "Lives in: the tile board."),
            AnchorTargets.Banner => Localizer.Pick(ctx,
                $"Żyje w: pasek nad listą {list}.", $"Lives in: the strip above the list {list}."),
            AnchorTargets.RowDetail => Localizer.Pick(ctx,
                $"Żyje w: lista {list}, w każdym wierszu.", $"Lives in: list {list}, in each row."),
            AnchorTargets.RowAction => Localizer.Pick(ctx,
                $"Żyje w: lista {list}, w menu każdego wiersza.", $"Lives in: list {list}, in each row's menu."),
            AnchorTargets.Column => Localizer.Pick(ctx,
                $"Żyje w: lista {list}, w kolumnie {column}, w każdym wierszu.",
                $"Lives in: list {list}, in the column {column}, in each row."),
            AnchorTargets.Selection => Localizer.Pick(ctx,
                $"Żyje w: lista {list}, na pasku zaznaczonych wierszy.", $"Lives in: list {list}, in the toolbar of ticked rows."),
            AnchorTargets.Ribbon => (anchor.Selection ?? RibbonSelection.None) switch
            {
                RibbonSelection.Single => Localizer.Pick(ctx,
                    $"Żyje w: wstążka listy {list}; przycisk otwiera okno dla jednego zaznaczonego wiersza.",
                    $"Lives in: the ribbon of the list {list}; the button opens a dialog for one ticked row."),
                RibbonSelection.Multiple => Localizer.Pick(ctx,
                    $"Żyje w: wstążka listy {list}; przycisk otwiera okno dla zaznaczonych wierszy.",
                    $"Lives in: the ribbon of the list {list}; the button opens a dialog for the ticked rows."),
                _ => Localizer.Pick(ctx,
                    $"Żyje w: wstążka listy {list}; przycisk otwiera okno, bez zaznaczania wierszy.",
                    $"Lives in: the ribbon of the list {list}; the button opens a dialog, no rows need ticking."),
            },
            AnchorTargets.Menu when list.Length == 0 => Localizer.Pick(ctx, "Żyje w: menu.", "Lives in: the menu."),
            AnchorTargets.Menu => Localizer.Pick(ctx, $"Żyje w: menu, pozycja {list}.", $"Lives in: the menu, item {list}."),
            _ => Localizer.Pick(ctx, $"Żyje w: {anchor.Target}.", $"Lives in: {anchor.Target}."),
        };
    }

    /// <summary>The badge cases in plain words, in the order they are tried: the first case that holds gives the badge.</summary>
    private IEnumerable<string> BadgeLines(BadgeRule rule, ViewSpec view, EntityMeta root, UserContext ctx) =>
        rule.Cases.Select(c =>
        {
            var tone = ToneWords(c.Tone, ctx);
            var text = ctx.English && !string.IsNullOrWhiteSpace(c.TextEn) ? c.TextEn : c.Text;
            if (c.When.Count == 0)
                return Localizer.Pick(ctx,
                    $"Odznaka {tone}: „{text}”, w pozostałych wierszach.",
                    $"Badge {tone}: “{text}”, in all other rows.");
            var conditions = string.Join(Localizer.Pick(ctx, " i ", " and "),
                c.When.Select(f => Condition(f, view, root, ctx)));
            return Localizer.Pick(ctx,
                $"Odznaka {tone}: „{text}”, gdy {conditions}.",
                $"Badge {tone}: “{text}”, when {conditions}.");
        }).ToList();

    private static string ToneWords(string tone, UserContext ctx) => tone switch
    {
        "ok" => Localizer.Pick(ctx, "zielona", "green"),
        "warn" => Localizer.Pick(ctx, "żółta", "yellow"),
        "bad" => Localizer.Pick(ctx, "czerwona", "red"),
        "info" => Localizer.Pick(ctx, "niebieska", "blue"),
        _ => tone,
    };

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
                var label = view.Parameters.TryGetValue(param ?? "", out var p) && p.Label is { } l ? L(l, ctx) : param ?? "";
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
            case "$weekEnd": return Localizer.Pick(ctx, "dziś + 7 dni", "today + 7 days");
            case "$row": return ctx.Rows?.Label is { } label
                ? Localizer.Pick(ctx, $"ten wiersz ({label})", $"this row ({label})")
                : Localizer.Pick(ctx, "ten wiersz", "this row");
            case "$rows": return Localizer.Pick(ctx, "zaznaczone wiersze", "the ticked rows");
        }
        if (field?.Field.Type == FieldType.Enum && field.Field.Values?.FirstOrDefault(v => v.Value == text) is { } option)
            return L(option.Label, ctx);
        return field?.Field.Translated == true ? L(text, ctx) : text;
    }

    private string FaceLine(TileSpec tile, EntityMeta root, UserContext ctx)
    {
        var face = tile.Face;
        return face.Kind switch
        {
            "counter" => Localizer.Pick(ctx,
                "Tarcza: licznik wierszy" + (face.Unit is null ? "" : $" ({face.Unit})"),
                "Face: row counter" + ((face.UnitEn ?? face.Unit) is { } u ? $" ({u})" : "")),
            "sentence" => Localizer.Pick(ctx,
                $"Tarcza: zdanie „{face.Template}”", $"Face: sentence “{face.TemplateEn ?? face.Template}”"),
            "bars" => Localizer.Pick(ctx,
                "Tarcza: słupki, pięć największych grup", "Face: bars, the five largest groups"),
            "countdown" => Localizer.Pick(ctx,
                $"Tarcza: dni do najbliższej daty ({FieldLabel(root, face.DateField ?? "", ctx)})",
                $"Face: days to the nearest date ({FieldLabel(root, face.DateField ?? "", ctx)})"),
            "list" => Localizer.Pick(ctx,
                $"Tarcza: pierwsze 3 wartości ({FieldLabel(root, face.LabelField ?? "", ctx)})",
                $"Face: first 3 values ({FieldLabel(root, face.LabelField ?? "", ctx)})"),
            "badge" => Localizer.Pick(ctx,
                "Tarcza: odznaka w każdym wierszu, wg reguł poniżej", "Face: a badge in each row, by the rules below"),
            "action" => Localizer.Pick(ctx, "Tarcza: przycisk akcji.", "Face: action button."),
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
