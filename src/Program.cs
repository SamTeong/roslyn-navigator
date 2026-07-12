using Microsoft.Build.Locator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RoslynNavigator;

// MSBuild must be located before any Roslyn type loads, so MSBuildWorkspace can
// resolve the SDK. RegisterDefaults() picks the highest installed SDK (10.0.301
// here), which loads both net8.0 and net10.0 projects via downlevel targeting packs.
MSBuildLocator.RegisterDefaults();

// The server is purpose-built for the DiAS solution and is registered project-scoped
// in C:\git\iap-claude. Default target is the IAP solution; override with --solution.
const string defaultSolution = @"C:\git\iap\Source\IAP.slnx";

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

WorkspaceInitializer.SolutionPath = ResolveSolutionArg(args) ?? defaultSolution;

var app = builder.Build();
await app.RunAsync();

static string? ResolveSolutionArg(string[] args)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] is "--solution" or "-s")
            return args[i + 1];
    return null;
}
