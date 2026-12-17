using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Metadata;

namespace Alive.Core.Forms;

/// <summary>Static types of the expression language. <see cref="Null"/> (the null literal) fits everywhere. Date, Enum and Text are all "text-like" strings.</summary>
public enum ExprType { Text, Number, Date, Enum, Bool, List, Null }

/// <summary>A part of the form as the checker sees it: its entity and whether it is a sub-list (<c>many</c>).</summary>
public sealed record ScopePart(EntityMeta Entity, bool Many);

/// <summary>
/// The names an expression may refer to: <c>root</c> and the form's parts, each with its entity (resolved through the
/// <see cref="DataSchema"/>). Refs to a <c>many</c> part are legal only inside that part's own rows (<see cref="RowPart"/>).
/// </summary>
public sealed class FormScope(IReadOnlyDictionary<string, ScopePart> parts, string? rowPart = null)
{
    public IReadOnlyDictionary<string, ScopePart> Parts { get; } = parts;

    /// <summary>The many-part whose current row <c>part.field</c> refers to, or null (form level, one-parts only).</summary>
    public string? RowPart { get; } = rowPart;

    /// <summary>The same scope seen from inside the rows of a <c>many</c> part (a section/field of that part); null for form level.</summary>
    public FormScope InRow(string? part) => new(Parts, part);

    /// <summary>
    /// Resolves the form's root entity and parts through the schema. Unknown entity, relation or child names are
    /// reported (path <c>root</c> / <c>parts[i]</c>) and the part is left out, so later refs to it report "unknown part" too.
    /// </summary>
    public static FormScope Build(FormSpec spec, DataSchema schema, UserContext? ctx, out IReadOnlyList<ExprError> errors)
    {
        var en = ctx?.English == true;
        var errs = new List<ExprError>();
        var parts = new Dictionary<string, ScopePart>(StringComparer.Ordinal);
        errors = errs;

        var root = schema.Find(spec.Root.Entity);
        if (root is null)
        {
            errs.Add(new ExprError("root", en ? $"unknown entity '{spec.Root.Entity}'" : $"nieznana encja '{spec.Root.Entity}'"));
            return new FormScope(parts);
        }
        parts["root"] = new ScopePart(root, false);

        for (var i = 0; i < spec.Parts.Count; i++)
        {
            var p = spec.Parts[i];
            var path = $"parts[{i}]";
            if (p.Name == "root" || parts.ContainsKey(p.Name))
            {
                errs.Add(new ExprError(path, en ? $"part name '{p.Name}' is taken" : $"nazwa części '{p.Name}' jest zajęta"));
                continue;
            }
            var target = root.Relation(p.Via)?.Target ?? root.Child(p.Via)?.Target;
            var entity = target is null ? null : schema.Find(target);
            if (entity is null)
            {
                errs.Add(new ExprError(path, en ? $"'{root.Name}' has no relation or child '{p.Via}'" : $"'{root.Name}' nie ma relacji ani elementów podrzędnych '{p.Via}'"));
                continue;
            }
            parts[p.Name] = new ScopePart(entity, p.Kind == PartKinds.Many);
        }
        return new FormScope(parts);
    }
}

/// <summary>Type inference and checking. Messages are Polish, or English when <see cref="UserContext.English"/>.</summary>
public static class ExprTypes
{
    public static ExprType Of(FieldType t) => t switch
    {
        FieldType.Text => ExprType.Text,
        FieldType.Number => ExprType.Number,
        FieldType.Date => ExprType.Date,
        FieldType.Enum => ExprType.Enum,
        _ => ExprType.Bool,
    };

    /// <summary>Whether a value of type <paramref name="actual"/> may be stored where <paramref name="expected"/> is expected (null fits all; any text-like fits Text; Text/Enum fit Enum; only Date fits Date).</summary>
    public static bool Fits(ExprType actual, ExprType expected) =>
        actual == ExprType.Null || actual == expected || expected switch
        {
            ExprType.Text => TextLike(actual),
            ExprType.Enum => actual is ExprType.Text or ExprType.Date,
            _ => false,
        };

    /// <summary>Parses and checks in one go: the convenience for the validator. <paramref name="expected"/> null = any type.</summary>
    public static (Expr? Expr, IReadOnlyList<ExprError> Errors) CheckJson(JsonElement json, FormScope scope, ExprType? expected, UserContext? ctx = null)
    {
        var (expr, errors) = ExprParser.Parse(json, ctx);
        if (expr is null) return (null, errors);
        var errs = Check(expr, scope, expected, ctx);
        return (errs.Count == 0 ? expr : null, errs);
    }

