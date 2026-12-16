using System.Globalization;
using Alive.Core.Access;

namespace Alive.Core.Forms;

/// <summary>
/// The named rules (<see cref="FormRules.All"/>) and the small text/date helpers the evaluator shares. Everything
/// here is mirrored line by line in frontends/js/forms-expr.js: change both or neither. No regular expressions
/// (their \d, $ and case rules differ between .NET and JS), only explicit character tests.
/// </summary>
public static class ExprRules
{
    /// <summary>
    /// Applies a named rule. A null value (or null date for <c>dateOrder</c>) passes: emptiness is requiredWhen's job.
    /// A value of the wrong kind (not a string) fails. <paramref name="other"/> is the second date of <c>dateOrder</c>.
    /// </summary>
    public static bool Matches(string rule, object? value, object? other = null)
    {
        if (rule == FormRules.DateOrder)
        {
            if (value is null || other is null) return true;
            return value is string a && other is string b && ParseDate(a) is not null && ParseDate(b) is not null
                && string.CompareOrdinal(a, b) <= 0;
        }
        if (value is null) return true;
        if (value is not string s) return false;
        return rule switch
        {
            FormRules.Email => Email(s),
            FormRules.PostalCodePL => PostalCode(s),
            FormRules.Phone => Phone(s),
            FormRules.TaxIdPL => TaxId(s),
            _ => false,
        };
    }

    /// <summary>Default message for a failed named rule, Polish or English.</summary>
    public static string Message(string rule, UserContext? ctx)
    {
        var en = ctx?.English == true;
        return rule switch
        {
            FormRules.Email => en ? "Invalid e-mail address" : "Nieprawidłowy adres e-mail",
            FormRules.PostalCodePL => en ? "Postal code in the format 00-000" : "Kod pocztowy w formacie 00-000",
            FormRules.Phone => en ? "Phone number: 9 digits, optionally with +48" : "Numer telefonu: 9 cyfr, opcjonalnie z +48",
            FormRules.TaxIdPL => en ? "Invalid tax ID (NIP)" : "Nieprawidłowy NIP",
            FormRules.DateOrder => en ? "The start date cannot be later than the end date" : "Data początkowa nie może być późniejsza niż końcowa",
            _ => en ? "Invalid value" : "Nieprawidłowa wartość",
        };
    }

    // one @, non-empty local part, domain with a dot inside it (not first/last, no "..") , no whitespace, at most 254 chars
    private static bool Email(string s)
    {
        if (s.Length == 0 || s.Length > 254) return false;
        var at = -1;
        for (var i = 0; i < s.Length; i++)
        {
            if (IsSpace(s[i])) return false;
            if (s[i] == '@') { if (at >= 0) return false; at = i; }
        }
        if (at <= 0) return false;
        var domain = s[(at + 1)..];
        if (domain.Length < 3 || domain[0] == '.' || domain[^1] == '.' || domain.Contains("..", StringComparison.Ordinal)) return false;
        return domain.Contains('.');
    }

    private static bool PostalCode(string s) =>
        s.Length == 6 && Digit(s[0]) && Digit(s[1]) && s[2] == '-' && Digit(s[3]) && Digit(s[4]) && Digit(s[5]);

    // spaces and dashes removed; optional +48; then exactly 9 digits
    private static bool Phone(string s)
    {
        var t = s.Replace(" ", "").Replace("-", "");
        if (t.StartsWith("+48", StringComparison.Ordinal)) t = t[3..];
        return t.Length == 9 && t.All(Digit);
    }

    // dashes removed; 10 digits; weights 6 5 7 2 3 4 5 6 7; sum mod 11 equals the last digit; remainder 10 is invalid
    private static bool TaxId(string s)
    {
        var t = s.Replace("-", "");
        if (t.Length != 10 || !t.All(Digit)) return false;
        int[] w = [6, 5, 7, 2, 3, 4, 5, 6, 7];
        var sum = 0;
        for (var i = 0; i < 9; i++) sum += w[i] * (t[i] - '0');
        var r = sum % 11;
        return r != 10 && r == t[9] - '0';
    }

