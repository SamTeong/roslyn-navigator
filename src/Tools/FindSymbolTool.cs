using System.ComponentModel;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class FindSymbolTool
{
    [McpServerTool(Name = "find_symbol"),
     Description("Find where a type, method, or property is DEFINED in the DiAS solution. Returns file, line, and namespace for every declaration (more complete than text search — surfaces all overloads/partials across contexts). Output: {h:[name,kind,file,line,ns],r:[[...]],n:count}; file paths relativized to the solution dir.")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Symbol name, e.g. 'PortfolioService' or 'CreateAsync'")] string name,
        [Description("Kind filter: type|class|interface|struct|enum|record|method|property|field|any")] string kind = "any",
        CancellationToken ct = default)
    {
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var baseDir = workspace.GetSolutionDirectory();
        var symbols = await SymbolResolver.FindSymbolsByNameAsync(workspace, name, kind, ct);

        var seen = new HashSet<(string, int)>();
        var rows = new List<string[]>();
        foreach (var symbol in symbols)
        {
            var location = SymbolResolver.GetLocation(symbol);
            var file = Compact.Rel(location?.File, baseDir);
            var line = location?.Line ?? 0;
            if (!seen.Add((file, line))) continue; // collapse multi-TFM duplicates
            rows.Add([
                symbol.Name,
                SymbolResolver.GetKindString(symbol),
                file,
                line.ToString(),
                symbol.ContainingNamespace?.ToDisplayString() ?? "global"
            ]);
        }

        return Compact.Table(["name", "kind", "file", "line", "ns"], rows, rows.Count);
    }
}
