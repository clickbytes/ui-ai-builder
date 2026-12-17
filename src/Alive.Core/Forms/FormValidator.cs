using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Metadata;
using Alive.Core.Text;
using Alive.Core.Tiles;

namespace Alive.Core.Forms;

/// <summary>
/// What the client and engine know about one field of a form, for one role. Key in <see cref="FormValidationResult.States"/>:
/// <c>part.field</c> (<c>root.name</c>). <see cref="Type"/> is text|number|date|enum|bool. <see cref="Label"/> is in the
/// user's language. <see cref="ReadOnly"/> is the STATIC state (role, readOnly flag, compute, mask); readOnlyWhen is dynamic.
/// <see cref="Required"/> is true only for a literal-true requiredWhen. <see cref="Lookup"/> names the entity a foreign-key
/// field points at (the UI shows a search box over it); null for other fields or when the role cannot read that entity.
/// </summary>
public sealed record FieldState(
    string Type,
    string Label,
    bool ReadOnly,
    bool Masked,
    string? MaskValue,
    string? Reason,
    IReadOnlyList<EnumValue>? Values,
    bool Required,
    string? Lookup = null);

/// <summary>
/// The verdict of <see cref="FormValidator.Validate"/>. <see cref="Reasons"/> (PL/EN, each prefixed with the path of the
/// problem, e.g. <c>sections[0].fields[2].visibleWhen: ...</c>) is empty when <see cref="Ok"/>. <see cref="Filtered"/> is
/// the spec as this role sees it (hidden fields and empty sections removed, labels filled, role-read-only fields marked);
/// it is the original spec when not Ok. <see cref="Notes"/> are informational (a field dropped for this role).
/// </summary>
public sealed record FormValidationResult(
    bool Ok,
    IReadOnlyList<string> Reasons,
    FormSpec Filtered,
    IReadOnlyDictionary<string, FieldState> States,
    IReadOnlyList<string> Notes);

/// <summary>
/// Checks a form spec (untrusted, composed by the copilot) against the data model, the role's ACL, the command catalog
/// and the expression language, and produces the role's filtered view of it. Never throws for a bad spec.
/// </summary>
public sealed class FormValidator(DataSchema schema, AccessPolicy acl, ICommandCatalog commands, IAnchorTargets? targets = null)
{
    public FormValidationResult Validate(FormSpec spec, UserContext ctx) => new Run(schema, acl, commands, targets, spec, ctx).Go();

    private sealed class Run(DataSchema schema, AccessPolicy acl, ICommandCatalog catalog, IAnchorTargets? targets, FormSpec spec, UserContext ctx)
    {
        private readonly List<string> _reasons = [];
        private readonly List<string> _notes = [];
        private readonly Dictionary<string, FieldState> _states = new(StringComparer.Ordinal);
        private readonly UserContext _pl = ctx with { Language = "pl" };
        private readonly UserContext _en = ctx with { Language = "en" };

        private string P(string pl, string en) => Localizer.Pick(ctx, pl, en);
        private string Lbl(string polish) => schema.Text.L(polish, ctx);
        private void Bad(string path, string pl, string en) => _reasons.Add(path.Length == 0 ? P(pl, en) : $"{path}: {P(pl, en)}");
        private string RoleLabel() => Lbl(acl.Role(ctx.Role)?.Label ?? ctx.Role);

        // resolved fields kept in the form: key "part.field"
        private sealed record Entry(int Section, int Index, string Part, ScopePart ScopePart, FieldMeta Meta, FormField Field, FieldState State, string Key);

        private readonly List<Entry> _entries = [];
        private readonly HashSet<string> _inForm = new(StringComparer.Ordinal);
        private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
            private FormScope _scope = new(new Dictionary<string, ScopePart>());

        public FormValidationResult Go()
        {
            Basics();
            var root = schema.Find(spec.Root.Entity);
            if (root is null)
            {
                Bad("root", $"nieznana encja '{spec.Root.Entity}'", $"unknown entity '{spec.Root.Entity}'");
                return Done(spec);
            }
            if (!acl.CanRead(ctx.Role, root.Name))
            {
                Bad("root", $"rola {RoleLabel()} nie może czytać: {Lbl(root.Label)}", $"the role {RoleLabel()} cannot read {Lbl(root.Label)}");
                return Done(spec);
            }
            var need = spec.Mode == FormModes.Create ? Operation.Create : Operation.Update;
            if (acl.Scope(ctx.Role, root.Name, need) == RowScope.None)
            {
                Bad("root", $"rola {RoleLabel()} nie może {(need == Operation.Create ? "dodawać" : "edytować")}: {Lbl(root.Label)}",
                    $"the role {RoleLabel()} cannot {(need == Operation.Create ? "add" : "edit")} {Lbl(root.Label)}");
                return Done(spec);
            }

            // Over the limits (or a JSON null list): refuse before walking anything, so a huge spec costs nothing.
            if (Oversized()) return Done(spec);

            Parts(root);
            Sections(root);
            Compute();
            Commands();
            Steps();
            Checks();
            RequiredForCreate(root);
            return Done(Filter());
        }