    /// <summary>
    /// Type-checks <paramref name="expr"/>: refs resolve in the scope, operator arities and argument types hold, and the
    /// result fits <paramref name="expected"/> (Bool for visibleWhen/requiredWhen/readOnlyWhen/validate/checks; the field's
    /// type, see <see cref="Of"/>, for compute and default; null = anything).
    /// </summary>
    public static IReadOnlyList<ExprError> Check(Expr expr, FormScope scope, ExprType? expected, UserContext? ctx = null)
    {
        var c = new Checker(scope, ctx?.English == true);
        var t = c.Type(expr, "");
        if (c.Errors.Count == 0 && expected is { } want && !Fits(t, want))
            c.Err("", $"wynik ma typ {Name(t, false)}, oczekiwano {Name(want, false)}", $"the result is {Name(t, true)}, expected {Name(want, true)}");
        return c.Errors;
    }

    /// <summary>The inferred type, or null when the expression has errors (see <see cref="Check"/>).</summary>
    public static ExprType? TypeOf(Expr expr, FormScope scope)
    {
        var c = new Checker(scope, false);
        var t = c.Type(expr, "");
        return c.Errors.Count == 0 ? t : null;
    }

    private static bool TextLike(ExprType t) => t is ExprType.Text or ExprType.Enum or ExprType.Date;

    private static string Name(ExprType t, bool en) => t switch
    {
        ExprType.Text => en ? "text" : "tekst",
        ExprType.Number => en ? "number" : "liczba",
        ExprType.Date => en ? "date" : "data",
        ExprType.Enum => en ? "choice" : "wybór",
        ExprType.Bool => en ? "yes/no" : "tak/nie",
        ExprType.List => en ? "list" : "lista",
        _ => "null",
    };

    private sealed class Checker(FormScope scope, bool en)
    {
        public readonly List<ExprError> Errors = [];

        public void Err(string path, string pl, string english) => Errors.Add(new ExprError(path, en ? english : pl));

        private static string Join(string path, string next) => path.Length == 0 ? next : path + "." + next;

        public ExprType Type(Expr e, string path)
        {
            switch (e)
            {
                case LitExpr l:
                    return l.Value switch
                    {
                        null => ExprType.Null,
                        string s => ExprRules.ParseDate(s) is not null ? ExprType.Date : ExprType.Text,
                        double => ExprType.Number,
                        bool => ExprType.Bool,
                        _ => ExprType.List,
                    };
                case RefExpr r:
                    return Ref(r, path);
                case OpExpr o:
                    return Op(o, path);
                default:
                    Err(path, "nieznany węzeł", "unknown node");
                    return ExprType.Null;
            }
        }

        private ExprType Ref(RefExpr r, string path)
        {
            if (!scope.Parts.TryGetValue(r.Part, out var part))
            {
                Err(path, $"nieznana część '{r.Part}'", $"unknown part '{r.Part}'");
                return ExprType.Null;
            }
            if (part.Many && scope.RowPart != r.Part)
            {
                Err(path, $"'{r.Part}' to lista wierszy: odwołanie możliwe tylko w jej własnych wierszach",
                    $"'{r.Part}' is a list of rows: it can be referenced only inside its own rows");
                return ExprType.Null;
            }
            var f = part.Entity.Field(r.Field);
            if (f is null)
            {
                Err(path, $"'{part.Entity.Name}' nie ma pola '{r.Field}'", $"'{part.Entity.Name}' has no field '{r.Field}'");
                return ExprType.Null;
            }
            return Of(f.Type);
        }

        // arity: min..max (max -1 = unlimited)
        private static (int Min, int Max) Arity(OpExpr o) => o.Op switch
        {
            "and" or "or" or "concat" or "coalesce" => (1, -1),
            "not" or "isEmpty" or "upper" or "lower" or "trim" or "len" => (1, 1),
            "eq" or "ne" or "gt" or "gte" or "lt" or "lte" or "in" or "addDays" or "daysBetween" => (2, 2),
            "today" => (0, 0),
            "if" => (3, 3),
            "matches" => o.Rule == FormRules.DateOrder ? (2, 2) : (1, 1),
            _ => (0, -1),
        };

