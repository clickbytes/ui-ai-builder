using System.Reflection;
using System.Text.Json;
using Alive.Core.Forms;

namespace Alive.Crm.App;

/// <summary>
/// The forms each user starts with (data in starter-forms.json, reviewed like code): "Kontakt z adresem" on the
/// customers' row ⋯ menu and "Szybkie dodanie klienta" above the customers list. Saved as the user's own forms for
/// roles the form is valid for.
/// </summary>
public static class StarterForms
{
    public static readonly IReadOnlyList<FormSpec> All = Load();

    private static List<FormSpec> Load()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Alive.Crm.starter-forms.json")
            ?? throw new InvalidOperationException("embedded starter-forms.json missing");
        return JsonSerializer.Deserialize<List<FormSpec>>(s, FormSpec.Json) ?? throw new InvalidDataException("starter-forms.json is empty");
    }
}