        private bool Oversized()
        {
            if (spec.Parts is null || spec.Sections is null || spec.Checks is null || spec.Commands is null
                || spec.Sections.Any(s => s?.Fields is null || s.Fields.Any(f => f is null || f.Validate is null))
                || spec.Commands.Any(c => c?.Args is null || c.Into is null)
                || spec.Steps?.Any(st => st?.Sections is null) == true)
            {
                Bad("", "niekompletny formularz (brak listy)", "incomplete form (a list is missing)");
                return true;
            }
            var big = spec.Parts.Count > FormLimits.Parts || spec.Sections.Count > FormLimits.Sections
                || spec.Sections.Sum(s => s.Fields.Count) > FormLimits.Fields || spec.Commands.Count > FormLimits.Commands
                || spec.Checks.Count > FormLimits.Checks || (spec.Steps?.Count ?? 0) > FormLimits.Steps;
            var longText = spec.Sections.Any(s => s.Title is { Length: > 80 } || s.TitleEn is { Length: > 80 }
                || s.Fields.Any(f => f.Label is { Length: > 80 } || f.LabelEn is { Length: > 80 }));
            if (big) Bad("", $"formularz przekracza limity (części {FormLimits.Parts}, sekcje {FormLimits.Sections}, pola {FormLimits.Fields}, polecenia {FormLimits.Commands})",
                $"the form exceeds the limits (parts {FormLimits.Parts}, sections {FormLimits.Sections}, fields {FormLimits.Fields}, commands {FormLimits.Commands})");
            if (longText) Bad("", "tytuły sekcji i etykiety pól: najwyżej 80 znaków", "section titles and field labels: at most 80 characters");
            return big || longText;
        }

        private FormValidationResult Done(FormSpec filtered) =>
            new(_reasons.Count == 0, _reasons, _reasons.Count == 0 ? filtered : spec, _states, _notes);

        // ---------- title, icon, mode, anchor ----------

        private void Basics()
        {
            if (string.IsNullOrWhiteSpace(spec.Title) || spec.Title.Length > 80)
                Bad("title", "tytuł formularza musi mieć od 1 do 80 znaków", "the form title must be 1 to 80 characters");
            if (spec.TitleEn is { Length: > 80 })
                Bad("titleEn", "angielski tytuł może mieć najwyżej 80 znaków", "the English title can have at most 80 characters");
            if (!TileIcons.All.Contains(spec.Icon))
                Bad("icon", $"nieznana ikona '{spec.Icon}' (dostępne: {string.Join(", ", TileIcons.All)})",
                    $"unknown icon '{spec.Icon}' (available: {string.Join(", ", TileIcons.All)})");
            if (spec.Mode != FormModes.Edit && spec.Mode != FormModes.Create)
                Bad("mode", $"nieznany tryb '{spec.Mode}' (edit albo create)", $"unknown mode '{spec.Mode}' (edit or create)");
            if (spec.Root?.Pick == true && spec.Mode != FormModes.Edit)
                Bad("root.pick", "wyszukanie rekordu (pick) dotyczy formularza edycji", "picking the record (pick) applies to an edit form");
            if (spec.Anchor is { } a)
            {
                if (!AnchorTargets.All.Contains(a.Target))
                    Bad("anchor", $"nieznane miejsce '{a.Target}'", $"unknown place '{a.Target}'");
                else if (targets is not null && a.Screen is not null && targets.Find(a.Target, a.Screen, ctx) is null)
                    Bad("anchor", $"miejsce '{a.Target}' nie istnieje na ekranie '{a.Screen}'", $"the place '{a.Target}' does not exist on screen '{a.Screen}'");
                // A ribbon form opens with no row (create) or for the one ticked row (edit); a form edits one record at a time.
                if (a.Target == AnchorTargets.Ribbon)
                {
                    var selection = a.Selection ?? RibbonSelection.None;
                    if (selection is not (RibbonSelection.None or RibbonSelection.Single))
                        Bad("anchor", "formularz na wstążce działa bez zaznaczenia albo dla jednego wiersza",
                            "a ribbon form works with no selection or for one ticked row");
                    else if (selection == RibbonSelection.Single ? spec.Mode != FormModes.Edit || spec.Root?.Pick == true
                             : spec.Mode == FormModes.Edit && spec.Root?.Pick != true)
                        Bad("mode", "formularz dla zaznaczonego wiersza edytuje go (edit); bez zaznaczenia tworzy nowy (create) albo najpierw wyszukuje rekord (edit z root.pick)",
                            "a form for a ticked row edits it (edit); with no selection it creates one (create) or first searches for the record (edit with root.pick)");
                }
                else if (a.Selection is not null)
                    Bad("anchor", "reguła zaznaczenia dotyczy tylko przycisku na wstążce", "a selection rule applies only to a ribbon button");
            }
        }

