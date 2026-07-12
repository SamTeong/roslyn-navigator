using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class GetTypeHierarchyTool
{
    [McpServerTool(Name = "get_type_hierarchy"),
     Description("Get the inheritance chain (base types), implemented interfaces, and derived types for a type in the DiAS solution. One call instead of reading several files to trace inheritance.")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Type name, e.g. 'PortfolioService'")] string typeName,
        CancellationToken ct = default)
    {
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var solution = workspace.GetSolution();
        if (solution is null)
            return Compact.Hierarchy([], [], []);

        var symbol = await SymbolResolver.ResolveSymbolAsync(workspace, typeName, ct: ct);
        if (symbol is not INamedTypeSymbol type)
            return Compact.Hierarchy([], [], []);

        var format = SymbolDisplayFormat.MinimallyQualifiedFormat;

        var baseTypes = new List<string>();
        for (var current = type.BaseType;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            baseTypes.Add(current.ToDisplayString(format));
        }

        var interfaces = type.AllInterfaces
            .Select(i => i.ToDisplayString(format))
            .Distinct()
            .ToList();

        // Derived classes for a class; derived interfaces for an interface. Dedupe
        // names so multi-TFM instances don't appear twice.
        var derived = type.TypeKind == TypeKind.Interface
            ? (IEnumerable<INamedTypeSymbol>)await SymbolFinder.FindDerivedInterfacesAsync(type, solution, cancellationToken: ct)
            : await SymbolFinder.FindDerivedClassesAsync(type, solution, cancellationToken: ct);

        var derivedTypes = derived
            .Select(d => d.ToDisplayString(format))
            .Distinct()
            .ToList();

        return Compact.Hierarchy(baseTypes, interfaces, derivedTypes);
    }
}
