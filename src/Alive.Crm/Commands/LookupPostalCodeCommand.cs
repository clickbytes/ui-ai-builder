using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Forms;
using Alive.Core.Text;

namespace Alive.Crm.Commands;

/// <summary>City of a Polish postal code, from a fixed table of 30 codes. Pure: no data is read.</summary>
public sealed class LookupPostalCodeCommand(AccessPolicy acl) : ICommandDefinition
{
    private static readonly IReadOnlyDictionary<string, string> Cities = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["00-001"] = "Warszawa", ["00-950"] = "Warszawa", ["02-495"] = "Warszawa",
        ["30-001"] = "Kraków", ["31-042"] = "Kraków",
        ["50-001"] = "Wrocław", ["53-611"] = "Wrocław",
        ["60-001"] = "Poznań", ["61-131"] = "Poznań",
        ["80-001"] = "Gdańsk", ["80-831"] = "Gdańsk",
        ["81-301"] = "Gdynia",
        ["90-001"] = "Łódź", ["91-473"] = "Łódź",
        ["20-001"] = "Lublin",
        ["40-001"] = "Katowice", ["40-086"] = "Katowice",
        ["15-001"] = "Białystok",
        ["70-001"] = "Szczecin",
        ["85-001"] = "Bydgoszcz",
        ["87-100"] = "Toruń",
        ["25-001"] = "Kielce",
        ["35-001"] = "Rzeszów",
        ["10-001"] = "Olsztyn",
        ["45-001"] = "Opole",
        ["65-001"] = "Zielona Góra",
        ["26-600"] = "Radom",
        ["42-200"] = "Częstochowa",
        ["43-300"] = "Bielsko-Biała",
        ["33-100"] = "Tarnów",
    };

    public string Name => "lookupPostalCode";

    public string Description => "Miasto dla polskiego kodu pocztowego (XX-XXX) z tablicy 30 kodów; bez zmiany danych.";

    public string Label(UserContext ctx) => Localizer.Pick(ctx, "Miasto z kodu pocztowego", "City from postal code");

    public IReadOnlyDictionary<string, string> Args { get; } = new Dictionary<string, string> { ["code"] = "text" };

    public IReadOnlyList<string> Results { get; } = ["city"];

    public Task<CommandResult> RunAsync(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx, CancellationToken ct = default) =>
        Task.Run(() => Run(args, ctx), ct);

    private CommandResult Run(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx)
    {
        CommandGuard.Require(acl, ctx, Name);

        var raw = CommandArgs.Text(args, "code");
        if (string.IsNullOrWhiteSpace(raw)) return CommandResult.Nothing;

        // "00-950", "00950" and "00 950" are the same code; anything that is not five digits is unknown.
        var digits = CommandArgs.Digits(raw);
        var code = digits.Length == 5 ? $"{digits[..2]}-{digits[2..]}" : raw.Trim();
        if (!Cities.TryGetValue(code, out var city))
            return new CommandResult
            {
                Warnings = [Localizer.Pick(ctx, $"nie znam tego kodu ({raw.Trim()})", $"unknown postal code ({raw.Trim()})")],
            };

        return new CommandResult
        {
            Set = new Dictionary<string, JsonElement?> { ["city"] = JsonSerializer.SerializeToElement(city) },
        };
    }
}