        private ExprType Op(OpExpr o, string path)
        {
            var (min, max) = Arity(o);
            var n = o.Args.Count;
            var args = new ExprType[n];
            for (var i = 0; i < n; i++) args[i] = Type(o.Args[i], Join(path, $"args[{i}]"));
            if (n < min || (max >= 0 && n > max))
            {
                var what = max < 0 ? $"co najmniej {min}" : min == max ? $"{min}" : $"{min}-{max}";
                var whatEn = max < 0 ? $"at least {min}" : min == max ? $"{min}" : $"{min}-{max}";
                Err(path, $"'{o.Op}' przyjmuje argumentów: {what}", $"'{o.Op}' takes {whatEn} argument(s)");
                return ResultOf(o.Op, ExprType.Null);
            }

            void Want(int i, string pl, string english, Func<ExprType, bool> ok)
            {
                if (!ok(args[i])) Err(Join(path, $"args[{i}]"), $"'{o.Op}': argument {i + 1} musi być: {pl}", $"'{o.Op}': argument {i + 1} must be {english}");
            }
            static bool B(ExprType t) => t is ExprType.Bool or ExprType.Null;
            static bool Tx(ExprType t) => t is ExprType.Text or ExprType.Enum or ExprType.Date or ExprType.Null;

            switch (o.Op)
            {
                case "and" or "or" or "not":
                    for (var i = 0; i < n; i++) Want(i, "tak/nie", "yes/no", B);
                    break;
                case "eq" or "ne":
                    if (!Comparable(args[0], args[1]))
                        Err(path, $"'{o.Op}': nie można porównać {Name(args[0], false)} z {Name(args[1], false)}", $"'{o.Op}': cannot compare {Name(args[0], true)} with {Name(args[1], true)}");
                    break;
                case "gt" or "gte" or "lt" or "lte":
                    var numeric = args[0] == ExprType.Number || args[1] == ExprType.Number;
                    var dates = args[0] == ExprType.Date || args[1] == ExprType.Date;
                    for (var i = 0; i < 2; i++)
                        Want(i, "liczba lub data", "a number or a date",
                            t => t == ExprType.Null || (numeric && !dates ? t == ExprType.Number : dates && !numeric ? t == ExprType.Date : false));
                    break;
                case "in":
                    if (args[1] != ExprType.List) Want(1, "lista", "a list", t => t == ExprType.List);
                    else if (args[0] is ExprType.List) Want(0, "pojedyncza wartość", "a single value", _ => false);
                    else if (o.Args[1] is LitExpr { Value: IReadOnlyList<object?> items })
                        foreach (var item in items)
                            if (!Comparable(args[0], item switch { null => ExprType.Null, string s => ExprRules.ParseDate(s) is not null ? ExprType.Date : ExprType.Text, double => ExprType.Number, _ => ExprType.Bool }))
                            {
                                Err(Join(path, "args[1]"), $"'in': element listy ma inny typ niż {Name(args[0], false)}", $"'in': a list item has a different type than {Name(args[0], true)}");
                                break;
                            }
                    break;
                case "concat":
                    for (var i = 0; i < n; i++) Want(i, "wartość prosta (nie lista)", "a plain value (not a list)", t => t != ExprType.List);
                    break;
                case "upper" or "lower" or "trim":
                    Want(0, "tekst", "text", Tx);
                    break;
                case "len":
                    Want(0, "tekst lub lista", "text or a list", t => Tx(t) || t == ExprType.List);
                    break;
                case "addDays":
                    Want(0, "data", "a date", t => t is ExprType.Date or ExprType.Null);
                    Want(1, "liczba", "a number", t => t is ExprType.Number or ExprType.Null);
                    break;
                case "daysBetween":
                    for (var i = 0; i < 2; i++) Want(i, "data", "a date", t => t is ExprType.Date or ExprType.Null);
                    break;
                case "if":
                    Want(0, "tak/nie", "yes/no", B);
                    if (Unify(args[1], args[2]) is null)
                        Err(path, "'if': gałęzie mają różne typy", "'if': the branches have different types");
                    break;
                case "coalesce":
                    var acc = ExprType.Null;
                    for (var i = 0; i < n; i++)
                    {
                        if (Unify(acc, args[i]) is { } u) acc = u;
                        else { Err(Join(path, $"args[{i}]"), "'coalesce': argumenty mają różne typy", "'coalesce': the arguments have different types"); break; }
                    }
                    break;
                case "matches":
                    for (var i = 0; i < n; i++)
                        if (o.Rule == FormRules.DateOrder) Want(i, "data", "a date", t => t is ExprType.Date or ExprType.Null);
                        else Want(i, "tekst", "text", Tx);
                    break;
            }

            return o.Op switch
            {
                "if" => Unify(args[1], args[2]) ?? ExprType.Null,
                "coalesce" => args.Aggregate(ExprType.Null, (a, t) => Unify(a, t) ?? a),
                _ => ResultOf(o.Op, ExprType.Null),
            };
        }

        private static ExprType ResultOf(string op, ExprType fallback) => op switch
        {
            "and" or "or" or "not" or "eq" or "ne" or "gt" or "gte" or "lt" or "lte" or "in" or "isEmpty" or "matches" => ExprType.Bool,
            "concat" or "upper" or "lower" or "trim" => ExprType.Text,
            "len" or "daysBetween" => ExprType.Number,
            "today" or "addDays" => ExprType.Date,
            _ => fallback,
        };

        private static bool Comparable(ExprType a, ExprType b) =>
            a != ExprType.List && b != ExprType.List && (a == ExprType.Null || b == ExprType.Null || a == b
            || (TextLike(a) && TextLike(b)));

        private static ExprType? Unify(ExprType a, ExprType b)
        {
            if (a == ExprType.Null) return b;
            if (b == ExprType.Null || a == b) return a;
            return TextLike(a) && TextLike(b) ? ExprType.Text : null;
        }
    }
}