        // ---------- parts ----------

        private readonly Dictionary<string, FormPart> _partDefs = new(StringComparer.Ordinal);
        private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal);

        private static bool IsIdent(string s) =>
            s.Length > 0 && s.Length <= 40 && char.IsAsciiLetter(s[0]) && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        private void Parts(EntityMeta root)
        {
            if (spec.Parts.Count > FormLimits.Parts)
                Bad("parts", $"formularz może mieć najwyżej {FormLimits.Parts} części", $"a form can have at most {FormLimits.Parts} parts");

            var built = FormScope.Build(spec, schema, ctx, out var errs);
            foreach (var e in errs) _reasons.Add($"{e.Path}: {e.Message}");
            _scope = built;

            for (var i = 0; i < spec.Parts.Count; i++)
            {
                var p = spec.Parts[i];
                var path = $"parts[{i}]";
                if (!IsIdent(p.Name))
                    Bad(path, $"nazwa części '{p.Name}' musi składać się z liter, cyfr i _", $"the part name '{p.Name}' must be letters, digits and _");
                if (p.Kind != PartKinds.One && p.Kind != PartKinds.Many)
                    Bad(path, $"nieznany rodzaj części '{p.Kind}' (one albo many)", $"unknown part kind '{p.Kind}' (one or many)");
                if (!built.Parts.TryGetValue(p.Name, out var sp) || !ReferenceEquals(spec.Parts.FirstOrDefault(x => x.Name == p.Name), p)) continue;
                _partDefs[p.Name] = p;

                var isChild = root.Child(p.Via) is not null;
                if (p.Kind == PartKinds.Many && !isChild)
                    Bad(path, $"lista (many) wymaga elementów podrzędnych, a '{p.Via}' jest relacją", $"a list (many) needs a child, but '{p.Via}' is a relation");
                if (!acl.CanRead(ctx.Role, sp.Entity.Name))
                {
                    _unreadable.Add(p.Name);
                    Bad(path, $"rola {RoleLabel()} nie może czytać: {Lbl(sp.Entity.Label)} (część '{p.Name}')",
                        $"the role {RoleLabel()} cannot read {Lbl(sp.Entity.Label)} (part '{p.Name}')");
                }
                if (p.Pick is { } pick)
                {
                    if (!isChild) Bad($"{path}.pick", "pick dotyczy tylko elementów podrzędnych", "pick applies to children only");
                    else if (sp.Entity.Field(pick.Field) is not { } pf)
                        Bad($"{path}.pick", $"'{sp.Entity.Name}' nie ma pola '{pick.Field}'", $"'{sp.Entity.Name}' has no field '{pick.Field}'");
                    else if (!PickFits(pf, pick.Value))
                        Bad($"{path}.pick", $"wartość pick nie pasuje do pola '{pick.Field}'", $"the pick value does not fit the field '{pick.Field}'");
                    else if (acl.Column(ctx.Role, sp.Entity.Name, pick.Field) != ColumnRule.Visible)
                        Bad($"{path}.pick", $"pole '{pick.Field}' jest niewidoczne dla roli {RoleLabel()}", $"the field '{pick.Field}' is not visible to the role {RoleLabel()}");
                }
                if (p.Create && !isChild)
                    Bad(path, "create dotyczy tylko elementów podrzędnych", "create applies to children only");
            }
        }

        private static bool PickFits(FieldMeta f, JsonElement v) => f.Type switch
        {
            FieldType.Enum => v.ValueKind == JsonValueKind.String && (f.Values?.Any(x => x.Value == v.GetString()) ?? false),
            FieldType.Bool => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
            FieldType.Number => v.ValueKind == JsonValueKind.Number,
            _ => v.ValueKind == JsonValueKind.String,
        };

