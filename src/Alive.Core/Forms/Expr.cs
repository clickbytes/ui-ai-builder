using System.Globalization;
using System.Text.Json;
using Alive.Core.Access;

namespace Alive.Core.Forms;

// The forms expression language (N2 of docs/FORMS-PLAN.md). Three files here, one in the browser:
//   Expr.cs      AST + parser from JSON (limits FormLimits.ExprDepth / ExprNodes / ExprString)
//   ExprTypes.cs type-check over the form's parts and the DataSchema
//   ExprEval.cs  evaluator (+ ExprRules.cs: the named rules)
//   frontends/js/forms-expr.js  the same parser, evaluator and rules; the SERVER is the authority.
//
// Runtime values are plain CLR objects, identical in meaning to JS: null, string, double, bool, IReadOnlyList<object?>.
// Dates are "YYYY-MM-DD" strings. Parse messages are Polish, or English when UserContext.English.

/// <summary>A problem found while parsing or type-checking an expression. <see cref="Path"/> is relative to the expression, e.g. <c>args[1].args[0]</c> ("" = the root node).</summary>
public sealed record ExprError(string Path, string Message);

/// <summary>An expression node. Immutable.</summary>
public abstract record Expr;

/// <summary>A literal: null, string, double, bool or an array (IReadOnlyList) of those scalars.</summary>
public sealed record LitExpr(object? Value) : Expr;

/// <summary><c>part.field</c>; <see cref="Part"/> is <c>root</c> or a form part name.</summary>
public sealed record RefExpr(string Part, string Field) : Expr;

/// <summary>An operator application. <see cref="Rule"/> is set for <c>matches</c> only.</summary>
public sealed record OpExpr(string Op, IReadOnlyList<Expr> Args, string? Rule = null) : Expr;

public static class ExprParser
{
    /// <summary>Longest array literal (additional to the contract limits).</summary>
    public const int MaxArray = 50;

    /// <summary>Parses the JSON AST. Returns (null, errors) when anything is wrong; (expr, empty) otherwise.</summary>
    public static (Expr? Expr, IReadOnlyList<ExprError> Errors) Parse(JsonElement json, UserContext? ctx = null)
    {
        var p = new Parser(ctx?.English == true);
        var e = p.Node(json, 1, "");
        return p.Errors.Count == 0 ? (e, p.Errors) : (null, p.Errors);
    }

    private sealed class Parser(bool en)
    {
        public readonly List<ExprError> Errors = [];
        private int _nodes;

        private void Err(string path, string pl, string english) => Errors.Add(new ExprError(path, en ? english : pl));

        public Expr? Node(JsonElement j, int depth, string path)
        {
            if (++_nodes == FormLimits.ExprNodes + 1)
                Err(path, $"wyrażenie ma więcej niż {FormLimits.ExprNodes} węzłów", $"expression has more than {FormLimits.ExprNodes} nodes");
            if (_nodes > FormLimits.ExprNodes) return null;
            if (depth > FormLimits.ExprDepth)
            {
                Err(path, $"zagnieżdżenie głębsze niż {FormLimits.ExprDepth}", $"nesting deeper than {FormLimits.ExprDepth}");
                return null;
            }
            if (j.ValueKind != JsonValueKind.Object)
            {
                Err(path, "węzeł musi być obiektem", "node must be an object");
                return null;
            }

            string? kind = null;
            var bad = false;
            foreach (var prop in j.EnumerateObject())
            {
                var n = prop.Name;
                if (n is "lit" or "ref" or "op")
                {
                    if (kind is not null) { Err(path, "węzeł musi mieć dokładnie jedno z: lit, ref, op", "node needs exactly one of lit, ref, op"); return null; }
                    kind = n;
                }
                else if (n is "args" or "rule") { }
                else { Err(path, $"nieznany klucz '{n}'", $"unknown key '{n}'"); bad = true; }
            }
            if (kind is null) { Err(path, "węzeł musi mieć dokładnie jedno z: lit, ref, op", "node needs exactly one of lit, ref, op"); return null; }
            if (bad) return null;

            var hasArgs = j.TryGetProperty("args", out var args);
            var hasRule = j.TryGetProperty("rule", out var rule);
            if (kind != "op" && (hasArgs || hasRule))
            {
                Err(path, $"'{(hasArgs ? "args" : "rule")}' jest dozwolone tylko przy op", $"'{(hasArgs ? "args" : "rule")}' is only allowed with op");
                return null;
            }

            if (kind == "lit") return Lit(j.GetProperty("lit"), path);
            if (kind == "ref") return Ref(j.GetProperty("ref"), path);
            return Op(j.GetProperty("op"), hasArgs, args, hasRule, rule, depth, path);
        }

