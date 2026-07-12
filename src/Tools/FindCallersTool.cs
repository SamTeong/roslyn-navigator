using System.ComponentModel;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class FindCallersTool
{
    [McpServerTool(Name = "find_callers"),
     Description("Find all methods that call a given method in the DiAS solution — direct callers only. Use for impact analysis / 'who calls this'. Pass class to disambiguate overloaded or common method names. Output: {h:[method,type,file,line],r:[[...]],n:count}; paths relativized.")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Method name to find callers for")] string methodName,
        [Description("Optional containing class to disambiguate")] string? className = null,
        CancellationToken ct = default)
    {
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var solution = workspace.GetSolution();
        if (solution is null) return Compact.Table(["method", "type", "file", "line"], [], 0);

        var symbol = await SymbolResolver.ResolveSymbolAsync(workspace, methodName, ct: ct);
        if (symbol is not null && className is not null && symbol.ContainingType?.Name != className)
        {
            var candidates = await SymbolResolver.FindSymbolsByNameAsync(workspace, methodName, ct: ct);
            symbol = candidates.FirstOrDefault(s => s.ContainingType?.Name == className) ?? symbol;
        }
        if (symbol is null) return Compact.Table(["method", "type", "file", "line"], [], 0);

        var baseDir = workspace.GetSolutionDirectory();
        var callers = await SymbolFinder.FindCallersAsync(symbol, solution, ct);

        var seen = new HashSet<(string, int)>();
        var rows = new List<string[]>();
        foreach (var caller in callers)
        {
            if (!caller.IsDirect) continue;
            var location = SymbolResolver.GetLocation(caller.CallingSymbol);
            if (location is null) continue;
            var file = Compact.Rel(location.Value.File, baseDir);
            if (!seen.Add((file, location.Value.Line))) continue;
            rows.Add([
                caller.CallingSymbol.Name,
                caller.CallingSymbol.ContainingType?.Name ?? "unknown",
                file,
                location.Value.Line.ToString()
            ]);
        }

        return Compact.Table(["method", "type", "file", "line"], rows, rows.Count);
    }
}