    // ---------- shared helpers ----------

    public static bool Digit(char c) => c is >= '0' and <= '9';

    /// <summary>The whitespace set used by trim and the e-mail rule (same in JS): ASCII controls 9-13, space, NBSP, U+1680, U+2000-200A, U+2028/9, U+202F, U+205F, U+3000.</summary>
    public static bool IsSpace(char c) =>
        c is (>= '\t' and <= '\r') or ' ' or '\u00A0' or '\u1680' or (>= '\u2000' and <= '\u200A')
            or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000';

    public static string Trim(string s)
    {
        var a = 0;
        var b = s.Length;
        while (a < b && IsSpace(s[a])) a++;
        while (b > a && IsSpace(s[b - 1])) b--;
        return s[a..b];
    }

    /// <summary>"YYYY-MM-DD" with a real calendar date (year 1-9999), else null.</summary>
    public static DateOnly? ParseDate(string s)
    {
        if (s.Length != 10 || s[4] != '-' || s[7] != '-') return null;
        for (var i = 0; i < 10; i++)
            if (i != 4 && i != 7 && !Digit(s[i])) return null;
        var y = int.Parse(s.AsSpan(0, 4), CultureInfo.InvariantCulture);
        var m = int.Parse(s.AsSpan(5, 2), CultureInfo.InvariantCulture);
        var d = int.Parse(s.AsSpan(8, 2), CultureInfo.InvariantCulture);
        if (y < 1 || m < 1 || m > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return null;
        return new DateOnly(y, m, d);
    }

    public static string FormatDate(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// Number text exactly as JavaScript's Number.prototype.toString: the shortest round-trip digits (the same in .NET
    /// and JS), laid out by the ECMAScript rules (fixed notation for 1e-7 &lt; |d| &lt; 1e21, else "1.5e+21" / "1e-7").
    /// </summary>
    public static string FormatNumber(double d)
    {
        if (d == 0) return "0";
        var r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture); // e.g. "123.45", "1E-06", "1.2345678901234568E+20"
        var e = r.IndexOfAny(['E', 'e']);
        var exp = e < 0 ? 0 : int.Parse(r[(e + 1)..], CultureInfo.InvariantCulture);
        var mant = e < 0 ? r : r[..e];
        var dot = mant.IndexOf('.');
        var raw = dot < 0 ? mant : mant.Remove(dot, 1);
        var lead = raw.Length - raw.TrimStart('0').Length;
        // value = 0.d1d2…dk × 10^n
        var n = (dot < 0 ? mant.Length : dot) - lead + exp;
        var digits = raw.TrimStart('0').TrimEnd('0');
        if (digits.Length == 0) return "0";
        var k = digits.Length;
        string text;
        if (k <= n && n <= 21) text = digits + new string('0', n - k);
        else if (0 < n && n <= 21) text = digits[..n] + "." + digits[n..];
        else if (-6 < n && n <= 0) text = "0." + new string('0', -n) + digits;
        else
        {
            var e10 = n - 1;
            text = digits[..1] + (k > 1 ? "." + digits[1..] : "") + "e" + (e10 >= 0 ? "+" : "-") + Math.Abs(e10).ToString(CultureInfo.InvariantCulture);
        }
        return d < 0 ? "-" + text : text;
    }

    /// <summary>
    /// Case mapping identical in C# and JS: only characters up to U+024F (Latin, Polish letters included) change, by
    /// simple one-to-one mapping, except "ı" and "ƛ" where .NET and JS disagree; everything else is kept as is.
    /// </summary>
    public static string Upper(string s) => MapCase(s, char.ToUpperInvariant);

    public static string Lower(string s) => MapCase(s, char.ToLowerInvariant);

    private static string MapCase(string s, Func<char, char> map) =>
        string.Create(s.Length, s, (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var c = src[i];
                span[i] = c <= '\u024F' && c != '\u0131' && c != '\u019B' ? map(c) : c;
            }
        });
}
