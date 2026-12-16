using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Metadata;
using Alive.Core.Specs;
using Alive.Core.Text;

namespace Alive.Core.Tiles;

/// <summary>
/// Checks a tile before it is saved or run: the sensor through <see cref="SpecValidator"/>, the face kind and its
/// fields, autonomy, and every action (known, granted to the role, applicable to the sensor, placeholders visible).
/// All reasons are collected and refused together, in the user's language.
/// </summary>
public sealed class TileValidator(SpecValidator specs, IActionCatalog actions, DataSchema schema, AccessPolicy acl)
{
    public const int MaxActions = 3;
    public const int MaxAutonomy = 2;

    /// <summary>Returns the tile when valid; throws <see cref="SpecRejectedException"/> with the reasons otherwise.</summary>
    public TileSpec Validate(TileSpec tile, UserContext ctx)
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

    private string RoleLabel(UserContext ctx) => acl.Role(ctx.Role)?.Label ?? ctx.Role;
}
