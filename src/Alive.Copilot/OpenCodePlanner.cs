using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Forms;
using Alive.Core.Planning;

namespace Alive.Copilot;

/// <summary>
/// The copilot through a local <c>opencode</c> CLI (<c>opencode run -m &lt;model&gt; &lt;prompt&gt;</c>).
/// The model gets everything in the prompt and runs in an empty directory with every tool use
/// denied (<see cref="NoTools"/>): opencode allows everything by default, and the prompt carries
/// text written by users. It answers with a plan as JSON; the first model of the list whose answer parses wins.
/// As with every planner, the result is untrusted and goes through the validator.
/// </summary>
public sealed partial class OpenCodePlanner : IViewPlanner, ITilePlanner, IAnchorPlanner, IFormPlanner, IFormFieldFiller, IPlannerPrerequisite
{
    public static readonly string[] DefaultModels =
        ["opencode/deepseek-v4.1-flash-free", "opencode/hy4-flash-free", "opencode/mimo-v2.6-flash-free"];

    public const string InstallCommand = "npm install -g @opencode/cli";
    public const string InstallUrl = "https://opencode.ai/docs/";

    /// <summary>
    /// Denies every tool use. The tools are still listed, scoped to a resource that does not exist,
    /// because the free models refuse a request without tools.
    /// </summary>
    public const string NoTools = """
        {
          "$schema": "https://opencode.ai/config.json",
          "permissions": [
            { "action": "*", "resource": "*", "effect": "deny" },
            { "action": "shell", "resource": "alive-nothing", "effect": "allow" },
            { "action": "read", "resource": "alive-nothing", "effect": "allow" },
            { "action": "edit", "resource": "alive-nothing", "effect": "allow" },
            { "action": "glob", "resource": "alive-nothing", "effect": "allow" },
            { "action": "grep", "resource": "alive-nothing", "effect": "allow" }
          ]
        }
        """;

    private readonly string? _path;
    private readonly Lock _gate = new();
    private volatile string? _exe;
    private readonly IReadOnlyList<string> _models;
    private readonly TimeSpan _timeout;

    public OpenCodePlanner(string? path = null, IReadOnlyList<string>? models = null, TimeSpan? timeout = null)
    {
        _path = path;
        _models = models is { Count: > 0 } ? models : DefaultModels;
        _timeout = timeout ?? TimeSpan.FromSeconds(120);
    }

    public string Name => $"opencode:{_models[0]}";

    /// <summary>Installed means: the executable is found and <c>opencode --version</c> succeeds.</summary>
    public PrerequisiteStatus Check()
    {
        if (_exe is null)
            lock (_gate)
                if (_exe is null && ResolveExecutable(_path) is { } found && Answers(found)) _exe = found;
        return new PrerequisiteStatus(_exe is not null, "opencode", InstallCommand, InstallUrl);
    }

    private static bool Answers(string exe)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--version");
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return false;
            process.StandardInput.Close();
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (process.WaitForExit(TimeSpan.FromSeconds(15))) return process.ExitCode == 0;
            process.Kill(entireProcessTree: true);
            return false;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    public Task<JsonElement> PlanAsync(string intent, UserContext ctx, CatalogView catalog, CancellationToken ct = default) =>
        RunPlanAsync(Prompt(intent, catalog, ctx.English), ClaudePlanner.PlanToSpec, ct);