        /// <summary>The operation the role needs on a part's entity for its rows to be written.</summary>
        private Operation Needs(string part)
        {
            if (part == "root") return spec.Mode == FormModes.Create ? Operation.Create : Operation.Update;
            if (!_partDefs.TryGetValue(part, out var p)) return Operation.Update;
            var root = schema.Find(spec.Root.Entity)!;
            var isChild = root.Child(p.Via) is not null;
            return isChild && (spec.Mode == FormModes.Create || p.Create) ? Operation.Create : Operation.Update;
        }

        // ---------- sections and fields ----------

        private void Sections(EntityMeta root)
        {
            if (spec.Sections.Count == 0) Bad("sections", "formularz musi mieć co najmniej jedną sekcję", "the form needs at least one section");
            if (spec.Sections.Count > FormLimits.Sections)
                Bad("sections", $"formularz może mieć najwyżej {FormLimits.Sections} sekcji", $"a form can have at most {FormLimits.Sections} sections");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var total = 0;

            // pass 1: structure and role state of every field
            for (var si = 0; si < spec.Sections.Count; si++)
            {
                var s = spec.Sections[si];
                var sp = $"sections[{si}]";
                if (string.IsNullOrWhiteSpace(s.Id) || !ids.Add(s.Id))
                    Bad(sp, $"id sekcji '{s.Id}' jest pusty lub się powtarza", $"the section id '{s.Id}' is empty or repeated");
                if (s.Columns is not (1 or 2)) Bad(sp, "sekcja ma 1 albo 2 kolumny", "a section has 1 or 2 columns");
                if (!_scope.Parts.TryGetValue(s.Part, out var part))
                {
                    Bad(sp, $"nieznana część '{s.Part}'", $"unknown part '{s.Part}'");
                    continue;
                }
                total += s.Fields.Count;
                if (_unreadable.Contains(s.Part)) continue;
                var meta = part.Entity;
                var op = Needs(s.Part);
                var scope = acl.Scope(ctx.Role, meta.Name, op);

                for (var fi = 0; fi < s.Fields.Count; fi++)
                {
                    var f = s.Fields[fi];
                    var fp = $"{sp}.fields[{fi}]";
                    var fm = meta.Field(f.Field);
                    if (fm is null)
                    {
                        Bad(fp, $"'{meta.Name}' nie ma pola '{f.Field}'", $"'{meta.Name}' has no field '{f.Field}'");
                        continue;
                    }
                    if (fm.Name == "id" || fm.Property == meta.KeyProperty || fm.Property == meta.VersionProperty)
                    {
                        Bad(fp, $"pole '{f.Field}' jest kluczem lub wersją i nie może być w formularzu", $"the field '{f.Field}' is a key or version and cannot be in a form");
                        continue;
                    }
                    var key = $"{s.Part}.{fm.Name}";
                    if (!seen.Add(key))
                    {
                        Bad(fp, $"pole '{key}' występuje w formularzu więcej niż raz", $"the field '{key}' appears more than once");
                        continue;
                    }

                    var rule = acl.Column(ctx.Role, meta.Name, fm.Name);
                    if (rule == ColumnRule.Hidden)
                    {
                        _hidden.Add(key);
                        _notes.Add(P($"pole '{key}' pominięte: niewidoczne dla roli {RoleLabel()}", $"field '{key}' dropped: not visible to the role {RoleLabel()}"));
                        if (spec.Mode == FormModes.Create && s.Part == "root" && LitTrue(f.RequiredWhen))
                            Bad(fp, $"pole '{key}' jest wymagane przy dodawaniu, ale rola {RoleLabel()} go nie widzi", $"the field '{key}' is required for a create but the role {RoleLabel()} cannot see it");
                        continue;
                    }

                    var masked = rule == ColumnRule.Masked;
                    string? reason = null;
                    var ro = f.ReadOnly || f.Compute is not null;
                    if (masked) { ro = true; reason = P("pole niewidoczne dla Twojej roli", "field not visible to your role"); }
                    else if (scope == RowScope.None)
                    {
                        ro = true;
                        reason = P($"rola {RoleLabel()} nie może {(op == Operation.Create ? "dodawać" : "edytować")}: {Lbl(meta.Label)}",
                            $"the role {RoleLabel()} cannot {(op == Operation.Create ? "add" : "edit")} {Lbl(meta.Label)}");
                    }
                    // A lookup needs the target entity readable: otherwise the role could not search it (read-only id).
                    var lookup = fm.Lookup is { } target && acl.CanRead(ctx.Role, target) ? target : null;
                    if (fm.Lookup is not null && lookup is null && !ro)
                    {
                        ro = true;
                        reason ??= P($"rola {RoleLabel()} nie może czytać: {Lbl(schema.Find(fm.Lookup)?.Label ?? fm.Lookup)}",
                            $"the role {RoleLabel()} cannot read {Lbl(schema.Find(fm.Lookup)?.Label ?? fm.Lookup)}");
                    }
                    if (masked && spec.Mode == FormModes.Create && s.Part == "root" && LitTrue(f.RequiredWhen))
                        Bad(fp, $"pole '{key}' jest wymagane przy dodawaniu, ale rola {RoleLabel()} widzi je tylko zamaskowane", $"the field '{key}' is required for a create but the role {RoleLabel()} sees it only masked");

                    var label = ctx.English ? f.LabelEn ?? Lbl(fm.Label) : f.Label ?? fm.Label;
                    var state = new FieldState(
                        fm.Type.ToString().ToLowerInvariant(), label, ro, masked, masked ? fm.MaskValue : null, reason,
                        fm.Type == FieldType.Enum ? fm.Values?.Select(v => new EnumValue(v.Value, Lbl(v.Label))).ToList() : null,
                        LitTrue(f.RequiredWhen), lookup);
                    _states[key] = state;
                    _inForm.Add(key);
                    _entries.Add(new Entry(si, fi, s.Part, part, fm, f, state, key));
                }
            }
            if (total > FormLimits.Fields)
                Bad("sections", $"formularz może mieć najwyżej {FormLimits.Fields} pól", $"a form can have at most {FormLimits.Fields} fields");

            // pass 2: expressions (need the full set of fields in the form)
            for (var si = 0; si < spec.Sections.Count; si++)
            {
                var s = spec.Sections[si];
                if (!_scope.Parts.TryGetValue(s.Part, out var part)) continue;
                var sc = ScopeFor(s.Part);
                if (s.VisibleWhen is { } vw) Check(vw, $"sections[{si}].visibleWhen", sc, ExprType.Bool);
            }
            foreach (var e in _entries) FieldExprs(e);
        }

