using System.ComponentModel;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class SearchSymbolsTool
{
    [McpServerTool(Name = "search_symbols"),
     Description("Fuzzy workspace-wide symbol search across the DiAS solution. Ranked: exact > prefix > camelCase-token > substring. Cheaper than find_symbol when you only know part of a name (e.g. 'Portfolio', 'ps', 'CreateAsync'). Returns relativized file paths. Only searches loaded projects (cold/lazy projects are skipped).")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Fuzzy query — substring or camelCase token, e.g. 'Portfolio', 'ps', 'CreateAsync'")] string query,
        [Description("Kind filter: type|class|interface|struct|enum|record|method|property|field|namespace|any")] string kind = "any",
        [Description("Max results (default 30)")] int maxResults = 30,
        CancellationToken ct = default)
    {
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var baseDir = workspace.GetSolutionDirectory();
        var kindFilter = kind is "any" or "" ? null : kind;
        var symbols = await SymbolResolver.SearchSymbolsAsync(workspace, query, kindFilter, maxResults, ct);

        var seen = new HashSet<(string, int)>();
        var rows = new List<string[]>();
        foreach (var s in symbols)
        {
            var loc = SymbolResolver.GetLocation(s);
            var file = Compact.Rel(loc?.File, baseDir);
            var line = loc?.Line ?? 0;
            if (!seen.Add((file, line))) continue; // collapse multi-TFM duplicates
            rows.Add([
                s.Name,
                SymbolResolver.GetKindString(s),
                file,
                line.ToString(),
                s.ContainingNamespace?.ToDisplayString() ?? "global"
            ]);
        }

        return Compact.Table(["name", "kind", "file", "line", "ns"], rows, rows.Count);
    }
}