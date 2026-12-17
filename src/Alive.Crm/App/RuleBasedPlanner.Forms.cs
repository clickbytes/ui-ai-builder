using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Anchors;
using Alive.Core.Forms;
using Alive.Core.Planning;

namespace Alive.Crm.App;

/// <summary>
/// The rule-based planner's forms: deterministic form plans for the demo sentences (customers: "edytuj kontakt z adresem,
/// adres do faktur tylko dla firm", "szybkie dodanie klienta z kontaktem, NIP wymagany dla firm" and English equivalents)
/// and paste-and-fill by patterns (e-mail, phone, postal code, NIP, street, name, company). No network, no model: text
/// in the pasted note is only ever matched against patterns, never obeyed. Output is untrusted like any other plan.
/// </summary>
public sealed partial class RuleBasedPlanner : IFormPlanner, IFormFieldFiller
{
    // ---------- form plan ----------

    public Task<JsonElement> PlanFormAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<CommandInfo> commands, FormPlanContext place, CancellationToken ct = default)
    {
        if (place.Entity != "customers") return Task.FromResult(Generic(catalog, place, ctx));
        var t = Normalize(intent);
        var create = !place.Edit;
        var alternative = Has(t, "alternatyw", "alternative", "dodatkow", "additional");
        var contact = Has(t, "kontakt", "contact", "osob", "person", "przedstawiciel");
        var billing = Has(t, "faktur", "billing", "invoice");
        var address = billing || alternative || Has(t, "adres", "address");
        var companiesOnly = billing && Has(t, "firm", "compan", "business");
        var nip = Has(t, "nip", "tax id", "taxid", "vat");
        var nipRequired = nip && Has(t, "wymagan", "required", "obowiaz", "mandatory");
        var nipRule = nipRequired ? Company() : null;

        JsonObject Ref(string path) => new() { ["ref"] = path };
        JsonObject Lit(JsonNode? v) => new() { ["lit"] = v };
        JsonObject Company() => new() { ["op"] = "eq", ["args"] = new JsonArray(Ref("root.kind"), Lit("company")) };
        JsonObject Field(string name, JsonObject? extra = null)
        {
            var f = new JsonObject { ["field"] = name };
            if (extra is not null) foreach (var (k, v) in extra.ToList()) { extra.Remove(k); f[k] = v; }
            return f;
        }
        JsonObject Rule(string rule) => new() { ["validate"] = new JsonArray(new JsonObject { ["rule"] = rule }) };
        JsonObject Section(string id, string pl, string en, string part, JsonArray fields, JsonNode? visible = null)
        {
            var s = new JsonObject { ["id"] = id, ["title"] = pl, ["titleEn"] = en, ["part"] = part, ["columns"] = 2 };
            if (visible is not null) s["visibleWhen"] = visible;
            s["fields"] = fields;
            return s;
        }

        var parts = new JsonArray();
        var sections = new JsonArray();
        var rootFields = new JsonArray();
        rootFields.Add(Field("name", create ? new JsonObject { ["requiredWhen"] = Lit(true) } : null));
        rootFields.Add(Field("kind", create ? new JsonObject { ["default"] = Lit("company") } : null));
        if (nip || create)
        {
            var tax = new JsonObject { ["visibleWhen"] = Company(), ["validate"] = new JsonArray(new JsonObject { ["rule"] = "taxIdPL" }) };
            if (nipRule is not null) tax["requiredWhen"] = nipRule;
            rootFields.Add(Field("taxId", tax));
        }
        if (create)
        {
            rootFields.Add(Field("industry", new JsonObject { ["requiredWhen"] = Lit(true) }));
            rootFields.Add(address
                ? Field("city", new JsonObject { ["compute"] = Ref("address.city") })
                : Field("city", new JsonObject { ["requiredWhen"] = Lit(true) }));
        }
        sections.Add(Section("root", "Klient", "Customer", "root", rootFields));

        if (contact)
        {
            var cp = new JsonObject { ["name"] = "contact", ["via"] = "contacts", ["kind"] = "one", ["create"] = create };
            if (!create) cp["pick"] = new JsonObject { ["field"] = "isPrimary", ["value"] = true };
            parts.Add(cp);
            var fields = new JsonArray
            {
                Field("fullName", create ? new JsonObject { ["requiredWhen"] = Lit(true) } : null),
                Field("email", Rule("email")),
                Field("phone", create ? Rule("phone") : null),
            };
            if (!create) fields.Add(Field("mobilePhone"));
            sections.Add(Section("contact", "Kontakt", "Contact", "contact", fields));
        }
        if (address)
        {
            var ap = new JsonObject
            {
                ["name"] = "address", ["via"] = "addresses", ["kind"] = "one", ["create"] = create || alternative,
                ["pick"] = new JsonObject { ["field"] = "kind", ["value"] = alternative ? "alternative" : "correspondence" },
            };
            parts.Add(ap);
            sections.Add(Section("address", alternative ? "Adres alternatywny" : "Adres korespondencyjny",
                alternative ? "Alternative address" : "Correspondence address", "address", new JsonArray
            {
                Field("street"), Field("postalCode", Rule("postalCodePL")), Field("city"),
            }));
        }
        if (billing)
        {
            parts.Add(new JsonObject
            {
                ["name"] = "billing", ["via"] = "addresses", ["kind"] = "one", ["create"] = true,
                ["pick"] = new JsonObject { ["field"] = "kind", ["value"] = "billing" },
            });
            sections.Add(Section("billing", "Adres do faktur", "Billing address", "billing", new JsonArray
            {
                Field("street"), Field("postalCode", Rule("postalCodePL")), Field("city"),
            }, companiesOnly ? Company() : null));
        }

        var cmds = new JsonArray();
        CommandInfo? Find(string name) => commands.FirstOrDefault(c => c.Name == name);
        if (Find("lookupPostalCode") is { } lookup && lookup.Args.ContainsKey("code"))
            foreach (var part in new[] { address ? "address" : null, billing ? "billing" : null }.OfType<string>())
                cmds.Add(new JsonObject
                {
                    ["name"] = "lookupPostalCode", ["on"] = "change", ["field"] = $"{part}.postalCode",
                    ["args"] = new JsonObject { ["code"] = Ref($"{part}.postalCode") },
                    ["into"] = new JsonObject { [$"{part}.city"] = "city" },
                });
        if (contact && Find("checkDuplicates") is { } dup)
        {
            var args = new JsonObject();
            if (dup.Args.ContainsKey("email")) args["email"] = Ref("contact.email");
            if (dup.Args.ContainsKey("phone")) args["phone"] = Ref("contact.phone");
            if (!create && dup.Args.ContainsKey("excludeId")) args["excludeId"] = Ref("contact.id");
            cmds.Add(new JsonObject { ["name"] = "checkDuplicates", ["on"] = "change", ["field"] = "contact.email", ["args"] = args, ["into"] = new JsonObject() });
        }

        var title = create ? "Szybkie dodanie klienta" : alternative ? "Adres alternatywny" : contact || address ? "Kontakt z adresem" : "Edycja klienta";
        var titleEn = create ? "Quick add customer" : alternative ? "Alternative address" : contact || address ? "Contact with address" : "Edit customer";
        var spec = new JsonObject
        {
            ["title"] = title, ["titleEn"] = titleEn, ["icon"] = create ? "people" : "edit",
            ["mode"] = create ? FormModes.Create : FormModes.Edit,
            ["root"] = new JsonObject { ["entity"] = place.Entity },
            ["parts"] = parts, ["sections"] = sections, ["checks"] = new JsonArray(), ["commands"] = cmds,
        };
        return Task.FromResult(JsonSerializer.SerializeToElement(spec));
    }

    private static string Localize(UserContext ctx, string pl, string en) => ctx.English ? en : pl;

    /// <summary>
    /// Any other entity: one section with the root's fields from the catalog (masked ones left out); a create form requires
    /// the enums and the first text field. Lookups stay in (the dialog shows a search box for them).
    /// </summary>
    private static JsonElement Generic(CatalogView catalog, FormPlanContext place, UserContext ctx)
    {
        var root = catalog.Entities.FirstOrDefault(e => e.Name == place.Entity)
            ?? throw new PlannerRefusedException(Localize(ctx, "tej encji nie ma w katalogu", "this entity is not in the catalog"));
        var firstText = root.Fields.FirstOrDefault(f => f.Type == "text" && !f.Masked)?.Path;
        var fields = new JsonArray();
        foreach (var f in root.Fields.Where(f => !f.Masked).Take(12))
        {
            var field = new JsonObject { ["field"] = f.Path };
            if (!place.Edit && (f.Type == "enum" || f.Path == firstText)) field["requiredWhen"] = new JsonObject { ["lit"] = true };
            fields.Add(field);
        }
        var spec = new JsonObject
        {
            ["title"] = place.Edit ? $"Edycja: {root.Label}" : $"Nowy: {root.Label}",
            ["icon"] = "edit",
            ["mode"] = place.Edit ? FormModes.Edit : FormModes.Create,
            ["root"] = new JsonObject { ["entity"] = place.Entity },
            ["parts"] = new JsonArray(),
            ["sections"] = new JsonArray(new JsonObject
            {
                ["id"] = "main", ["title"] = root.Label, ["part"] = "root", ["columns"] = fields.Count > 4 ? 2 : 1, ["fields"] = fields,
            }),
            ["checks"] = new JsonArray(), ["commands"] = new JsonArray(),
        };
        return JsonSerializer.SerializeToElement(spec);
    }

    // ---------- paste and fill ----------

    public Task<IReadOnlyDictionary<string, string>> FillAsync(string text, FormSpec form, UserContext ctx, CancellationToken ct = default) =>
        FillAsync(text, form.Sections.SelectMany(s => s.Fields.Select(f => new FillField($"{s.Part}.{f.Field}", f.Label ?? f.Field, "text", null))).ToList(), form, ctx, ct);

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?i)\b(?:NIP|VAT(?:\s*ID)?|tax\s*id)\s*[:.]?\s*(?:PL)?\s*(\d[\d \-]{8,14}\d)")]
    private static partial Regex NipPattern();

    [GeneratedRegex(@"\b(\d{2}-\d{3})\b[ \t]+(\p{L}[\p{L} \t.\-]*)")]
    private static partial Regex PostalPattern();

    [GeneratedRegex(@"(?i)\b(tel(?:efon)?\.?|phone|mobile|mob\.?|kom(?:\.|órkowy|orkowy)?|cell)\s*:?\s*(\+?\d[\d \-().]{7,}\d)")]
    private static partial Regex LabelledPhonePattern();

    [GeneratedRegex(@"(?<![\d-])(?:\+?\d{2}[ -]?)?\d{3}[ -]?\d{3}[ -]?\d{3}(?![\d-])")]
    private static partial Regex BarePhonePattern();

    [GeneratedRegex(@"(?i)^(ul\.|ulica|al\.|aleje|aleja|pl\.|plac|os\.|osiedle)\s*\S.*\d")]
    private static partial Regex StreetPattern();

    [GeneratedRegex(@"(?i)^(pozdrawiam|z powa[zż]aniem|z wyrazami szacunku|serdecznie|best regards|kind regards|regards|sincerely|thanks|thank you|cheers)\b[ \t]*")]
    private static partial Regex ClosingPattern();

    [GeneratedRegex(@"(?i)\b(kierownik|dyrektor|manager|director|specjalista|prezes|head of|owner|ceo|buyer|kupiec|handlowiec|asystent|koordynator|wła[sś]ciciel|lead|sales|zakup|purchasing)\b")]
    private static partial Regex JobPattern();

    [GeneratedRegex(@"^\p{Lu}\p{L}+(?:-\p{Lu}\p{L}+)?(?: \p{Lu}\p{L}+(?:-\p{Lu}\p{L}+)?){1,3}$")]
    private static partial Regex PersonPattern();

    public Task<IReadOnlyDictionary<string, string>> FillAsync(string text, IReadOnlyList<FillField> fields, FormSpec form,
        UserContext ctx, CancellationToken ct = default)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);

        // The first field called <name>, preferring the given parts; billing/delivery-like parts only when nothing else fits.
        string? PathOf(string name, params string[] prefer)
        {
            var candidates = fields.Where(f => f.Path.EndsWith("." + name, StringComparison.Ordinal)).Select(f => f.Path).ToList();
            if (candidates.Count == 0) return null;
            string Part(string p) => p[..p.IndexOf('.')];
            bool Secondary(string p) => Part(p).Contains("billing", StringComparison.OrdinalIgnoreCase) || Part(p).Contains("deliver", StringComparison.OrdinalIgnoreCase);
            return candidates.OrderBy(p => Secondary(p) ? 1 : 0)
                .ThenBy(p => Array.IndexOf(prefer, Part(p)) is var i and >= 0 ? i : prefer.Length).First();
        }
        void Put(string? path, string? value)
        {
            if (path is null || string.IsNullOrWhiteSpace(value) || found.ContainsKey(path)) return;
            found[path] = value.Trim();
        }

        var email = EmailPattern().Match(text);
        if (email.Success) Put(PathOf("email", "contact"), email.Value);

        var nip = NipPattern().Match(text);
        var digits = nip.Success ? new string(nip.Groups[1].Value.Where(char.IsDigit).ToArray()) : "";
        if (digits.Length == 10) Put(PathOf("taxId", "root"), digits);

        var postal = PostalPattern().Match(text);
        if (postal.Success)
        {
            Put(PathOf("postalCode", "address"), postal.Groups[1].Value);
            Put(PathOf("city", "address"), postal.Groups[2].Value.Trim().TrimEnd('.', '-', ' '));
        }

        var rest = nip.Success ? text.Replace(nip.Value, " ") : text;
        var labelled = false;
        foreach (Match m in LabelledPhonePattern().Matches(rest))
        {
            labelled = true;
            var mobile = Regex.IsMatch(m.Groups[1].Value, @"(?i)^(mobile|mob|kom|cell)");
            var number = m.Groups[2].Value.Trim(' ', '-', '.', '(', ')');
            Put(mobile ? PathOf("mobilePhone", "contact") ?? PathOf("phone", "contact") : PathOf("phone", "contact"), number);
        }
        if (!labelled && BarePhonePattern().Match(PostalPattern().Replace(rest, " ")) is { Success: true } bare)
            Put(PathOf("phone", "contact"), bare.Value);

        // Segments: lines and comma/semicolon parts.
        var segments = Regex.Split(text, @"[\r\n;,]+").Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        foreach (var s in segments.Where(s => StreetPattern().IsMatch(s)).Take(1)) Put(PathOf("street", "address"), s);

        bool Plain(string s) => !EmailPattern().IsMatch(s) && !PostalPattern().IsMatch(s) && !LabelledPhonePattern().IsMatch(s)
            && !NipPattern().IsMatch(s) && !StreetPattern().IsMatch(s) && !s.Any(char.IsDigit);
        var nameAt = -1;
        for (var i = 0; i < segments.Count && nameAt < 0; i++)
        {
            var closing = ClosingPattern().Match(segments[i]);
            var candidate = closing.Success ? segments[i][closing.Length..].Trim() : null;
            if (!string.IsNullOrEmpty(candidate)) { if (PersonPattern().IsMatch(candidate) && !JobPattern().IsMatch(candidate)) { nameAt = i; segments[i] = candidate; } }
            else if (closing.Success && i + 1 < segments.Count && Plain(segments[i + 1]) && PersonPattern().IsMatch(segments[i + 1])) nameAt = ++i;
        }
        if (nameAt < 0)
            nameAt = segments.FindIndex(s => Plain(s) && PersonPattern().IsMatch(s) && !JobPattern().IsMatch(s));
        if (nameAt >= 0)
        {
            Put(PathOf("fullName", "contact"), segments[nameAt]);
            if (form.Mode == FormModes.Create)
            {
                var company = segments.Skip(nameAt + 1).FirstOrDefault(s => Plain(s) && !JobPattern().IsMatch(s) && !ClosingPattern().IsMatch(s));
                Put(PathOf("name", "root"), company);
            }
        }
        return Task.FromResult<IReadOnlyDictionary<string, string>>(found);
    }
}
