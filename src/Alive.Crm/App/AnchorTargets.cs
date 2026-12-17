using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Metadata;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Crm.App;

/// <summary>
/// The CRM's catalog of anchor places (<see cref="IAnchorTargets"/>). Every built-in screen offers a banner slot;
/// list screens also a row detail, a row action, column badges and a selection slot. Column badges are offered on
/// the date, number and enum columns the role may see (masked and hidden columns are left out). The global menu
/// slot is <see cref="MenuScreen"/>. Slots exist only for screens the user can open (<c>screensFor</c>, normally
/// <c>CrmApp.ScreensFor</c>), so the catalog never offers a place the user cannot see.
/// </summary>
public sealed class CrmAnchorTargets(DataSchema schema, AccessPolicy acl, Func<UserContext, IReadOnlyList<Screen>> screensFor)
    : IAnchorTargets
{
    /// <summary>Screen id of the global menu slot. Not a screen; always offered.</summary>
    public const string MenuScreen = "menu";

    private static readonly AnchorSlot MenuSlot = new(AnchorTargets.Menu, MenuScreen, "", []);

    public IReadOnlyList<AnchorSlot> For(string screen, UserContext ctx)
    {
        if (screen == MenuScreen) return [MenuSlot];
        var found = screensFor(ctx).FirstOrDefault(s => s.Id == screen);
        if (found is null) return [];
        return SlotsOf(found, ctx);
    }

    public AnchorSlot? Find(string target, string screen, UserContext ctx) =>
        For(screen, ctx).FirstOrDefault(s => s.Target == target);

    public IReadOnlyList<string> Suggestions(AnchorSlot slot, string? field, UserContext ctx) => slot.Target switch
    {
        AnchorTargets.Column when field is not null && slot.Fields.Contains(field) => ColumnSuggestions(slot.Entity, field, ctx),
        AnchorTargets.RowDetail => Lines(ctx, RowDetailItems.GetValueOrDefault(slot.Entity) ?? RowDetailDefault),
        AnchorTargets.RowAction => Lines(ctx, RowActionItems.GetValueOrDefault(slot.Entity) ?? RowActionDefault),
        AnchorTargets.Banner => Lines(ctx, BannerItems.GetValueOrDefault(slot.Screen) ?? BannerDefault),
        AnchorTargets.Selection => Lines(ctx, SelectionItems),
        AnchorTargets.Menu => Lines(ctx, MenuItems),
        // A ribbon dialog follows its selection rule (field): the list, one row, or the ticked rows.
        AnchorTargets.Ribbon => [.. RelatedSuggestions(slot.Entity, field, ctx), .. field switch
        {
            RibbonSelection.Single => Lines(ctx, RowDetailItems.GetValueOrDefault(slot.Entity) ?? RowDetailDefault),
            RibbonSelection.Multiple => Lines(ctx, SelectionItems),
            _ => Lines(ctx, BannerItems.GetValueOrDefault(slot.Screen) ?? BannerDefault),
        }],
        _ => [],
    };

    /// <summary>
    /// Drift check of the catalog against the code. Screen ids must be unique (anchors refer to them), the id
    /// <see cref="MenuScreen"/> is reserved, and every field a built-in screen names must still resolve in the schema.
    /// Returns the problems; empty when the catalog matches the schema.
    /// </summary>
    public IReadOnlyList<string> Check()
    {
        var problems = new List<string>();
        foreach (var group in BuiltInScreens.All.GroupBy(s => s.Id).Where(g => g.Count() > 1))
            problems.Add($"screen id '{group.Key}' is used by {group.Count()} screens; anchors need unique ids");
        if (BuiltInScreens.All.Any(s => s.Id == MenuScreen))
            problems.Add($"screen id '{MenuScreen}' is reserved for the menu target");

        foreach (var screen in BuiltInScreens.All)
        {
            var spec = screen.Spec;
            var root = schema.Find(spec.Entity);
            if (root is null)
            {
                problems.Add($"screen '{screen.Id}': unknown entity '{spec.Entity}'");
                continue;
            }
            foreach (var path in FieldPaths(spec).Distinct())
                if (schema.Resolve(root, path) is null)
                    problems.Add($"screen '{screen.Id}': field '{path}' does not resolve on '{spec.Entity}'");
        }
        return problems;
    }

    private List<AnchorSlot> SlotsOf(Screen screen, UserContext ctx)
    {
        var entity = screen.Spec.Entity;
        var slots = new List<AnchorSlot> { new AnchorSlot(AnchorTargets.Banner, screen.Id, entity, []) };
        if (screen.Spec.Component != "table")
        {
            slots.Add(new AnchorSlot(AnchorTargets.Ribbon, screen.Id, entity, [RibbonSelection.None]));
            return slots;
        }
        slots.Add(new AnchorSlot(AnchorTargets.Ribbon, screen.Id, entity, RibbonSelection.All));

        slots.Add(new AnchorSlot(AnchorTargets.RowDetail, screen.Id, entity, []));
        slots.Add(new AnchorSlot(AnchorTargets.RowAction, screen.Id, entity, []));
        var badgeable = BadgeableColumns(screen, ctx);
        if (badgeable.Count > 0) slots.Add(new AnchorSlot(AnchorTargets.Column, screen.Id, entity, badgeable));
        slots.Add(new AnchorSlot(AnchorTargets.Selection, screen.Id, entity, []));
        return slots;
    }

    // One row of an entity as the object of a sentence ("add a contact"); the labels of the model are plural.
    /// <summary>The words for one row of an entity (PL and EN), e.g. "urlop" for absences; the copilot API matches requests with them.</summary>
    public static IEnumerable<string> RowWords(string entity) => One.TryGetValue(entity, out var o) ? [o.Pl, o.En] : [];

    private static readonly Dictionary<string, (string Pl, string En)> One = new(StringComparer.Ordinal)
    {
        ["customers"] = ("klienta", "customer"), ["contacts"] = ("kontakt", "contact"), ["addresses"] = ("adres", "address"),
        ["deals"] = ("szansę sprzedaży", "deal"), ["absences"] = ("urlop", "leave"), ["employees"] = ("pracownika", "employee"),
        ["contracts"] = ("umowę", "contract"), ["departments"] = ("dział", "department"),
    };

    /// <summary>
    /// Ribbon suggestions from the model and the role's rights: the related rows the role may add (an entity with a lookup to
    /// this one), with a search for the record (no selection) or for the ticked row.
    /// </summary>
    private IReadOnlyList<string> RelatedSuggestions(string entity, string? selection, UserContext ctx)
    {
        if (selection == RibbonSelection.Multiple || schema.Find(entity) is null) return [];
        string Name(string e) => One.TryGetValue(e, out var o) ? (ctx.English ? o.En : o.Pl) : schema.Text.L(schema.Get(e).Label, ctx).ToLowerInvariant();
        string A(string e) => ("aeiou".Contains(Name(e)[0]) ? "an " : "a ") + Name(e);
        var related = schema.Entities
            .Where(t => t.Fields.Any(f => f.Lookup == entity) && acl.Scope(ctx.Role, t.Name, Operation.Create) != RowScope.None)
            .Select(t => t.Name).ToList();
        var lines = new List<string>();
        foreach (var t in related)
            if (selection == RibbonSelection.Single)
                lines.Add(ctx.English ? $"add {A(t)} for the ticked {Name(entity)}" : $"dodaj {Name(t)} dla zaznaczonego wiersza");
            else
            {
                lines.Add(ctx.English ? $"add {A(t)}, searching for the {Name(entity)}" : $"dodaj {Name(t)} z wyszukaniem: {Name(entity)}");
                lines.Add(ctx.English ? $"find {A(entity)} and add {A(t)}" : $"znajdź {Name(entity)} i dodaj {Name(t)}");
            }
        return lines.Take(4).ToList();
    }

    /// <summary>Columns that may carry a badge for this role: date, number or enum fields the role sees unmasked.</summary>
    private List<string> BadgeableColumns(Screen screen, UserContext ctx)
    {
        var result = new List<string>();
        var root = schema.Find(screen.Spec.Entity);
        if (root is null) return result;
        foreach (var column in screen.Spec.Columns.Distinct())
        {
            var resolved = schema.Resolve(root, column);
            if (resolved is null) continue;
            if (resolved.Field.Type is not (FieldType.Date or FieldType.Number or FieldType.Enum)) continue;
            if (acl.Column(ctx.Role, resolved) != ColumnRule.Visible) continue;
            result.Add(column);
        }
        return result;
    }

    private IReadOnlyList<string> ColumnSuggestions(string entity, string field, UserContext ctx)
    {
        var root = schema.Find(entity);
        var resolved = root is null ? null : schema.Resolve(root, field);
        if (resolved is null) return [];
        var meta = resolved.Field;
        return meta.Type switch
        {
            FieldType.Date => Lines(ctx, DateItems),
            FieldType.Number => Lines(ctx, field == "days" ? DaysItems : MoneyItems),
            FieldType.Enum => EnumSuggestions(entity, field, meta, ctx),
            _ => [],
        };
    }

    /// <summary>Curated sentences for known enum fields; otherwise built from the field's own values.</summary>
    private IReadOnlyList<string> EnumSuggestions(string entity, string field, FieldMeta meta, UserContext ctx)
    {
        if (EnumItems.TryGetValue($"{entity}.{field}", out var known)) return Lines(ctx, known);

        var items = new List<string> { Localizer.Pick(ctx, "pokaż każdą wartość innym kolorem", "show each value in its own colour") };
        var values = meta.Values ?? Array.Empty<EnumValue>();
        if (values.Count >= 2)
        {
            var first = schema.Text.L(values[0].Label, ctx);
            var second = schema.Text.L(values[1].Label, ctx);
            items.Add(ctx.English
                ? $"{first} in green, {second} in red"
                : $"{first} na zielono, {second} na czerwono");
        }
        return items;
    }

    private static IEnumerable<string> FieldPaths(ViewSpec spec)
    {
        foreach (var column in spec.Columns) yield return column;
        foreach (var filter in spec.Filters)
            if (filter.Field != "period") yield return filter.Field;
        if (spec.GroupBy is { } groupBy) yield return groupBy;
        if (spec.Sort is { } sort) yield return sort.Field;
    }

    private static IReadOnlyList<string> Lines(UserContext ctx, (string Pl, string En)[] items) =>
        items.Select(i => ctx.English ? i.En : i.Pl).ToList();

    // ---------- suggestions (user language; examples for the wand dialog, not a limit) ----------

    private static readonly (string Pl, string En)[] DateItems =
    [
        ("na czerwono po terminie, na żółto w tym tygodniu", "red when past the date, yellow this week"),
        ("odliczanie do terminu", "countdown to the date"),
        ("oznacz daty, które już minęły", "flag dates that have already passed"),
        ("na zielono daty w tym miesiącu", "green for dates this month"),
    ];

    private static readonly (string Pl, string En)[] MoneyItems =
    [
        ("zielony powyżej 50 000", "green above 50,000"),
        ("na czerwono poniżej 10 000", "red below 10,000"),
        ("oznacz wartości powyżej progu", "flag values above a threshold"),
    ];

    private static readonly (string Pl, string En)[] DaysItems =
    [
        ("na czerwono powyżej 10 dni", "red above 10 days"),
        ("zielono do 2 dni", "green up to 2 days"),
        ("oznacz długie nieobecności", "flag long absences"),
    ];

    private static readonly Dictionary<string, (string Pl, string En)[]> EnumItems = new(StringComparer.Ordinal)
    {
        ["deals.stage"] =
        [
            ("wygrane na zielono, przegrane na czerwono", "won in green, lost in red"),
            ("negocjacje na żółto", "negotiations in yellow"),
            ("pokaż każdy etap innym kolorem", "show each stage in its own colour"),
        ],
        ["absences.status"] =
        [
            ("zatwierdzone na zielono, odrzucone na czerwono", "approved in green, rejected in red"),
            ("wnioski na żółto", "requests in yellow"),
            ("pokaż każdy status innym kolorem", "show each status in its own colour"),
        ],
        ["absences.type"] =
        [
            ("urlopy wypoczynkowe na zielono, chorobowe na czerwono", "annual leave in green, sick leave in red"),
            ("urlopy okolicznościowe na żółto", "special occasion leave in yellow"),
            ("pokaż każdy typ innym kolorem", "show each type in its own colour"),
        ],
    };

    private static readonly Dictionary<string, (string Pl, string En)[]> RowDetailItems = new(StringComparer.Ordinal)
    {
        ["employees"] =
        [
            ("jego nieobecności w tym roku", "this person's absences this year"),
            ("saldo urlopu i przypomnienie", "leave balance and a reminder"),
            ("jego szanse sprzedażowe", "this person's sales deals"),
            ("przypomnij mu o zaplanowaniu urlopu", "remind this person to plan leave"),
        ],
        ["deals"] =
        [
            ("przypomnij opiekunowi o terminie", "remind the owner about the deadline"),
            ("ile dni zostało do zamknięcia", "how many days until the close"),
            ("wartość tej szansy i jej etap", "this deal's value and stage"),
            ("przypomnij mi o zamknięciu", "remind me before it closes"),
        ],
    };

    private static readonly (string Pl, string En)[] RowDetailDefault =
    [
        ("pokaż szczegóły tego wiersza", "show this row's details"),
        ("policz powiązane wpisy", "count related entries"),
        ("przypomnij mi o tym wierszu", "remind me about this row"),
    ];

    private static readonly Dictionary<string, (string Pl, string En)[]> RowActionItems = new(StringComparer.Ordinal)
    {
        ["employees"] =
        [
            ("wyślij tej osobie przypomnienie", "send this person a reminder"),
            ("wyślij tej osobie e-mail o urlopie", "email this person about leave"),
            ("przypomnij tej osobie o terminie", "remind this person of the deadline"),
        ],
        ["deals"] =
        [
            ("przypomnij opiekunowi o terminie", "remind the owner about the deadline"),
            ("wyślij opiekunowi przypomnienie", "send the owner a reminder"),
            ("ustaw mi przypomnienie o tej szansie", "set a reminder for me about this deal"),
        ],
    };

    private static readonly (string Pl, string En)[] RowActionDefault =
    [
        ("wyślij tej osobie przypomnienie", "send this person a reminder"),
        ("wyślij tej osobie wiadomość", "send this person a message"),
        ("przypomnij mi o tym wierszu", "remind me about this row"),
    ];

    private static readonly Dictionary<string, (string Pl, string En)[]> BannerItems = new(StringComparer.Ordinal)
    {
        ["absences-requests"] =
        [
            ("ile wniosków czeka dłużej niż 3 dni", "how many requests have waited more than 3 days"),
            ("ile wniosków zaczyna się w tym miesiącu", "how many requests start this month"),
            ("ile wniosków na urlop wypoczynkowy", "how many requests are for annual leave"),
        ],
        ["deals"] =
        [
            ("ile szans zamyka się w tym miesiącu", "how many deals close this month"),
            ("ile szans jest po terminie", "how many deals are past their date"),
            ("ile szans jest w negocjacjach", "how many deals are in negotiation"),
        ],
    };

    private static readonly (string Pl, string En)[] BannerDefault =
    [
        ("ile pozycji spełnia warunek", "how many items meet a condition"),
        ("ile pozycji wymaga uwagi", "how many items need attention"),
        ("pokaż najważniejsze liczby z tej listy", "show the key numbers of this list"),
    ];

    private static readonly (string Pl, string En)[] SelectionItems =
    [
        ("wyślij zaznaczonym przypomnienie", "send the ticked rows a reminder"),
        ("przypomnij zaznaczonym o terminie", "remind the ticked rows about the deadline"),
        ("ustaw mi przypomnienie o zaznaczonych", "set a reminder for me about the ticked rows"),
    ];

    private static readonly (string Pl, string En)[] MenuItems =
    [
        ("moje zaległe szanse", "my overdue deals"),
        ("urlopy do wykorzystania", "leave still to use"),
        ("wnioski do decyzji", "requests to decide"),
    ];
}
