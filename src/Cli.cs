using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace RoslynNavigator;

/// <summary>
/// Batch-first CLI over the same static tool methods the MCP host exposes.
/// Loading IAP.slnx through MSBuildWorkspace costs minutes, so one process
/// drains a whole JSON-Lines request stream against a single warm workspace.
/// </summary>
public static class Cli
{
    private const string Usage = """
        roslyn-navigator - Roslyn symbol navigation for the DiAS solution.

          roslyn-navigator                                  Run as an MCP (stdio) server.
          roslyn-navigator batch [opts]                     Drain a JSON-Lines request stream.
          roslyn-navigator <tool> [--arg value ...] [opts]  Run one tool and print its JSON.
          roslyn-navigator selftest                         Check tool discovery/binding (no solution load).
          roslyn-navigator --help

        Options:
          --solution, -s <path>   Solution to load (default C:\git\iap\Source\IAP.slnx).
          --in <path>             batch: request file (default stdin).
          --out <path>            batch: response file (default stdout).

        Batch request line:  {"id":"1","tool":"find_references","args":{"symbolName":"ClientBook"}}
        Batch response line: {"id":"1","ok":true,"result":{...}}  |  {"id":"1","ok":false,"error":"..."}

        Tools: find_symbol, find_references, find_callers, find_implementations,
               get_type_hierarchy, get_public_api, search_symbols, enclosing_member
               (CLI also accepts the kebab-case spelling, e.g. find-references)

        Exit codes: 0 ok | 1 workspace load failed | 2 one or more requests failed.
        """;

    /// <summary>The server is purpose-built for DiAS; override with --solution.</summary>
    public const string DefaultSolution = @"C:\git\iap\Source\IAP.slnx";

    private static readonly Dictionary<string, MethodInfo> Tools = DiscoverTools();

    public static bool IsCliVerb(string arg) =>
        arg is "batch" or "selftest" or "--help" or "-h" or "help" || Tools.ContainsKey(Normalize(arg));

    public static async Task<int> RunAsync(string[] args)
    {
        var verb = args[0];
        if (verb is "--help" or "-h" or "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        using var loggerFactory = LoggerFactory.Create(b =>
        {
            b.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
            b.SetMinimumLevel(LogLevel.Information);
        });
        using var workspace = new WorkspaceManager(loggerFactory.CreateLogger<WorkspaceManager>());

        if (verb == "selftest") return await SelfTestAsync(workspace);

        try
        {
            await workspace.LoadSolutionAsync(Opt(args, "--solution", "-s") ?? DefaultSolution);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Workspace load failed: {ex.Message}");
            return 1;
        }

        return verb == "batch"
            ? await RunBatchAsync(workspace, args)
            : await RunSingleAsync(workspace, verb, args);
    }

