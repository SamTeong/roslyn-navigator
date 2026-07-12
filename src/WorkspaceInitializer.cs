using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RoslynNavigator;

/// <summary>
/// Loads the solution in the background so the MCP server accepts connections
/// immediately. On a large solution the first load takes several minutes; tools
/// return a "Loading" status until it completes.
/// </summary>
public sealed class WorkspaceInitializer(
    WorkspaceManager workspace,
    ILogger<WorkspaceInitializer> logger) : BackgroundService
{
    public static string? SolutionPath { get; set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(SolutionPath))
        {
            logger.LogError("No solution path configured. Pass --solution <path>.");
            return;
        }

        try
        {
            await workspace.LoadSolutionAsync(SolutionPath, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Workspace initialization cancelled.");
        }
        catch (Exception ex)
        {
            // Don't crash the server — tools will report the error status.
            logger.LogError(ex, "Workspace initialization failed.");
        }
    }
}
