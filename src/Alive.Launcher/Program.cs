using System.Text.Json;
using System.Text.Json.Serialization;
using Alive.Core.Planning;
using Alive.Copilot;
using Alive.Crm.App;
using Alive.Server;
using Anthropic;

// Launcher: reads alive.json (or --config), lets command-line options override it, asks for
// anything still unset, and starts the application.
//   Alive [--config alive.json] [--frontend js|blazor] [--planner rules|opencode|claude]
//         [--model <id>[,<id>...]] [--urls http://localhost:5080] [--views data/views.json]

var cli = ParseArgs(args);
if (cli.ContainsKey("help")) { PrintHelp(); return 0; }

var configPath = cli.GetValueOrDefault("config") ?? FindConfig();
var config = configPath is null ? new LauncherConfig() : LoadConfig(configPath);
var baseDir = configPath is null ? Environment.CurrentDirectory : Path.GetDirectoryName(Path.GetFullPath(configPath))!;

var frontends = DiscoverFrontends(Path.Combine(AppContext.BaseDirectory, "frontends"));
var frontendName = cli.GetValueOrDefault("frontend") ?? config.Frontend ?? Choose(
    "Choose the frontend:", frontends.Select(f => (f.Name, f.Ready ? f.Label : $"{f.Label} (not available yet)")).ToList());
var frontend = frontends.FirstOrDefault(f => f.Name == frontendName);
if (frontend is null) return Fail($"Unknown frontend '{frontendName}' (available: {string.Join(", ", frontends.Select(f => f.Name))}).");
if (!frontend.Ready) return Fail($"Frontend '{frontend.Label}' is not ready yet.");

var plannerName = cli.GetValueOrDefault("planner") ?? config.Planner ?? Choose("Choose the copilot:",
[
    ("opencode", "opencode (local CLI, models from alive.json)"),
    ("rules", "rules (offline, keywords)"),
    ("claude", "Claude API (`ant auth login` or ANTHROPIC_API_KEY)"),
]);
var modelsOverride = cli.GetValueOrDefault("model")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

IViewPlanner planner;
try
{
    planner = plannerName switch
    {
        "rules" => new RuleBasedPlanner(),
        "opencode" => new OpenCodePlanner(config.OpenCode.Path, (IReadOnlyList<string>?)modelsOverride ?? config.OpenCode.Models,
            TimeSpan.FromSeconds(config.OpenCode.TimeoutSeconds)),
        "claude" => new ClaudePlanner(new AnthropicClient(),
            modelsOverride?.FirstOrDefault() ?? Environment.GetEnvironmentVariable("ALIVE_MODEL") ?? config.Claude.Model ?? ClaudePlanner.DefaultModel),
        _ => throw new PlannerException($"unknown copilot '{plannerName}' (rules, opencode, claude)"),
    };
}
catch (PlannerException e) { return Fail(e.Message); }

var urls = cli.GetValueOrDefault("urls") ?? config.Urls ?? "http://localhost:5080";
var views = cli.GetValueOrDefault("views") ?? config.ViewsFile ?? "data/views.json";
var viewsFile = Path.IsPathRooted(views) ? views : Path.Combine(baseDir, views);

var app = AliveServer.Build(new AliveOptions
{
    FrontendPath = frontend.Path,
    FrontendName = frontend.Name,
    Urls = urls,
    Planner = planner,
    ViewsFile = viewsFile,
});
Console.WriteLine($"Alive micro-CRM: {urls}");
Console.WriteLine($"  frontend: {frontend.Label}   copilot: {planner.Name}   views: {viewsFile}");
if (configPath is not null) Console.WriteLine($"  config: {Path.GetFullPath(configPath)}");
if (planner is IPlannerPrerequisite needs && needs.Check() is { Ready: false } missing)
    Console.WriteLine($"  WARNING: {missing.Tool} is not installed; the application stays blocked until it is ({missing.Install})");
await app.RunAsync();
return 0;

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

static Dictionary<string, string> ParseArgs(string[] args)
{
    var map = new Dictionary<string, string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--")) continue;
        var key = args[i][2..];
        var eq = key.IndexOf('=');
        if (eq > 0) map[key[..eq]] = key[(eq + 1)..];
        else if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) map[key] = args[++i];
        else map[key] = "";
    }
    return map;
}

static string? FindConfig()
{
    foreach (var dir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
    {
        var p = Path.Combine(dir, "alive.json");
        if (File.Exists(p)) return p;
    }
    return null;
}

static LauncherConfig LoadConfig(string path)
{
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    try { return JsonSerializer.Deserialize<LauncherConfig>(File.ReadAllText(path), options) ?? new(); }
    catch (JsonException e) { throw new InvalidDataException($"{path}: {e.Message}", e); }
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

static void PrintHelp() => Console.WriteLine("""
    Alive [--config alive.json] [--frontend js|blazor] [--planner rules|opencode|claude]
          [--model id[,id...]] [--urls http://localhost:5080] [--views data/views.json]
    Options override alive.json; anything unset is asked interactively.
    """);

record FrontendManifest(string Name, string Label, bool Ready);
record Frontend(string Name, string Label, bool Ready, string Path);

/// <summary>alive.json: defaults for the launcher. Every field is optional.</summary>
sealed record LauncherConfig
{
    public string? Frontend { get; init; }
    public string? Planner { get; init; }
    public string? Urls { get; init; }
    public string? ViewsFile { get; init; }
    public OpenCodeConfig OpenCode { get; init; } = new();
    public ClaudeConfig Claude { get; init; } = new();
    [JsonPropertyName("$comment")] public string? Comment { get; init; }
}

sealed record OpenCodeConfig
{
    public string? Path { get; init; }
    public List<string> Models { get; init; } = [.. OpenCodePlanner.DefaultModels];
    public int TimeoutSeconds { get; init; } = 120;
}

sealed record ClaudeConfig
{
    public string? Model { get; init; }
}
