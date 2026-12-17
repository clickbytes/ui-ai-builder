using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Data;
using Alive.Core.Metadata;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Core.Tiles;

/// <summary>
/// Checks a tile before it is saved or run: the sensor through <see cref="SpecValidator"/>, the face kind and its
/// fields, autonomy, every action (known, granted to the role, applicable to the sensor, placeholders visible),
/// and the anchor: the place must be in the catalog, the face must fit it (a column takes a badge, a row action or
/// the selection an action, the other places normal faces), row places filter on the bound row ($row / $rows), and
/// "shows when" conditions use columns of the screen's view, while badge rules use visible fields of the view.
/// All reasons are collected and refused together, in the user's language.
/// </summary>
/// <param name="anchors">The application's catalog of anchor places; without it anchored tiles that name a screen are refused.</param>
public sealed class TileValidator(
    SpecValidator specs,
    IActionCatalog actions,
    DataSchema schema,
    AccessPolicy acl,
    IAnchorTargets? anchors = null)
{
    public const int MaxActions = 3;
    public const int MaxAutonomy = 2;
    public const int MaxShowWhen = 3;
    public const int MaxSectionLength = 40;

    private readonly BadgeValidator badges = new(schema, acl);

    /// <summary>
    /// Returns the tile when valid; throws <see cref="SpecRejectedException"/> with the reasons otherwise.
    /// <paramref name="screenColumns"/>: the columns of the screen the anchor sits on. A "shows when" condition must use
    /// one of them, because the row is evaluated over the screen's values; null allows any visible field of the source.
    /// </summary>
    public TileSpec Validate(TileSpec tile, UserContext ctx, IReadOnlyCollection<string>? screenColumns = null)
    {
        var reasons = new List<string>();
        if (string.IsNullOrWhiteSpace(tile.Title) || tile.Title.Length > 80)
            reasons.Add(Localizer.Pick(ctx, "tytuł kafelki musi mieć od 1 do 80 znaków", "the tile title must be 1 to 80 characters"));
        if (!TileIcons.All.Contains(tile.Icon))
            reasons.Add(Localizer.Pick(ctx,
                $"nieznana ikona '{tile.Icon}' (dostępne: {string.Join(", ", TileIcons.All)})",
                $"unknown icon '{tile.Icon}' (available: {string.Join(", ", TileIcons.All)})"));
        if (tile.Autonomy is < 0 or > MaxAutonomy)
            reasons.Add(Localizer.Pick(ctx,
                $"autonomia od 0 do {MaxAutonomy} (automatyczna, 3, nie jest jeszcze obsługiwana)",
                $"autonomy from 0 to {MaxAutonomy} (automatic, 3, is not supported yet)"));
        if (tile.Rule.MinRows is < 0 or > SpecValidator.MaxLimit)
            reasons.Add(Localizer.Pick(ctx,
                $"próg wierszy od 0 do {SpecValidator.MaxLimit}", $"row threshold from 0 to {SpecValidator.MaxLimit}"));
        if (tile.Actions.Count > MaxActions)
            reasons.Add(Localizer.Pick(ctx,
                $"kafelka ma co najwyżej {MaxActions} akcje", $"a tile has at most {MaxActions} actions"));

        try
        {
            specs.Validate(tile.View, ctx);
        }
        catch (SpecRejectedException e)
        {
            reasons.AddRange(e.Reasons);
        }

        if (schema.Find(tile.View.Entity) is { } entity)
        {
            CheckFace(tile, entity, ctx, reasons);
            CheckActions(tile, entity, ctx, reasons);
        }
        CheckAnchor(tile, ctx, reasons, screenColumns);
        if (reasons.Count > 0) throw new SpecRejectedException(reasons);
        return tile;
    }

    private void CheckFace(TileSpec tile, EntityMeta entity, UserContext ctx, List<string> reasons)
    {
        var face = tile.Face;
        var summary = tile.View.Component == "summary";
        if (!TileIcons.Faces.Contains(face.Kind))
        {
            reasons.Add(Localizer.Pick(ctx,
                $"nieznany rodzaj tarczy '{face.Kind}' (dostępne: {string.Join(", ", TileIcons.Faces)})",
                $"unknown face kind '{face.Kind}' (available: {string.Join(", ", TileIcons.Faces)})"));
            return;
        }

        switch (face.Kind)
        {
            case "sentence":
                if (string.IsNullOrWhiteSpace(face.Template))
                {
                    reasons.Add(Localizer.Pick(ctx, "tarcza zdanie wymaga szablonu", "the sentence face needs a template"));
                    break;
                }
                foreach (var name in TileTemplates.Placeholders(face.Template))
                {
                    if (name is not ("count" or "top"))
                        reasons.Add(Localizer.Pick(ctx,
                            "w szablonie tarczy można użyć tylko {{count}} i {{top}}, nie {{" + name + "}}",
                            "the face template may use only {{count}} and {{top}}, not {{" + name + "}}"));
                    else if (name == "top" && !summary)
                        reasons.Add(Localizer.Pick(ctx,
                            "{{top}} działa tylko dla podsumowania (component: summary)",
                            "{{top}} works only with a summary (component: summary)"));
                }
                break;

            case "bars":
                if (!summary)
                    reasons.Add(Localizer.Pick(ctx,
                        "słupki wymagają podsumowania (component: summary)", "bars need a summary (component: summary)"));
                break;

            case "countdown":
                if (summary)
                    reasons.Add(Localizer.Pick(ctx,
                        "odliczanie wymaga tabeli (component: table)", "countdown needs a table (component: table)"));
                else if (face.DateField is null)
                    reasons.Add(Localizer.Pick(ctx, "odliczanie wymaga pola 'dateField'", "countdown needs a 'dateField'"));
                else if (!tile.View.Columns.Contains(face.DateField))
                    reasons.Add(Localizer.Pick(ctx,
                        $"pole daty '{face.DateField}' musi być kolumną widoku",
                        $"the date field '{face.DateField}' must be a column of the view"));
                else if (schema.Resolve(entity, face.DateField) is not { Field.Type: FieldType.Date })
                    reasons.Add(Localizer.Pick(ctx,
                        $"'{face.DateField}' nie jest polem daty", $"'{face.DateField}' is not a date field"));
                break;

            case "list":
                if (face.LabelField is null)
                    reasons.Add(Localizer.Pick(ctx, "lista wymaga pola 'labelField'", "the list needs a 'labelField'"));
                else if (!tile.View.Columns.Contains(face.LabelField))
                    reasons.Add(Localizer.Pick(ctx,
                        $"pole '{face.LabelField}' musi być kolumną widoku",
                        $"the field '{face.LabelField}' must be a column of the view"));
                break;

            case "badge":
                if (summary)
                    reasons.Add(Localizer.Pick(ctx,
                        "odznaka wymaga tabeli (component: table), bo jest przypisana do wiersza",
                        "a badge needs a table (component: table), because it belongs to a row"));
                else if (tile.Badge is null)
                    reasons.Add(Localizer.Pick(ctx, "tarcza 'badge' wymaga reguły odznak", "the 'badge' face needs a badge rule"));
                else reasons.AddRange(badges.Check(tile.Badge, tile.View, ctx));
                break;
        }
    }

    /// <summary>
    /// The place and the face fit together. A column takes only a badge, a row action and the selection only an
    /// action, and the other places normal faces. Badges and actions need a place; a badge rule needs the badge face.
    /// The place is looked up in the application's catalog, so the copilot cannot invent one.
    /// </summary>
    private void CheckAnchor(TileSpec tile, UserContext ctx, List<string> reasons, IReadOnlyCollection<string>? screenColumns)
    {
        var kind = tile.Face.Kind;
        if (tile.Badge is not null && kind != "badge")
            reasons.Add(Localizer.Pick(ctx,
                "reguła odznak działa tylko z tarczą 'badge'", "a badge rule works only with the 'badge' face"));

        if (tile.Anchor is not { } anchor)
        {
            if (kind is "badge" or "action")
                reasons.Add(Localizer.Pick(ctx,
                    $"tarcza '{kind}' wymaga miejsca na ekranie (kotwicy), a kafelka jest na tablicy",
                    $"the '{kind}' face needs a place on a screen (an anchor), and the tile is on the board"));
            return;
        }

        var target = anchor.Target;
        if (!AnchorTargets.All.Contains(target))
        {
            reasons.Add(Localizer.Pick(ctx,
                $"nieznane miejsce '{target}' (dostępne: {string.Join(", ", AnchorTargets.All)})",
                $"unknown place '{target}' (available: {string.Join(", ", AnchorTargets.All)})"));
            return;
        }

        var shape = AnchorTargets.Shape(anchor);
        switch (target)
        {
            case AnchorTargets.Ribbon when kind == "badge" || (kind == "action" && shape == AnchorTargets.Banner):
                reasons.Add(Localizer.Pick(ctx,
                    "okno ze wstążki używa zwykłych tarcz; tarcza 'action' tylko dla zaznaczonych wierszy",
                    "a ribbon dialog uses the normal faces; the 'action' face only for ticked rows"));
                break;
            case AnchorTargets.Column when kind != "badge":
                reasons.Add(Localizer.Pick(ctx, "kolumna przyjmuje tylko tarczę 'badge'", "a column takes only the 'badge' face"));
                break;
            case AnchorTargets.RowAction or AnchorTargets.Selection when kind != "action":
                reasons.Add(Localizer.Pick(ctx,
                    "akcja wiersza i zaznaczenie przyjmują tylko tarczę 'action'",
                    "a row action and the selection take only the 'action' face"));
                break;
            case AnchorTargets.Board or AnchorTargets.Banner or AnchorTargets.RowDetail or AnchorTargets.Menu
                when kind is "badge" or "action":
                reasons.Add(Localizer.Pick(ctx,
                    $"miejsce '{target}' używa zwykłych tarcz, bez 'badge' i 'action'",
                    $"the place '{target}' uses the normal faces, not 'badge' or 'action'"));
                break;
        }

        if (kind == "action" && tile.Actions.Count != 1)
            reasons.Add(Localizer.Pick(ctx,
                $"tarcza 'action' ma dokładnie jedną akcję (jest {tile.Actions.Count})",
                $"the 'action' face has exactly one action (it has {tile.Actions.Count})"));
        if (kind == "badge" && tile.Actions.Count > 0)
            reasons.Add(Localizer.Pick(ctx, "tarcza 'badge' nie ma akcji", "the 'badge' face has no actions"));

        // A menu item's field is its section (the name of the menu group it sits in).
        if (target == AnchorTargets.Menu)
        {
            if (string.IsNullOrWhiteSpace(anchor.Field) || anchor.Field.Length > MaxSectionLength)
                reasons.Add(Localizer.Pick(ctx,
                    $"dział menu musi mieć od 1 do {MaxSectionLength} znaków",
                    $"the menu section must be 1 to {MaxSectionLength} characters"));
        }
        else if (target != AnchorTargets.Column && anchor.Field is not null)
            reasons.Add(Localizer.Pick(ctx,
                $"pole kotwicy dotyczy tylko kolumny, a miejsce to '{target}'",
                $"the anchor field applies only to a column, and the place is '{target}'"));

        if (target == AnchorTargets.Ribbon && !RibbonSelection.All.Contains(anchor.Selection ?? RibbonSelection.None))
            reasons.Add(Localizer.Pick(ctx,
                $"nieznana reguła zaznaczenia '{anchor.Selection}' (dostępne: {string.Join(", ", RibbonSelection.All)})",
                $"unknown selection rule '{anchor.Selection}' (available: {string.Join(", ", RibbonSelection.All)})"));
        else if (target != AnchorTargets.Ribbon && anchor.Selection is not null)
            reasons.Add(Localizer.Pick(ctx,
                "reguła zaznaczenia dotyczy tylko przycisku na wstążce", "a selection rule applies only to a ribbon button"));

        if (shape is AnchorTargets.RowDetail or AnchorTargets.RowAction or AnchorTargets.Selection)
            CheckBinding(tile, shape, ctx, reasons);

        if (target is not (AnchorTargets.Board or AnchorTargets.Menu) && string.IsNullOrWhiteSpace(anchor.Screen))
        {
            reasons.Add(Localizer.Pick(ctx, $"miejsce '{target}' wymaga ekranu (screen)", $"the place '{target}' needs a screen"));
            return;
        }

        AnchorSlot? slot = null;
        if (anchor.Screen is { Length: > 0 } screen && target != AnchorTargets.Board)
        {
            slot = anchors?.Find(target, screen, ctx);
            if (slot is null && target != AnchorTargets.Menu)
            {
                reasons.Add(Localizer.Pick(ctx,
                    $"ekran '{screen}' nie ma miejsca '{target}'", $"the screen '{screen}' has no place '{target}'"));
                return;
            }
        }

        // The ribbon slot lists the selection rules the screen allows (a summary has no rows to tick).
        if (target == AnchorTargets.Ribbon && slot is not null && !slot.Fields.Contains(anchor.Selection ?? RibbonSelection.None))
            reasons.Add(Localizer.Pick(ctx,
                $"na tym ekranie nie można zaznaczać wierszy, więc przycisk musi działać bez zaznaczenia",
                $"rows cannot be ticked on this screen, so the button must work without a selection"));

        if (target == AnchorTargets.Column)
        {
            if (string.IsNullOrWhiteSpace(anchor.Field))
                reasons.Add(Localizer.Pick(ctx, "kolumna wymaga pola (field)", "a column needs a field"));
            else CheckAnchorField(anchor.Field, slot, ctx, reasons);
        }

        if (anchor.ShowWhen.Count == 0) return;
        if (target is not (AnchorTargets.RowDetail or AnchorTargets.RowAction)
            && !(target == AnchorTargets.Ribbon && shape != AnchorTargets.Banner))
            reasons.Add(Localizer.Pick(ctx,
                "warunek 'pokaż gdy' działa tylko dla panelu albo akcji wiersza i dla przycisku na wstążce, który wymaga zaznaczenia",
                "a 'show when' condition works only for a row panel or a row action, and for a ribbon button that needs ticked rows"));
        if (anchor.ShowWhen.Count > MaxShowWhen)
            reasons.Add(Localizer.Pick(ctx,
                $"'pokaż gdy' ma co najwyżej {MaxShowWhen} warunki", $"'show when' has at most {MaxShowWhen} conditions"));
        if (slot is not null)
        {
            if (schema.Find(slot.Entity) is { } rowEntity)
                reasons.AddRange(badges.CheckConditions(anchor.ShowWhen, rowEntity, screenColumns, ctx));
            else
                reasons.Add(Localizer.Pick(ctx,
                    $"nieznane źródło '{slot.Entity}' miejsca '{target}'",
                    $"unknown source '{slot.Entity}' of the place '{target}'"));
        }
    }

    /// <summary>
    /// A row panel or row action reads the anchored row, and a selection the ticked rows: its sensor must filter on
    /// <c>$row</c> (or <c>$rows</c>). Without it the tile would show or act on rows nobody chose.
    /// </summary>
    private static void CheckBinding(TileSpec tile, string target, UserContext ctx, List<string> reasons)
    {
        var token = target == AnchorTargets.Selection ? "$rows" : "$row";
        if (tile.View.Filters.Any(f => SpecValidator.BoundRowsToken(f.Value) == token)) return;
        reasons.Add(Localizer.Pick(ctx,
            $"miejsce '{target}' wymaga filtra na '{token}' w źródle, bo kafelek ma być powiązany z wybranym wierszem",
            $"the place '{target}' needs a filter on '{token}' in its source, so the tile is bound to the chosen row"));
    }

    /// <summary>A badge column: the field must be one the catalog allows for the place, and visible to the role.</summary>
    private void CheckAnchorField(string field, AnchorSlot? slot, UserContext ctx, List<string> reasons)
    {
        if (slot is null) return; // the place itself was refused above
        if (!slot.Fields.Contains(field))
        {
            reasons.Add(Localizer.Pick(ctx,
                $"na tym ekranie kolumna '{field}' nie może mieć odznak",
                $"on this screen the column '{field}' cannot carry badges"));
            return;
        }
        if (schema.Find(slot.Entity) is not { } entity)
        {
            reasons.Add(Localizer.Pick(ctx,
                $"nieznane źródło '{slot.Entity}' miejsca", $"unknown source '{slot.Entity}' of the place"));
            return;
        }
        if (schema.Resolve(entity, field) is not { } resolved)
        {
            reasons.Add(Localizer.Pick(ctx,
                $"nieznane pole '{field}' w źródle '{schema.Text.L(entity.Label, ctx)}'",
                $"unknown field '{field}' in the source '{schema.Text.L(entity.Label, ctx)}'"));
            return;
        }

        var label = schema.Text.L(resolved.Field.Label, ctx);
        switch (acl.Column(ctx.Role, resolved))
        {
            case ColumnRule.Masked:
                reasons.Add(Localizer.Pick(ctx,
                    $"pole '{label}' jest dla Twojej roli zamaskowane, nie może nosić odznak",
                    $"field '{label}' is masked for your role and cannot carry badges"));
                break;
            case ColumnRule.Hidden:
                reasons.Add(Localizer.Pick(ctx,
                    $"pole '{label}' jest dla Twojej roli ukryte, nie może nosić odznak",
                    $"field '{label}' is hidden for your role and cannot carry badges"));
                break;
        }
    }

    private void CheckActions(TileSpec tile, EntityMeta entity, UserContext ctx, List<string> reasons)
    {
        if (tile.Actions.Count > 0 && tile.View.Component == "summary")
            reasons.Add(Localizer.Pick(ctx,
                "akcje działają na wierszach tabeli, nie na podsumowaniu", "actions act on table rows, not on a summary"));

        foreach (var action in tile.Actions)
        {
            if (string.IsNullOrWhiteSpace(action.Label) || action.Label.Length > 60)
                reasons.Add(Localizer.Pick(ctx,
                    $"etykieta akcji '{action.Action}' musi mieć od 1 do 60 znaków",
                    $"the label of action '{action.Action}' must be 1 to 60 characters"));

            var definition = actions.Find(action.Action);
            if (definition is null)
            {
                var available = string.Join(", ", actions.All.Select(a => a.Name));
                reasons.Add(Localizer.Pick(ctx,
                    $"nieznana akcja '{action.Action}' (dostępne: {available})",
                    $"unknown action '{action.Action}' (available: {available})"));
                continue;
            }

            var label = definition.Label(ctx);
            if (acl.ActionScope(ctx.Role, definition.Name) == RowScope.None)
            {
                reasons.Add(Localizer.Pick(ctx,
                    $"rola '{RoleLabel(ctx)}' nie ma uprawnień do akcji '{label}'",
                    $"role '{RoleLabel(ctx)}' may not run the action '{label}'"));
                continue;
            }

            if (definition.Entities.Count > 0 && !definition.Entities.Contains(tile.View.Entity))
                reasons.Add(Localizer.Pick(ctx,
                    $"akcja '{label}' nie działa na źródle '{schema.Text.L(entity.Label, ctx)}'",
                    $"the action '{label}' does not work on '{schema.Text.L(entity.Label, ctx)}'"));

            foreach (var key in action.Params.Keys.Where(k => !definition.Parameters.ContainsKey(k)))
                reasons.Add(Localizer.Pick(ctx,
                    $"akcja '{label}' nie ma parametru '{key}'", $"the action '{label}' has no parameter '{key}'"));

            foreach (var (param, kind) in definition.Parameters)
                if (kind == "template" && action.Params.GetValueOrDefault(param) is { } template)
                    CheckPlaceholders(template, tile, entity, ctx, reasons);

            reasons.AddRange(definition.Check(tile, action, ctx));
        }
    }

    private void CheckPlaceholders(string template, TileSpec tile, EntityMeta entity, UserContext ctx, List<string> reasons)
    {
        foreach (var path in TileTemplates.Placeholders(template))
        {
            if (!tile.View.Columns.Contains(path))
            {
                reasons.Add(Localizer.Pick(ctx,
                    $"pole '{path}' nie jest kolumną widoku, więc nie może trafić do wiadomości",
                    $"field '{path}' is not a column of the view, so it cannot go into a message"));
                continue;
            }
            if (schema.Resolve(entity, path) is not { } field) continue;

            var label = schema.Text.L(field.Field.Label, ctx);
            switch (acl.Column(ctx.Role, field))
            {
                case ColumnRule.Masked:
                    reasons.Add(Localizer.Pick(ctx,
                        $"pole '{label}' jest dla Twojej roli zamaskowane, nie może trafić do wiadomości",
                        $"field '{label}' is masked for your role and cannot go into a message"));
                    break;
                case ColumnRule.Hidden:
                    reasons.Add(Localizer.Pick(ctx,
                        $"pole '{label}' jest dla Twojej roli ukryte, nie może trafić do wiadomości",
                        $"field '{label}' is hidden for your role and cannot go into a message"));
                    break;
            }
        }
    }

    private string RoleLabel(UserContext ctx) => acl.Role(ctx.Role)?.Label is { } label ? schema.Text.L(label, ctx) : ctx.Role;
}
