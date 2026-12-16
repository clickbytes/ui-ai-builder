using System.Text.Json;
using Alive.Core.Planning;
using Alive.Copilot;
using Alive.Crm.App;
using Alive.Server;
using Anthropic;

// Launcher: picks the frontend (and the planner) and starts the application.
//   Alive.Launcher [--frontend js|blazor] [--planner rules|claude] [--model <id>] [--urls http://localhost:5080]

var argsMap = ParseArgs(args);
var frontendsDir = Path.Combine(AppContext.BaseDirectory, "frontends");
var frontends = DiscoverFrontends(frontendsDir);

var frontend = argsMap.GetValueOrDefault("frontend") ?? Choose(
    "Wybierz frontend:",
    frontends.Select(f => (f.Name, f.Ready ? f.Label : $"{f.Label} (jeszcze niedostępny)")).ToList());
var chosen = frontends.FirstOrDefault(f => f.Name == frontend);
if (chosen is null) { Console.Error.WriteLine($"Nieznany frontend '{frontend}'."); return 1; }
if (!chosen.Ready) { Console.Error.WriteLine($"Frontend '{chosen.Label}' nie jest jeszcze gotowy."); return 1; }

var plannerName = argsMap.GetValueOrDefault("planner")
    ?? (Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 } ? "claude" : null)
    ?? Choose("Wybierz copilota:", [("rules", "regułowy (offline, słowa kluczowe)"), ("claude", "Claude (wymaga ANTHROPIC_API_KEY albo `ant auth login`)")]);
IViewPlanner planner = plannerName switch
{
    "claude" => new ClaudePlanner(new AnthropicClient(), argsMap.GetValueOrDefault("model") ?? Environment.GetEnvironmentVariable("ALIVE_MODEL") ?? ClaudePlanner.DefaultModel),
    _ => new RuleBasedPlanner(),
};

var urls = argsMap.GetValueOrDefault("urls") ?? "http://localhost:5080";
var app = AliveServer.Build(new AliveOptions
{
    FrontendPath = chosen.Path,
    FrontendName = chosen.Name,
    Urls = urls,
    Planner = planner,
    ViewsFile = Path.Combine(AppContext.BaseDirectory, "data", "views.json"),
});
Console.WriteLine($"Alive micro-CRM: {urls}  (frontend: {chosen.Label}, copilot: {planner.Name})");
await app.RunAsync();
return 0;

static Dictionary<string, string> ParseArgs(string[] args)
{
    var map = new Dictionary<string, string>();
    for (var i = 0; i < args.Length; i++)
        if (args[i].StartsWith("--") && i + 1 < args.Length) map[args[i][2..]] = args[++i];
    return map;
}

static string Choose(string title, IReadOnlyList<(string Value, string Label)> options)
{
    if (Console.IsInputRedirected) return options[0].Value;
    Console.WriteLine(title);
    for (var i = 0; i < options.Count; i++) Console.WriteLine($"  {i + 1}) {options[i].Label}");
    while (true)
    {
        Console.Write("> ");
        var line = Console.ReadLine();
        if (line is null) return options[0].Value;
        if (int.TryParse(line, out var n) && n >= 1 && n <= options.Count) return options[n - 1].Value;
        if (options.Any(o => o.Value == line.Trim())) return line.Trim();
    }
}

static List<Frontend> DiscoverFrontends(string dir)
{
    var list = new List<Frontend>();
    if (Directory.Exists(dir))
        foreach (var d in Directory.GetDirectories(dir).Order())
        {
            var manifest = Path.Combine(d, "frontend.json");
            if (!File.Exists(manifest)) continue;
            var m = JsonSerializer.Deserialize<FrontendManifest>(File.ReadAllText(manifest), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (m is null) continue;
            list.Add(new Frontend(m.Name, m.Label, m.Ready && File.Exists(Path.Combine(d, "index.html")), d));
        }
    if (list.All(f => f.Name != "blazor")) list.Add(new Frontend("blazor", "Blazor", false, ""));
    return list;
}

record FrontendManifest(string Name, string Label, bool Ready);
record Frontend(string Name, string Label, bool Ready, string Path);
