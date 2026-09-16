using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ModelContextProtocol.Server;

namespace RoslynNavigator.Tools;

[McpServerToolType]
public static class EnclosingMemberTool
{
    [McpServerTool(Name = "enclosing_member"),
     Description("Map source positions back to the member that contains them: given a file and one or more line numbers, return the enclosing method/property/constructor plus its type and namespace. Complements find_references, whose hits are file+line only — this is what turns a hit into something find_callers can walk. Lines are batched per file so one call covers a whole file's hits. Output: {h:[line,member,type,ns,kind,memberLine,memberEnd],r:[[...]],n:count}; unresolved lines are omitted.")]
    public static async Task<string> ExecuteAsync(
        WorkspaceManager workspace,
        [Description("Source file, relative to the solution dir (as returned by find_references) or absolute")] string file,
        [Description("Comma-separated 1-based line numbers, e.g. '30,56,125'")] string lines,
        CancellationToken ct = default)
    {
        string[] header = ["line", "member", "type", "ns", "kind", "memberLine", "memberEnd"];
        var notReady = await workspace.EnsureReadyOrStatusAsync(ct);
        if (notReady is not null) return notReady;

        var solution = workspace.GetSolution();
        if (solution is null) return Compact.Table(header, [], 0);

        var document = FindDocument(solution, workspace.GetSolutionDirectory(), file);
        if (document is null) return Compact.Table(header, [], 0);

        var root = await document.GetSyntaxRootAsync(ct);
        var text = await document.GetTextAsync(ct);
        if (root is null) return Compact.Table(header, [], 0);

        var rows = new List<string[]>();
        foreach (var raw in lines.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(raw, out var line) || line < 1 || line > text.Lines.Count) continue;

            // Anchor on the first non-blank character: the line's start can sit in
            // leading trivia that belongs to the *previous* member.
            var span = text.Lines[line - 1];
            var position = span.Start;
            while (position < span.End && char.IsWhiteSpace(text[position])) position++;

            var node = root.FindToken(position, findInsideTrivia: false).Parent;
            var member = node?.AncestorsAndSelf().OfType<MemberDeclarationSyntax>()
                .FirstOrDefault(m => m is not BaseTypeDeclarationSyntax);
            if (member is null) continue;

            var type = member.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
            var ns = member.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();

            var memberSpan = member.SyntaxTree.GetLineSpan(member.Span);
            rows.Add([
                line.ToString(),
                NameOf(member),
                type?.Identifier.Text ?? "",
                ns?.Name.ToString() ?? "",
                member.Kind().ToString().Replace("Declaration", ""),
                (memberSpan.StartLinePosition.Line + 1).ToString(),
                (memberSpan.EndLinePosition.Line + 1).ToString()
            ]);
        }

        return Compact.Table(header, rows, rows.Count);
    }

    private static Document? FindDocument(Solution solution, string? baseDir, string file)
    {
        var normalized = file.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.IsPathRooted(normalized) || baseDir is null
            ? normalized
            : Path.GetFullPath(Path.Combine(baseDir, normalized));

        var id = solution.GetDocumentIdsWithFilePath(full).FirstOrDefault();
        if (id is not null) return solution.GetDocument(id);

        // A file compiled into several projects (multi-TFM, linked files) resolves
        // above; a path spelling mismatch falls back to a suffix match.
        return solution.Projects
            .SelectMany(p => p.Documents)
            .FirstOrDefault(d => d.FilePath is not null &&
                                 d.FilePath.EndsWith(normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static string NameOf(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax m => m.Identifier.Text,
        PropertyDeclarationSyntax p => p.Identifier.Text,
        ConstructorDeclarationSyntax c => c.Identifier.Text,
        DestructorDeclarationSyntax d => d.Identifier.Text,
        OperatorDeclarationSyntax o => o.OperatorToken.Text,
        IndexerDeclarationSyntax => "this[]",
        EventDeclarationSyntax e => e.Identifier.Text,
        FieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault()?.Identifier.Text ?? "",
        EventFieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault()?.Identifier.Text ?? "",
        _ => "",
    };
}