    private static async Task<int> RunBatchAsync(WorkspaceManager workspace, string[] args)
    {
        var inPath = Opt(args, "--in");
        var outPath = Opt(args, "--out");
        using var reader = inPath is null ? Console.In : new StreamReader(inPath);
        using var writer = outPath is null ? Console.Out : new StreamWriter(outPath);

        var failed = false;
        while (await reader.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            string id = "?";
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                id = root.TryGetProperty("id", out var i) ? i.ToString() : "?";
                var tool = root.GetProperty("tool").GetString()!;
                var toolArgs = root.TryGetProperty("args", out var a) ? a : default;
                var result = await InvokeAsync(workspace, tool, name => Lookup(toolArgs, name));
                await writer.WriteLineAsync($$"""{"id":{{Json(id)}},"ok":true,"result":{{result}}}""");
            }
            catch (Exception ex)
            {
                failed = true;
                await writer.WriteLineAsync($$"""{"id":{{Json(id)}},"ok":false,"error":{{Json(ex.Message)}}}""");
            }
            await writer.FlushAsync();
        }
        return failed ? 2 : 0;
    }

    private static async Task<int> RunSingleAsync(WorkspaceManager workspace, string tool, string[] args)
    {
        try
        {
            Console.WriteLine(await InvokeAsync(workspace, tool, name => Opt(args, "--" + name)));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{tool} failed: {ex.Message}");
            return 2;
        }
    }

    /// <summary>Binds the named arguments onto a tool's parameters and invokes it.</summary>
    private static async Task<string> InvokeAsync(
        WorkspaceManager workspace, string tool, Func<string, object?> arg)
    {
        if (!Tools.TryGetValue(Normalize(tool), out var method))
            throw new ArgumentException($"unknown tool '{tool}'");

        var parameters = method.GetParameters();
        var values = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            values[i] = p.ParameterType == typeof(WorkspaceManager) ? workspace
                : p.ParameterType == typeof(CancellationToken) ? CancellationToken.None
                : arg(p.Name!) is { } raw ? Coerce(raw, p.ParameterType, p.Name!)
                : p.HasDefaultValue ? p.DefaultValue
                : throw new ArgumentException($"{tool}: missing required argument '{p.Name}'");
        }
        return await (Task<string>)method.Invoke(null, values)!;
    }

    private static object? Lookup(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in args.EnumerateObject())
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                return prop.Value.ValueKind == JsonValueKind.Null ? null : prop.Value;
        return null;
    }

    /// <summary>JSON value (batch) or command-line string (single-shot) → parameter type.</summary>
    private static object? Coerce(object raw, Type target, string name)
    {
        var type = Nullable.GetUnderlyingType(target) ?? target;
        var text = raw is JsonElement { ValueKind: JsonValueKind.String } s ? s.GetString()!
            : raw is JsonElement e ? e.ToString()
            : (string)raw;

        if (type == typeof(string)) return text;
        if (type == typeof(int)) return int.Parse(text);
        if (type == typeof(bool)) return bool.Parse(text);
        throw new NotSupportedException($"argument '{name}': unsupported type {type.Name}");
    }

    private static Dictionary<string, MethodInfo> DiscoverTools()
    {
        var tools = new Dictionary<string, MethodInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in typeof(Cli).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                if (method.GetCustomAttribute<McpServerToolAttribute>() is { Name: { } name })
                    tools[name] = method;
        }
        return tools;
    }

    /// <summary>Tool names are snake_case; accept kebab-case too.</summary>
    private static string Normalize(string tool) => tool.Replace('-', '_');

    private static string? Opt(string[] args, params string[] names)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (names.Contains(args[i]))
                return args[i + 1];
        return null;
    }

    private static string Json(string value) => JsonSerializer.Serialize(value);

    /// <summary>
    /// Proves discovery + binding + invocation without paying the MSBuild load:
    /// against a NotStarted workspace every tool short-circuits to a status JSON.
    /// </summary>
    private static async Task<int> SelfTestAsync(WorkspaceManager workspace)
    {
        var expected = new[]
        {
            "find_symbol", "find_references", "find_callers", "find_implementations",
            "get_type_hierarchy", "get_public_api", "search_symbols", "enclosing_member"
        };
        var missing = expected.Where(t => !Tools.ContainsKey(t)).ToList();
        if (missing.Count > 0)
        {
            Console.Error.WriteLine($"FAIL: tools not discovered: {string.Join(", ", missing)}");
            return 2;
        }

        // Required arg bound, optional arg defaulted, int arg coerced from a JSON string.
        using var doc = JsonDocument.Parse("""{"symbolName":"X","maxResults":"5"}""");
        var result = await InvokeAsync(workspace, "find-references", n => Lookup(doc.RootElement, n));
        if (!result.Contains("NotStarted"))
        {
            Console.Error.WriteLine($"FAIL: expected a NotStarted status, got: {result}");
            return 2;
        }

        try
        {
            await InvokeAsync(workspace, "find_references", _ => null);
            Console.Error.WriteLine("FAIL: missing required argument was not rejected.");
            return 2;
        }
        catch (ArgumentException) { /* expected */ }

        Console.WriteLine($"OK: {Tools.Count} tools discovered, binding and dispatch work.");
        return 0;
    }
}