    public Task<JsonElement> PlanTileAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, CancellationToken ct = default) =>
        RunPlanAsync(TilePrompt(intent, catalog, actions, ctx.English), TilePlan.ToTile, ct);

    public Task<JsonElement> PlanAnchorAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<ActionInfo> actions, AnchorPlanContext place, CancellationToken ct = default) =>
        RunPlanAsync(AnchorPrompt(intent, catalog, actions, place, ctx.English), plan => AnchorPlan.ToAnchoredTile(plan, place), ct);

    public Task<JsonElement> PlanFormAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<CommandInfo> commands, FormPlanContext place, CancellationToken ct = default) =>
        RunPlanAsync(FormPrompt(intent, catalog, commands, place, ctx.English), plan => FormPlan.ToFormSpec(plan, place), ct, "sections");

    /// <summary>Paste-and-fill without field types: every field is offered as text.</summary>
    public Task<IReadOnlyDictionary<string, string>> FillAsync(string text, FormSpec form, UserContext ctx, CancellationToken ct = default) =>
        FillAsync(text, form.Sections.SelectMany(s => s.Fields.Select(f => new FillField($"{s.Part}.{f.Field}", f.Label ?? f.Field, "text", null))).ToList(), form, ctx, ct);

    public async Task<IReadOnlyDictionary<string, string>> FillAsync(string text, IReadOnlyList<FillField> fields, FormSpec form,
        UserContext ctx, CancellationToken ct = default)
    {
        if (fields.Count == 0) return new Dictionary<string, string>();
        var json = await RunPlanAsync(FillPrompt(text, fields, ctx.English), FormPlan.ToSuggestions, ct, "suggestions");
        return FormPlan.ReadSuggestions(json);
    }

    private async Task<JsonElement> RunPlanAsync(string prompt, Func<JsonObject, JsonElement> convert, CancellationToken ct, string requiredKey = "entity")
    {
        var errors = new List<string>();
        var empty = Directory.CreateTempSubdirectory("alive-opencode-");
        try
        {
            // Both places: a .opencode folder higher up would override a plain opencode.json here.
            await File.WriteAllTextAsync(Path.Combine(empty.FullName, "opencode.json"), NoTools, ct);
            var dot = empty.CreateSubdirectory(".opencode");
            await File.WriteAllTextAsync(Path.Combine(dot.FullName, "opencode.json"), NoTools, ct);
            // One deadline for the whole answer: a dead model must not cost the full timeout once per fallback model.
            var deadline = DateTime.UtcNow + _timeout;
            foreach (var model in _models)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) { errors.Add($"{model}: przekroczony czas"); break; }
                string output;
                try { output = await RunAsync(model, prompt, empty.FullName, left, ct); }
                catch (TimeoutException) { errors.Add($"{model}: przekroczony czas"); continue; }
                catch (Exception e) when (e is not OperationCanceledException) { errors.Add($"{model}: {e.Message}"); continue; }

                if (TryParsePlan(output, out var plan, requiredKey))
                {
                    try { return convert(plan!); }
                    catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or KeyNotFoundException)
                    { errors.Add($"{model}: {e.Message}"); continue; }
                }
                errors.Add($"{model}: odpowiedź bez poprawnego JSON ({Tail(output)})");
            }
        }
        finally
        {
            try { empty.Delete(recursive: true); } catch (IOException) { }
        }
        throw new PlannerException("żaden model nie odpowiedział: " + string.Join(" | ", errors));
    }

    public static string Prompt(string intent, CatalogView catalog, bool english = false) => $"""
        {PlanPrompt.System(catalog, english)}

        Answer with ONLY one JSON object (no prose, no code fence) that matches this JSON Schema:
        {catalog.JsonSchema().ToJsonString()}

        User request: {intent}
        """;

    public static string TilePrompt(string intent, CatalogView catalog, IReadOnlyList<ActionInfo> actions, bool english = false) => $"""
        {TilePlan.System(catalog, actions, english)}

        Answer with ONLY one JSON object (no prose, no code fence) that matches this JSON Schema:
        {TilePlan.Schema(catalog, actions).ToJsonString()}

        User request: {intent}
        """;

    public static string AnchorPrompt(string intent, CatalogView catalog, IReadOnlyList<ActionInfo> actions,
        AnchorPlanContext place, bool english = false) => $"""
        {AnchorPlan.System(catalog, actions, place, english)}

        Answer with ONLY one JSON object (no prose, no code fence) that matches this JSON Schema:
        {AnchorPlan.Schema(catalog, actions).ToJsonString()}

        User request: {intent}
        """;

    public static string FormPrompt(string intent, CatalogView catalog, IReadOnlyList<CommandInfo> commands,
        FormPlanContext place, bool english = false) => $"""
        {FormPlan.System(catalog, commands, place, english)}

        Answer with ONLY one JSON object (no prose, no code fence) that matches this JSON Schema:
        {FormPlan.Schema(catalog, commands).ToJsonString()}

        User request: {intent}
        """;

    public static string FillPrompt(string text, IReadOnlyList<FillField> fields, bool english = false) => $"""
        {FormPlan.FillSystem(fields, english)}

        Answer with ONLY one JSON object (no prose, no code fence) that matches this JSON Schema:
        {FormPlan.FillSchema(fields).ToJsonString()}

        <pasted>
        {text}
        </pasted>
        """;

    private async Task<string> RunAsync(string model, string prompt, string cwd, TimeSpan limit, CancellationToken ct)
    {
        var exe = Check().Ready ? _exe! : throw new PlannerException("opencode nie został znaleziony (PATH albo ustawienie opencode.path)");
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // ArgumentList quotes each argument for CreateProcess; no cmd.exe parses the prompt.
        foreach (var a in new[] { "run", "-m", model, prompt }) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new PlannerException("nie udało się uruchomić opencode");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException();
        }
        var output = Ansi().Replace(await stdout, "");
        if (process.ExitCode != 0 && !output.Contains('{'))
            throw new PlannerException($"kod wyjścia {process.ExitCode}: {Tail(Ansi().Replace(await stderr, ""))}");
        return output;
    }

    /// <summary>The JSON object in the answer: inside a code fence, or from the first '{' to the last '}'.</summary>
    public static bool TryParsePlan(string output, out JsonObject? plan, string requiredKey = "entity")
    {
        plan = null;
        var fence = Fence().Match(output);
        var raw = fence.Success ? fence.Groups[1].Value
            : output.IndexOf('{') is var start and >= 0 && output.LastIndexOf('}') is var end && end > start ? output[start..(end + 1)]
            : null;
        if (raw is null) return false;
        try { plan = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return false; }
        return plan is not null && plan.ContainsKey(requiredKey);
    }

    /// <summary>
    /// Finds the opencode executable. An npm shim (<c>opencode.cmd</c>) is resolved to the
    /// <c>opencode.exe</c> it starts, so the prompt never passes through cmd.exe quoting.
    /// </summary>
    public static string? ResolveExecutable(string? configured)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(Environment.ExpandEnvironmentVariables(configured));
        foreach (var dir in SearchPath().Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in new[] { "opencode.exe", "opencode.cmd", "opencode" })
                candidates.Add(Path.Combine(dir.Trim('"'), name));

        foreach (var c in candidates)
        {
            if (!File.Exists(c)) continue;
            if (c.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                var exe = Path.Combine(Path.GetDirectoryName(c)!, "node_modules", "@opencode", "cli", "bin", "opencode.exe");
                if (File.Exists(exe)) return exe;
                continue;
            }
            if (OperatingSystem.IsWindows() && !c.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            return c;
        }
        return null;
    }

    /// <summary>
    /// The process PATH, plus on Windows the current user and machine PATH: an installer run after
    /// the application started changes those, not this process.
    /// </summary>
    private static string SearchPath()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (!OperatingSystem.IsWindows()) return path;
        return string.Join(Path.PathSeparator, path,
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
    }

    private static string Tail(string s)
    {
        s = s.Trim();
        return s.Length > 160 ? "…" + s[^160..] : s;
    }

    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"```(?:json)?\s*(\{.*\})\s*```", RegexOptions.Singleline)]
    private static partial Regex Fence();
}
