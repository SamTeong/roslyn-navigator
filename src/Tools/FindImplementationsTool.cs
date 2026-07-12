using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class FindImplementationsTool
{
    [McpServerTool(Name = "find_implementations"),
     Description("Find all types that implement an interface or derive from a base class in the DiAS solution. Semantic — handles multi-line base lists and indirect inheritance that text search misses. Output: {h:[type,file,line],r:[[...]],n:count}; paths relativized.")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Interface or base class name, e.g. 'IPortfolioService'")] string interfaceName,
        CancellationToken ct = default)
    {
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var solution = workspace.GetSolution();
        if (solution is null) return Compact.Table(["type", "file", "line"], [], 0);

        var symbol = await SymbolResolver.ResolveSymbolAsync(workspace, interfaceName, ct: ct);
        if (symbol is not INamedTypeSymbol type)
            return Compact.Table(["type", "file", "line"], [], 0);

        var baseDir = workspace.GetSolutionDirectory();
        var impls = new List<ISymbol>();
        if (type.TypeKind == TypeKind.Interface)
            impls.AddRange(await SymbolFinder.FindImplementationsAsync(type, solution, cancellationToken: ct));
        else
            impls.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, solution, cancellationToken: ct));

        var seen = new HashSet<(string, int)>();
        var rows = new List<string[]>();
        foreach (var impl in impls)
        {
            var location = SymbolResolver.GetLocation(impl);
            if (location is null) continue;
            var file = Compact.Rel(location.Value.File, baseDir);
            if (!seen.Add((file, location.Value.Line))) continue;
            rows.Add([impl.Name, file, location.Value.Line.ToString()]);
        }

        return Compact.Table(["type", "file", "line"], rows, rows.Count);
    }
}
