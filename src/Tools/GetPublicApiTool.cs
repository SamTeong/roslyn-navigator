using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class GetPublicApiTool
{
    [McpServerTool(Name = "get_public_api"),
     Description("Get the public members (method signatures, properties, events) of a type WITHOUT reading the full source file. Token-efficient way to understand a type's surface in the DiAS solution. Output: {type:'<kind>',h:[kind,sig,access],r:[[...]],n:count}.")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Type name, e.g. 'PortfolioService'")] string typeName,
        CancellationToken ct = default)
    {
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var symbol = await SymbolResolver.ResolveSymbolAsync(workspace, typeName, ct: ct);
        if (symbol is not INamedTypeSymbol type)
            return Compact.Table(["kind", "sig", "access"], [], 0, ("type", "not found"));

        var rows = type.GetMembers()
            .Where(m => m.DeclaredAccessibility == Accessibility.Public)
            .Where(m => !m.IsImplicitlyDeclared)
            .Where(m => m is not IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet })
            .Select(m => new string[]
            {
                GetMemberKind(m),
                m.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                m.DeclaredAccessibility.ToString().ToLowerInvariant()
            })
            .ToList();

        return Compact.Table(["kind", "sig", "access"], rows, rows.Count, ("type", SymbolResolver.GetKindString(type)));
    }

    private static string GetMemberKind(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } => "constructor",
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        INamedTypeSymbol => "nested type",
        _ => symbol.Kind.ToString().ToLowerInvariant()
    };
}
