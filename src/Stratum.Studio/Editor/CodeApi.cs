using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Stratum.Studio.Localization;

namespace Stratum.Studio.Editor;

/// <summary>
/// The IntelliSense of the editor of "Your code", for Monaco's providers (App.razor, stratumCode): suggestions and
/// their documentation, hover, signature help and the file's errors while typing. Each request carries the file's
/// full path and what the editor has now (saved or not).
/// </summary>
public static class CodeApi
{
    public const string BasePath = "/_studio/code";

    public sealed record CodeRequest(string File, string? Text, int Line, int Column);

    public sealed record ResolveRequest(string Id, int Index);

    /// <summary>The last suggestions, to describe the one selected (resolve): a few, the newest.</summary>
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<CodeSuggestion> Items)> Recent = new(StringComparer.Ordinal);

    public static void MapCode(this IEndpointRouteBuilder app)
    {
        // A failure of IntelliSense never breaks the editor: no suggestions this time, and the reason in the Studio's log.
        var code = app.MapGroup(BasePath).AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Stratum.Studio.IntelliSense")
                    .LogWarning(e, "IntelliSense: {Path} failed", context.HttpContext.Request.Path.Value);
                return Results.NoContent();
            }
        });

        code.MapPost("/complete", async (CodeRequest request, CodeWorkspace code, HttpContext http) =>
        {
            if (await ModelAsync(code, request, http.RequestAborted).ConfigureAwait(false) is not { } at)
            {
                return Results.Ok(new { id = string.Empty, items = Array.Empty<object>() });
            }

            var items = CodeFeatures.Complete(at.Model, at.Position, http.RequestAborted);
            var id = Guid.NewGuid().ToString("N");
            Remember(id, items);
            return Results.Ok(new
            {
                id,
                items = items.Select((item, index) => new { label = item.Label, kind = item.Kind, sort = item.Sort, detail = item.Detail, index }),
            });
        });

        code.MapPost("/resolve", (ResolveRequest request) =>
        {
            if (!Recent.TryGetValue(request.Id, out var known) || request.Index < 0 || request.Index >= known.Items.Count)
            {
                return Results.NoContent();
            }

            var (detail, documentation) = CodeFeatures.Describe(known.Items[request.Index], I18n.IsEnglish);
            return Results.Ok(new { detail, documentation });
        });

        code.MapPost("/hover", async (CodeRequest request, CodeWorkspace code, HttpContext http) =>
        {
            if (await ModelAsync(code, request, http.RequestAborted).ConfigureAwait(false) is not { } at
                || CodeFeatures.Hover(at.Model, at.Position, I18n.IsEnglish, http.RequestAborted) is not { } hover)
            {
                return Results.NoContent();
            }

            var (line, column, endLine, endColumn) = CodeFeatures.Range(at.Model.SyntaxTree.GetText(http.RequestAborted), hover.Span);
            return Results.Ok(new { signature = hover.Signature, documentation = hover.Documentation, line, column, endLine, endColumn });
        });

        code.MapPost("/signature", async (CodeRequest request, CodeWorkspace code, HttpContext http) =>
        {
            if (await ModelAsync(code, request, http.RequestAborted).ConfigureAwait(false) is not { } at
                || CodeFeatures.Signatures(at.Model, at.Position, http.RequestAborted) is not { } signatures)
            {
                return Results.NoContent();
            }

            return Results.Ok(new
            {
                signatures = signatures.Signatures.Select(s => new
                {
                    label = s.Label,
                    documentation = s.Documentation,
                    parameters = s.Parameters.Select(p => new { start = p.Start, end = p.End, documentation = p.Documentation }),
                }),
                active = signatures.Active,
                parameter = signatures.Parameter,
            });
        });

        // "Try again" in the editor: the file's project is loaded from zero, without waiting.
        code.MapPost("/retry", (CodeRequest request, CodeWorkspace code) =>
        {
            if (code.ProjectOf(request.File) is { } projectFile)
            {
                code.Forget(projectFile);
            }

            return Results.NoContent();
        });

        code.MapPost("/problems", async (CodeRequest request, CodeWorkspace code, HttpContext http) =>
        {
            if (code.ProjectOf(request.File) is not { } projectFile)
            {
                return Results.Ok(new { ready = false, error = (string?)null, problems = Array.Empty<CodeProblem>() });
            }

            if (await code.ProjectAsync(projectFile, http.RequestAborted).ConfigureAwait(false) is not { } project)
            {
                return Results.Ok(new { ready = false, error = code.LastError, problems = Array.Empty<CodeProblem>() });
            }

            var (compilation, tree) = await project.SnapshotAsync(request.File, request.Text, http.RequestAborted).ConfigureAwait(false);
            var problems = tree is null ? [] : CodeFeatures.Problems(compilation.GetSemanticModel(tree), http.RequestAborted);
            return Results.Ok(new { ready = true, error = (string?)null, problems });
        });
    }

    /// <summary>The semantic model of the file (with the text sent) and the position of line/column in it.</summary>
    private static async Task<(SemanticModel Model, int Position)?> ModelAsync(CodeWorkspace code, CodeRequest request, CancellationToken cancellationToken)
    {
        if (!request.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || code.ProjectOf(request.File) is not { } projectFile
            || await code.ProjectAsync(projectFile, cancellationToken).ConfigureAwait(false) is not { } project)
        {
            return null;
        }

        var (compilation, tree) = await project.SnapshotAsync(request.File, request.Text, cancellationToken).ConfigureAwait(false);
        if (tree is null)
        {
            return null;
        }

        var position = CodeFeatures.Position(await tree.GetTextAsync(cancellationToken).ConfigureAwait(false), request.Line, request.Column);
        return (compilation.GetSemanticModel(tree), position);
    }

    private static void Remember(string id, IReadOnlyList<CodeSuggestion> items)
    {
        Recent[id] = (DateTimeOffset.UtcNow, items);
        foreach (var old in Recent.OrderByDescending(r => r.Value.At).Skip(8).Select(r => r.Key).ToList())
        {
            Recent.TryRemove(old, out _);
        }
    }
}
