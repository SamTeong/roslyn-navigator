using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace RoslynNavigator;

/// <summary>
/// Resolves symbol names to <see cref="ISymbol"/> instances across the solution.
/// Per-project resolution is exception-guarded so one bad project can't fail the
/// whole query (the no-match crash CWM exhibited on unknown names).
/// </summary>
public static class SymbolResolver
{
    public static async Task<IReadOnlyList<ISymbol>> FindSymbolsByNameAsync(
        WorkspaceManager workspace, string name, string? kindFilter = null, CancellationToken ct = default)
    {
        var solution = workspace.GetSolution();
        if (solution is null) return [];

        var results = new List<ISymbol>();
        foreach (var projectId in solution.ProjectIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var compilation = await workspace.GetCompilationAsync(projectId, ct);
                if (compilation is null) continue;

                foreach (var symbol in compilation.GetSymbolsWithName(name, SymbolFilter.All, ct))
                {
                    if (kindFilter is null || MatchesKind(symbol, kindFilter))
                        results.Add(symbol);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* skip projects that fail to evaluate/compile */ }
        }

        return results.Distinct(SymbolEqualityComparer.Default).ToList();
    }

    public static async Task<ISymbol?> ResolveSymbolAsync(
        WorkspaceManager workspace, string name, string? file = null, int? line = null, CancellationToken ct = default)
    {
        var symbols = await FindSymbolsByNameAsync(workspace, name, ct: ct);
        if (symbols.Count == 0) return null;
        if (symbols.Count == 1) return symbols[0];

        if (file is not null)
        {
            // Match on whole path segments and a single separator flavour: a raw
            // EndsWith takes 'ViewAsUserSelectionDtoFactory.cs' as a match for
            // 'IViewAsUserSelectionDtoFactory.cs', and misses a caller-supplied
            // 'a/b/C.cs' against the workspace's 'a\b\C.cs'.
            var want = "/" + file.Replace('\\', '/').Trim('/');
            var byFile = symbols.Where(s => s.DeclaringSyntaxReferences.Any(r =>
                ("/" + r.SyntaxTree.FilePath.Replace('\\', '/'))
                    .EndsWith(want, StringComparison.OrdinalIgnoreCase))).ToList();

            if (byFile.Count == 1) return byFile[0];
            if (byFile.Count > 1 && line.HasValue)
            {
                var byLine = byFile.FirstOrDefault(s => s.DeclaringSyntaxReferences.Any(r =>
                    r.SyntaxTree.GetLineSpan(r.Span).StartLinePosition.Line + 1 == line.Value));
                if (byLine is not null) return byLine;
            }
            if (byFile.Count > 0) return byFile[0];
        }

        return symbols[0];
    }

    /// <summary>
    /// Fuzzy workspace-wide symbol search. Scans warm compilations via
    /// <see cref="Compilation.GetSymbolsWithName"/> with a substring predicate, then
    /// ranks by relevance. ponytail: predicate scan over cached compilations, not a
    /// persistent index — fine for a warm DiAS solution; build an indexed symbol table
    /// (a la DotnetSemanticMcp ast_search) if this measures slow on cold/lazy projects.
    /// Only loaded compilations are searched (lazy-loading skips unloaded projects).
    /// </summary>
    public static async Task<IReadOnlyList<ISymbol>> SearchSymbolsAsync(
        WorkspaceManager workspace, string query, string? kindFilter, int max, CancellationToken ct = default)
    {
        var solution = workspace.GetSolution();
        if (solution is null) return [];
        var cmp = StringComparison.OrdinalIgnoreCase;

        var scored = new List<(ISymbol Symbol, int Score)>();
        foreach (var projectId in solution.ProjectIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var compilation = await workspace.GetCompilationAsync(projectId, ct);
                if (compilation is null) continue;

                foreach (var symbol in compilation.GetSymbolsWithName(n => n.Contains(query, cmp), SymbolFilter.All, ct))
                {
                    // namespaces carry no file location — noise unless explicitly requested
                    if (kindFilter is null && symbol is INamespaceSymbol) continue;
                    if (kindFilter is not null && !MatchesKind(symbol, kindFilter)) continue;
                    scored.Add((symbol, Score(symbol.Name, query)));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* skip projects that fail to evaluate/compile */ }
        }

        // ponytail: dedup happens after the Take, so a multi-TFM pair can drop one row
        // below max — acceptable for a ranked "top N" search; widen Take if starved.
        return scored
            .OrderByDescending(r => r.Score)
            .Take(max)
            .Select(r => r.Symbol)
            .Distinct(SymbolEqualityComparer.Default)
            .ToList();
    }

    private static int Score(string name, string query)
    {
        if (name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 100;
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 80;
        if (TokenStartsWith(name, query)) return 65; // camelCase / word-boundary token prefix
        return 40; // substring (predicate already guaranteed Contains)
    }

    private static bool TokenStartsWith(string name, string query)
    {
        var tokStart = 0;
        for (var i = 0; i <= name.Length; i++)
        {
            var boundary = i == name.Length || (i > 0 && char.IsUpper(name[i]));
            if (!boundary) continue;
            if (name.AsSpan(tokStart, i - tokStart).StartsWith(query, StringComparison.OrdinalIgnoreCase))
                return true;
            tokStart = i;
        }
        return false;
    }

    public static (string File, int Line)? GetLocation(ISymbol symbol)
    {
        var syntaxRef = symbol.DeclaringSyntaxReferences.FirstOrDefault();
        if (syntaxRef is null) return null;
        var lineSpan = syntaxRef.SyntaxTree.GetLineSpan(syntaxRef.Span);
        return (syntaxRef.SyntaxTree.FilePath, lineSpan.StartLinePosition.Line + 1);
    }

    public static bool MatchesKind(ISymbol symbol, string kind) => kind.ToLowerInvariant() switch
    {
        "type" or "class" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Class },
        "interface" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface },
        "struct" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Struct },
        "enum" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Enum },
        "record" => symbol is INamedTypeSymbol { IsRecord: true },
        "method" => symbol is IMethodSymbol,
        "property" => symbol is IPropertySymbol,
        "field" => symbol is IFieldSymbol,
        "event" => symbol is IEventSymbol,
        "namespace" => symbol is INamespaceSymbol,
        "any" or "" => true,
        _ => symbol.Kind.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase)
    };

    public static string GetKindString(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol { IsRecord: true } nts => nts.TypeKind == TypeKind.Struct ? "record struct" : "record",
        INamedTypeSymbol nts => nts.TypeKind.ToString().ToLowerInvariant(),
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        INamespaceSymbol => "namespace",
        _ => symbol.Kind.ToString().ToLowerInvariant()
    };
}