        private FormScope ScopeFor(string part) => _scope.Parts.TryGetValue(part, out var p) && p.Many ? _scope.InRow(part) : _scope;

        private static bool LitTrue(JsonElement? j) =>
            j is { } e && ExprParser.Parse(e).Expr is LitExpr { Value: true };

        private void FieldExprs(Entry e)
        {
            var f = e.Field;
            var fp = $"sections[{e.Section}].fields[{e.Index}]";
            var sc = ScopeFor(e.Part);
            if (f.VisibleWhen is { } v) Check(v, $"{fp}.visibleWhen", sc, ExprType.Bool);
            if (f.RequiredWhen is { } r) Check(r, $"{fp}.requiredWhen", sc, ExprType.Bool);
            if (f.ReadOnlyWhen is { } ro) Check(ro, $"{fp}.readOnlyWhen", sc, ExprType.Bool);
            var want = ExprTypes.Of(e.Meta.Type);
            if (f.Compute is { } c) EnumResult(Check(c, $"{fp}.compute", sc, want), e.Meta, $"{fp}.compute");
            if (f.Default is { } d) EnumResult(Check(d, $"{fp}.default", sc, want), e.Meta, $"{fp}.default");
            for (var i = 0; i < f.Validate.Count; i++)
            {
                var v2 = f.Validate[i];
                var vp = $"{fp}.validate[{i}]";
                var hasRule = v2.Rule is not null;
                var hasExpr = v2.Expr is not null;
                if (hasRule == hasExpr)
                {
                    Bad(vp, "walidacja ma mieć dokładnie jedno z: rule, expr", "a validation needs exactly one of rule, expr");
                    continue;
                }
                if (v2.Rule is { } rule)
                {
                    if (Array.IndexOf(FormRules.All, rule) < 0)
                        Bad(vp, $"nieznana reguła '{rule}' (dostępne: {string.Join(", ", FormRules.All)})", $"unknown rule '{rule}' (available: {string.Join(", ", FormRules.All)})");
                    else if (rule == FormRules.DateOrder)
                        Bad(vp, "dateOrder porównuje dwie daty: użyj expr z matches", "dateOrder compares two dates: use an expr with matches");
                    else if (e.Meta.Type != FieldType.Text)
                        Bad(vp, $"reguła '{rule}' dotyczy pól tekstowych", $"the rule '{rule}' applies to text fields");
                }
                else
                {
                    Check(v2.Expr!.Value, $"{vp}.expr", sc, ExprType.Bool);
                    if (string.IsNullOrWhiteSpace(v2.Message) || v2.Message.Length > 200)
                        Bad(vp, "walidacja z expr wymaga komunikatu (do 200 znaków)", "a validation with an expr needs a message (up to 200 characters)");
                }
            }
        }

