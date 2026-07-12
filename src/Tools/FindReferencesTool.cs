using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class FindReferencesTool
{
    [McpServerTool(Name = "find_references"),
     Description("Find all USAGES of a symbol across the DiAS solution (semantic, not text). Returns file, line, snippet, and kind (invocation, inheritance, instantiation, parameter, type-argument, usage). Far cheaper and more precise than grep. When a name exists in multiple contexts, pass file (+line) of the declaration to disambiguate. Output: {h:[file,line,kind,snippet],r:[[...]],n:count,capped:bool}; paths relativized.")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Symbol name to find references for")] string symbolName,
        [Description("Optional declaration file to disambiguate, e.g. 'IPortfolioService.cs'")] string? file = null,
        [Description("Optional declaration line to disambiguate")] int? line = null,
        [Description("Max results (default 100)")] int maxResults = 100,
        CancellationToken ct = default)
    {
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var solution = workspace.GetSolution();
        if (solution is null) return Compact.Table(["file", "line", "kind", "snippet"], [], 0, ("capped", false));

        var symbol = await SymbolResolver.ResolveSymbolAsync(workspace, symbolName, file, line, ct);
        if (symbol is null) return Compact.Table(["file", "line", "kind", "snippet"], [], 0, ("capped", false));

        var baseDir = workspace.GetSolutionDirectory();
        var references = await SymbolFinder.FindReferencesAsync(symbol, solution, ct);

        var seen = new HashSet<(string, int)>();
        var textCache = new Dictionary<DocumentId, SourceText>();
        var rows = new List<string[]>();
        var capped = false;

        foreach (var reference in references)
        {
            foreach (var location in reference.Locations)
            {
                var lineSpan = location.Location.GetLineSpan();
                var relPath = Compact.Rel(lineSpan.Path, baseDir);
                var key = (relPath, lineSpan.StartLinePosition.Line + 1);
                if (!seen.Add(key)) continue; // collapse multi-TFM duplicate hits
                if (rows.Count >= maxResults) { capped = true; break; }

                var snippet = "";
                var document = solution.GetDocument(location.Document.Id);
                if (document is not null)
                {
                    if (!textCache.TryGetValue(document.Id, out var text))
                    {
                        text = await document.GetTextAsync(ct);
                        textCache[document.Id] = text;
                    }
                    snippet = text.Lines[lineSpan.StartLinePosition.Line].ToString().Trim();
                }

                rows.Add([
                    relPath,
                    (lineSpan.StartLinePosition.Line + 1).ToString(),
                    ClassifyKind(location),
                    snippet
                ]);
            }
            if (capped) break;
        }

        return Compact.Table(["file", "line", "kind", "snippet"], rows, rows.Count, ("capped", capped));
    }

    private static string ClassifyKind(Microsoft.CodeAnalysis.FindSymbols.ReferenceLocation location)
    {
        var tree = location.Location.SourceTree;
        if (tree is null) return "usage";

        var node = tree.GetRoot().FindNode(location.Location.SourceSpan, false, true);
        for (var current = node?.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case BaseListSyntax or SimpleBaseTypeSyntax:
                    return "inheritance";
                case ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax:
                    return "instantiation";
                case InvocationExpressionSyntax:
                    return "invocation";
                case ParameterSyntax:
                    return "parameter";
                case TypeArgumentListSyntax:
                    return "type-argument";
                case StatementSyntax or MemberDeclarationSyntax:
                    return "usage";
            }
        }
        return "usage";
    }
}
