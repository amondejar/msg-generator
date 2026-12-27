using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>A piece of the original, whole: a method, a class.</summary>
public sealed record OriginalPiece(string File, int From, int To, string Code);

/// <summary>
/// The code of the original behind a task: the method or the class of its line and, when that only passes the request on
/// (MediatR and the like), the class that handles it. Read again each time, from the system itself: nothing is copied.
/// </summary>
public static class OriginalCode
{
    private const int MostLines = 400;

    public static IReadOnlyList<OriginalPiece> Of(ReadSystem system, CopyTask task, ReadService service)
    {
        var pieces = new List<OriginalPiece>();
        if (Tree(system.Root, task.At.File) is not { } root)
        {
            return pieces;
        }

        var line = root.SyntaxTree.GetText().Lines.ElementAtOrDefault(task.At.Line - 1);
        var node = root.FindNode(line.Span).AncestorsAndSelf().FirstOrDefault(n => n is MethodDeclarationSyntax or LocalFunctionStatementSyntax or TypeDeclarationSyntax)
                   ?? root.DescendantNodes().OfType<StatementSyntax>().FirstOrDefault(s => s.Span.IntersectsWith(line.Span)) as SyntaxNode ?? root;
        // The route is in a method with all of them: only its statement.
        if (task.Kind == "endpoint" && node is MethodDeclarationSyntax or LocalFunctionStatementSyntax && line.Span.Contains(node.GetFirstToken().Span) == false
            && node.DescendantNodes().OfType<ExpressionStatementSyntax>().FirstOrDefault(s => s.Span.IntersectsWith(line.Span)) is { } statement && !Heading(node, line.Span))
        {
            node = statement;
        }

        pieces.Add(Piece(task.At.File, node));

        // new CancelOrderCommand(…), or a parameter that is one: who handles it.
        var names = node.DescendantNodes().OfType<TypeSyntax>().Select(CodeText.NameOf).Where(n => n.Length > 3 && char.IsUpper(n[0])).ToHashSet(StringComparer.Ordinal);
        if (task.Kind is "endpoint" or "operation")
        {
            foreach (var project in service.Projects)
            {
                var folder = Path.GetDirectoryName(Path.Combine(system.Root, project));
                if (folder is null || !Directory.Exists(folder))
                {
                    continue;
                }

                foreach (var file in SystemSources.Files(folder, "*.cs"))
                {
                    var relative = Path.GetRelativePath(system.Root, file).Replace('\\', '/');
                    if (pieces.Count > 4 || Tree(system.Root, relative, "Handler<") is not { } other)
                    {
                        continue;
                    }

                    foreach (var type in other.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(t => t.TypeParameterList is null && t.BaseList?.Types.Any(b => CodeText.NameOf(b.Type).EndsWith("Handler", StringComparison.Ordinal)
                                 && CodeText.ArgumentsOf(b.Type).FirstOrDefault() is { } asked && names.Contains(CodeText.NameOf(asked))) == true))
                    {
                        var piece = Piece(relative, type);
                        if (!pieces.Contains(piece))
                        {
                            pieces.Add(piece);
                        }
                    }
                }
            }
        }

        // order.SetCancelledStatus(): the rule is in the entity.
        if (task.Kind is "endpoint" or "operation" or "event")
        {
            var said = pieces.SelectMany(p => CSharpSyntaxTree.ParseText(p.Code, Language).GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>().Select(m => m.Name.Identifier.ValueText)).ToHashSet(StringComparer.Ordinal);
            foreach (var entity in service.Entities.Where(e => e.Behavior.Any(said.Contains)))
            {
                var methods = Tree(system.Root, entity.At.File)?.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => said.Contains(m.Identifier.ValueText) && entity.Behavior.Contains(m.Identifier.ValueText) && (m.Parent as TypeDeclarationSyntax)?.Identifier.ValueText == entity.Name);
                pieces.AddRange((methods ?? []).Select(m => Piece(entity.At.File, m)).Where(p => !pieces.Contains(p)).Take(4));
            }
        }

        return pieces;
    }

    private static readonly CSharpParseOptions Language = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private static bool Heading(SyntaxNode method, Microsoft.CodeAnalysis.Text.TextSpan line) =>
        method switch { MethodDeclarationSyntax m => m.Identifier.Span.IntersectsWith(line), LocalFunctionStatementSyntax l => l.Identifier.Span.IntersectsWith(line), _ => false };

    private static CompilationUnitSyntax? Tree(string root, string file, string? with = null)
    {
        var full = Path.GetFullPath(Path.Combine(root, file));
        if (!full.StartsWith(Path.GetFullPath(root), StringComparison.Ordinal) || !File.Exists(full))
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText(full);
            return with is not null && !text.Contains(with, StringComparison.Ordinal) ? null : CSharpSyntaxTree.ParseText(text, Language).GetCompilationUnitRoot();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static OriginalPiece Piece(string file, SyntaxNode node)
    {
        var text = node.SyntaxTree.GetText();
        var from = text.Lines.GetLineFromPosition(node.SpanStart).LineNumber;
        var to = text.Lines.GetLineFromPosition(node.Span.End).LineNumber;
        var lines = Enumerable.Range(from, Math.Min(to - from + 1, MostLines)).Select(n => text.Lines[n].ToString()).ToList();
        var margin = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return new OriginalPiece(file, from + 1, to + 1, string.Join('\n', lines.Select(l => l.Length >= margin ? l[margin..] : l.TrimStart())) + (to - from + 1 > MostLines ? "\n// …" : string.Empty));
    }
}