        /// <summary>Parses and type-checks one expression; also checks refs are in the form, visible to the role, and enum literals are members.</summary>
        private Expr? Check(JsonElement json, string path, FormScope scope, ExprType? expected)
        {
            var (expr, errs) = ExprTypes.CheckJson(json, scope, expected, ctx);
            foreach (var er in errs) _reasons.Add(er.Path.Length == 0 ? $"{path}: {er.Message}" : $"{path}.{er.Path}: {er.Message}");
            if (expr is null) return null;
            Walk(expr, scope, path);
            return expr;
        }

        private void Walk(Expr e, FormScope scope, string path)
        {
            switch (e)
            {
                case RefExpr r:
                    var key = $"{r.Part}.{r.Field}";
                    if (_hidden.Contains(key))
                        Bad(path, $"odwołanie do '{key}': pole jest niewidoczne dla roli {RoleLabel()}", $"reference to '{key}': the field is not visible to the role {RoleLabel()}");
                    // The row's own id is always readable (e.g. checkDuplicates excludes the contact being edited).
                    else if (!_inForm.Contains(key) && !(r.Field == "id" && scope.Parts.ContainsKey(r.Part)))
                        Bad(path, $"odwołanie do '{key}': tego pola nie ma w formularzu", $"reference to '{key}': the field is not in the form");
                    break;
                case OpExpr o:
                    foreach (var a in o.Args) Walk(a, scope, path);
                    if (o.Op is "eq" or "ne" && o.Args.Count == 2)
                    {
                        EnumLiteral(o.Args[0], o.Args[1], scope, path);
                        EnumLiteral(o.Args[1], o.Args[0], scope, path);
                    }
                    else if (o.Op == "in" && o.Args.Count == 2) EnumLiteral(o.Args[0], o.Args[1], scope, path);
                    break;
            }
        }

        private FieldMeta? EnumRef(Expr e, FormScope scope) =>
            e is RefExpr r && scope.Parts.TryGetValue(r.Part, out var p) && p.Entity.Field(r.Field) is { Type: FieldType.Enum } f ? f : null;

        private void EnumLiteral(Expr refSide, Expr litSide, FormScope scope, string path)
        {
            if (EnumRef(refSide, scope) is not { } f || litSide is not LitExpr l) return;
            List<string> values = l.Value switch { string s => new List<string> { s }, IReadOnlyList<object?> list => list.OfType<string>().ToList(), _ => new List<string>() };
            foreach (var v in values)
                if (!(f.Values?.Any(x => x.Value == v) ?? false))
                    Bad(path, $"'{v}' nie jest wartością pola '{f.Name}' (dozwolone: {string.Join(", ", f.Values?.Select(x => x.Value) ?? [])})",
                        $"'{v}' is not a value of the field '{f.Name}' (allowed: {string.Join(", ", f.Values?.Select(x => x.Value) ?? [])})");
        }

        // literals a compute/default can return must be enum members
        private void EnumResult(Expr? e, FieldMeta f, string path)
        {
            if (e is null || f.Type != FieldType.Enum) return;
            switch (e)
            {
                case LitExpr { Value: string s } when !(f.Values?.Any(x => x.Value == s) ?? false):
                    Bad(path, $"'{s}' nie jest wartością pola '{f.Name}'", $"'{s}' is not a value of the field '{f.Name}'");
                    break;
                case OpExpr { Op: "if" } o when o.Args.Count == 3:
                    EnumResult(o.Args[1], f, path); EnumResult(o.Args[2], f, path);
                    break;
                case OpExpr { Op: "coalesce" } o:
                    foreach (var a in o.Args) EnumResult(a, f, path);
                    break;
            }
        }

