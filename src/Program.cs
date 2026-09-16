using Microsoft.Build.Locator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RoslynNavigator;

// MSBuild must be located before any Roslyn type loads, so MSBuildWorkspace can
// resolve the SDK. RegisterDefaults() picks the highest installed SDK (10.0.301
// here), which loads both net8.0 and net10.0 projects via downlevel targeting packs.
MSBuildLocator.RegisterDefaults();

// A recognised verb selects the CLI; anything else (including no args) keeps the
// existing MCP host behaviour, which the .mcp.json registration in C:\git\iap-claude
// depends on.
if (args.Length > 0 && Cli.IsCliVerb(args[0]))
    return await Cli.RunAsync(args);

var builder = Host.CreateApplicationBuilder(args);

// CRITICAL: stdout is the MCP (stdio) protocol channel. Route ALL logging to stderr,
// otherwise log lines corrupt the JSON-RPC stream. (CWM logged to stdout — a defect.)
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services.AddSingleton<WorkspaceManager>();
builder.Services.AddHostedService<WorkspaceInitializer>();

builder.Services.AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

WorkspaceInitializer.SolutionPath = ResolveSolutionArg(args) ?? Cli.DefaultSolution;

var app = builder.Build();
await app.RunAsync();
return 0;

static string? ResolveSolutionArg(string[] args)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] is "--solution" or "-s")
            return args[i + 1];
    return null;
}