        private Expr? Lit(JsonElement v, string path)
        {
            if (v.ValueKind == JsonValueKind.Array)
            {
                if (v.GetArrayLength() > MaxArray)
                {
                    Err(path, $"literał tablicowy ma więcej niż {MaxArray} elementów", $"array literal has more than {MaxArray} elements");
                    return null;
                }
                var items = new List<object?>();
                foreach (var x in v.EnumerateArray())
                {
                    if (!Scalar(x, path, out var s)) return null;
                    items.Add(s);
                }
                return new LitExpr(items);
            }
            return Scalar(v, path, out var val) ? new LitExpr(val) : null;
        }

        private bool Scalar(JsonElement v, string path, out object? val)
        {
            val = null;
            switch (v.ValueKind)
            {
                case JsonValueKind.Null: return true;
                case JsonValueKind.True: val = true; return true;
                case JsonValueKind.False: val = false; return true;
                case JsonValueKind.Number:
                    if (!v.TryGetDouble(out var d) || double.IsNaN(d) || double.IsInfinity(d)) break;
                    val = d; return true;
                case JsonValueKind.String:
                    var s = v.GetString()!;
                    if (s.Length > FormLimits.ExprString)
                    {
                        Err(path, $"tekst dłuższy niż {FormLimits.ExprString} znaków", $"text longer than {FormLimits.ExprString} characters");
                        return false;
                    }
                    val = s; return true;
            }
            Err(path, "lit musi być tekstem, liczbą, wartością logiczną, null lub tablicą takich wartości",
                "lit must be a string, number, boolean, null or an array of those");
            return false;
        }

        private Expr? Ref(JsonElement v, string path)
        {
            var s = v.ValueKind == JsonValueKind.String ? v.GetString()! : null;
            if (s is not null && s.Length > FormLimits.ExprString)
            {
                Err(path, $"tekst dłuższy niż {FormLimits.ExprString} znaków", $"text longer than {FormLimits.ExprString} characters");
                return null;
            }
            var dot = s?.IndexOf('.') ?? -1;
            if (s is null || dot <= 0 || dot == s.Length - 1 || s.IndexOf('.', dot + 1) >= 0 || !s.All(c => c == '.' || IsIdent(c)))
            {
                Err(path, "ref musi mieć postać część.pole", "ref must look like part.field");
                return null;
            }
            return new RefExpr(s[..dot], s[(dot + 1)..]);
        }

        private static bool IsIdent(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';

        private Expr? Op(JsonElement opEl, bool hasArgs, JsonElement args, bool hasRule, JsonElement ruleEl, int depth, string path)
        {
            var op = opEl.ValueKind == JsonValueKind.String ? opEl.GetString()! : null;
            if (op is null || Array.IndexOf(FormExpr.Ops, op) < 0)
            {
                var shown = op ?? opEl.GetRawText();
                if (shown.Length > 40) shown = shown[..40];
                Err(path, $"nieznany operator '{shown}'", $"unknown operator '{shown}'");
                return null;
            }

            string? rule = null;
            if (hasRule)
            {
                if (op != "matches") { Err(path, "'rule' jest dozwolone tylko przy matches", "'rule' is only allowed with matches"); return null; }
                rule = ruleEl.ValueKind == JsonValueKind.String ? ruleEl.GetString() : null;
                if (rule is null || Array.IndexOf(FormRules.All, rule) < 0)
                {
                    var shown = rule ?? ruleEl.GetRawText();
                    if (shown.Length > 40) shown = shown[..40];
                    Err(path, $"nieznana reguła '{shown}'", $"unknown rule '{shown}'");
                    return null;
                }
            }
            else if (op == "matches")
            {
                Err(path, "matches wymaga 'rule'", "matches needs 'rule'");
                return null;
            }

            var list = new List<Expr>();
            if (hasArgs)
            {
                if (args.ValueKind != JsonValueKind.Array) { Err(path, "args musi być tablicą", "args must be an array"); return null; }
                var i = 0;
                var ok = true;
                foreach (var a in args.EnumerateArray())
                {
                    var child = Node(a, depth + 1, Join(path, $"args[{i++}]"));
                    if (child is null) ok = false; else list.Add(child);
                }
                if (!ok) return null;
            }
            return new OpExpr(op, list, rule);
        }

        private static string Join(string path, string next) => path.Length == 0 ? next : path + "." + next;
    }
}