        // compute fields may not depend on each other in a cycle
        private void Compute()
        {
            var graph = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var e in _entries.Where(x => x.Field.Compute is not null))
            {
                var (expr, _) = ExprParser.Parse(e.Field.Compute!.Value);
                var deps = new List<string>();
                void Collect(Expr x) { if (x is RefExpr r) deps.Add($"{r.Part}.{r.Field}"); else if (x is OpExpr o) o.Args.ToList().ForEach(Collect); }
                if (expr is not null) Collect(expr);
                graph[e.Key] = deps;
            }
            var state = new Dictionary<string, int>(StringComparer.Ordinal);
            bool Cycle(string k)
            {
                if (state.TryGetValue(k, out var s)) return s == 1;
                state[k] = 1;
                foreach (var d in graph[k].Where(graph.ContainsKey)) if (Cycle(d)) return true;
                state[k] = 2;
                return false;
            }
            foreach (var k in graph.Keys.ToList())
                if (Cycle(k)) { Bad("", $"pola wyliczane zależą od siebie nawzajem (pętla przy '{k}')", $"computed fields depend on each other in a loop (at '{k}')"); break; }
        }

        // ---------- commands ----------

        private (string Part, string Field)? SplitPath(string path)
        {
            var dot = path.IndexOf('.');
            var key = dot < 0 ? "root." + path : path;
            return _inForm.Contains(key) ? (key[..key.IndexOf('.')], key[(key.IndexOf('.') + 1)..]) : null;
        }

        private void Commands()
        {
            if (spec.Commands.Count > FormLimits.Commands)
                Bad("commands", $"formularz może mieć najwyżej {FormLimits.Commands} poleceń", $"a form can have at most {FormLimits.Commands} commands");
            var granted = catalog.For(ctx, acl).Select(c => c.Name).ToHashSet();
            for (var i = 0; i < spec.Commands.Count; i++)
            {
                var c = spec.Commands[i];
                var cp = $"commands[{i}]";
                var def = catalog.Find(c.Name);
                if (def is null) { Bad(cp, $"nieznane polecenie '{c.Name}'", $"unknown command '{c.Name}'"); continue; }
                if (!granted.Contains(c.Name))
                {
                    Bad(cp, $"rola {RoleLabel()} nie ma prawa do polecenia '{c.Name}'", $"the role {RoleLabel()} is not allowed to run the command '{c.Name}'");
                    continue;
                }
                if (c.On is not (CommandTriggers.Change or CommandTriggers.Save or CommandTriggers.Button))
                    Bad(cp, $"nieznany wyzwalacz '{c.On}' (change, save, button)", $"unknown trigger '{c.On}' (change, save, button)");
                if (c.On == CommandTriggers.Change && (c.Field is null || SplitPath(c.Field) is null))
                    Bad(cp, "polecenie 'change' wymaga pola z formularza (część.pole)", "a 'change' command needs a field of the form (part.field)");

                foreach (var (name, json) in c.Args)
                {
                    var ap = $"{cp}.args.{name}";
                    if (!def.Args.TryGetValue(name, out var type))
                    {
                        Bad(ap, $"polecenie '{c.Name}' nie ma argumentu '{name}' (ma: {string.Join(", ", def.Args.Keys)})",
                            $"the command '{c.Name}' has no argument '{name}' (it has: {string.Join(", ", def.Args.Keys)})");
                        continue;
                    }
                    ExprType? want = type switch
                    {
                        "text" => ExprType.Text, "number" => ExprType.Number, "date" => ExprType.Date, "bool" => ExprType.Bool, _ => null,
                    };
                    Check(json, ap, _scope, want);
                }
                foreach (var (target, result) in c.Into)
                {
                    var ip = $"{cp}.into.{target}";
                    if (SplitPath(target) is not { } sp || !_states.TryGetValue($"{sp.Part}.{sp.Field}", out var st))
                        Bad(ip, $"'{target}' nie jest polem formularza", $"'{target}' is not a field of the form");
                    else if (st.Masked || st.Reason is not null || _entries.First(x => x.Key == $"{sp.Part}.{sp.Field}").Field.Compute is not null)
                        Bad(ip, $"pole '{target}' nie jest edytowalne", $"the field '{target}' is not editable");
                    if (!def.Results.Contains(result))
                        Bad(ip, $"polecenie '{c.Name}' nie zwraca '{result}' (zwraca: {string.Join(", ", def.Results)})",
                            $"the command '{c.Name}' does not return '{result}' (it returns: {string.Join(", ", def.Results)})");
                }
            }
        }

        // ---------- steps and checks ----------

        private void Steps()
        {
            if (spec.Steps is not { Count: > 0 } steps) return;
            if (steps.Count > FormLimits.Steps)
                Bad("steps", $"formularz może mieć najwyżej {FormLimits.Steps} kroków", $"a form can have at most {FormLimits.Steps} steps");
            var ids = spec.Sections.Select(s => s.Id).ToHashSet();
            var used = new HashSet<string>();
            for (var i = 0; i < steps.Count; i++)
            {
                var st = steps[i];
                var sp = $"steps[{i}]";
                if (string.IsNullOrWhiteSpace(st.Title) || st.Title.Length > 80)
                    Bad(sp, "tytuł kroku musi mieć od 1 do 80 znaków", "the step title must be 1 to 80 characters");
                if (st.Sections.Count == 0) Bad(sp, "krok musi mieć sekcje", "a step needs sections");
                foreach (var id in st.Sections)
                {
                    if (!ids.Contains(id)) Bad(sp, $"nieznana sekcja '{id}'", $"unknown section '{id}'");
                    else if (!used.Add(id)) Bad(sp, $"sekcja '{id}' jest w więcej niż jednym kroku", $"the section '{id}' is in more than one step");
                }
                if (st.VisibleWhen is { } vw) Check(vw, $"{sp}.visibleWhen", _scope, ExprType.Bool);
            }
            foreach (var id in ids.Where(id => !used.Contains(id)))
                Bad("steps", $"sekcja '{id}' nie należy do żadnego kroku", $"the section '{id}' is in no step");
        }

        private void Checks()
        {
            if (spec.Checks.Count > FormLimits.Checks)
                Bad("checks", $"formularz może mieć najwyżej {FormLimits.Checks} kontroli", $"a form can have at most {FormLimits.Checks} checks");
            for (var i = 0; i < spec.Checks.Count; i++)
            {
                Check(spec.Checks[i].Expr, $"checks[{i}].expr", _scope, ExprType.Bool);
                if (string.IsNullOrWhiteSpace(spec.Checks[i].Message) || spec.Checks[i].Message.Length > 200)
                    Bad($"checks[{i}]", "kontrola wymaga komunikatu (do 200 znaków)", "a check needs a message (up to 200 characters)");
            }
        }

        // ---------- create: required members of the rows that will be created ----------

        private void RequiredForCreate(EntityMeta root)
        {
            foreach (var (name, sp) in _scope.Parts)
            {
                if (_unreadable.Contains(name)) continue;
                var creates = name == "root" ? spec.Mode == FormModes.Create : Needs(name) == Operation.Create;
                if (!creates) continue;
                var pick = _partDefs.GetValueOrDefault(name)?.Pick?.Field;
                foreach (var f in sp.Entity.Fields)
                {
                    if (f.Name == pick || f.Name == "id") continue;
                    if (sp.Entity.ClrType.GetProperty(f.Property)?.GetCustomAttribute<RequiredMemberAttribute>() is null) continue;
                    var key = $"{name}.{f.Name}";
                    if (!_states.TryGetValue(key, out var st))
                    {
                        // a created part with no fields at all in the form is left alone
                        if (name == "root" || _entries.Any(x => x.Part == name))
                            Bad("", $"pole '{key}' jest wymagane do utworzenia: {Lbl(sp.Entity.Label)}", $"the field '{key}' is required to create a {Lbl(sp.Entity.Label)} row");
                    }
                    else if (st.ReadOnly)
                    {
                        var e = _entries.First(x => x.Key == key);
                        if (e.Field.Compute is null && e.Field.Default is null)
                            Bad("", $"pole '{key}' jest wymagane do utworzenia, ale nie można go wpisać ({st.Reason ?? P("tylko do odczytu", "read-only")})",
                                $"the field '{key}' is required to create a row but cannot be entered ({st.Reason ?? "read-only"})");
                    }
                }
            }
        }

        // ---------- the filtered spec ----------

        private FormSpec Filter()
        {
            var removed = new HashSet<string>(StringComparer.Ordinal);
            var sections = new List<FormSection>();
            for (var si = 0; si < spec.Sections.Count; si++)
            {
                var s = spec.Sections[si];
                var kept = _entries.Where(e => e.Section == si).OrderBy(e => e.Index)
                    .Select(e => e.Field with
                    {
                        Label = e.Field.Label ?? e.Meta.Label,
                        LabelEn = e.Field.LabelEn ?? schema.Text.L(e.Meta.Label, _en),
                        ReadOnly = e.Field.ReadOnly || e.State.ReadOnly,
                    }).ToList();
                if (kept.Count == 0) { removed.Add(s.Id); continue; }
                sections.Add(s with { Fields = kept });
            }
            List<FormStep>? steps = null;
            if (spec.Steps is { Count: > 0 } st)
            {
                steps = st.Select(x => x with { Sections = x.Sections.Where(id => !removed.Contains(id)).ToList() })
                    .Where(x => x.Sections.Count > 0).ToList();
            }
            var cmds = spec.Commands.Select(c =>
            {
                var def = catalog.Find(c.Name);
                return def is null ? c : c with { Label = c.Label ?? def.Label(_pl), LabelEn = c.LabelEn ?? def.Label(_en) };
            }).ToList();
            return spec with { Sections = sections, Steps = steps, Commands = cmds };
        }
    }
}
