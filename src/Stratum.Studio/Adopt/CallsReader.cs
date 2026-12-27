using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>What a service asks others for: HttpClient, Refit and gRPC. Who answers is found by the route, once every API is read.</summary>
internal sealed partial class CallsReader(SystemSources sources)
{
    private static readonly Dictionary<string, string> Verbs = new(StringComparer.Ordinal)
    {
        ["GetAsync"] = "GET", ["GetStringAsync"] = "GET", ["GetStreamAsync"] = "GET", ["GetByteArrayAsync"] = "GET", ["GetFromJsonAsync"] = "GET", ["GetFromJsonAsAsyncEnumerable"] = "GET",
        ["PostAsync"] = "POST", ["PostAsJsonAsync"] = "POST", ["PutAsync"] = "PUT", ["PutAsJsonAsync"] = "PUT", ["PatchAsync"] = "PATCH", ["PatchAsJsonAsync"] = "PATCH",
        ["DeleteAsync"] = "DELETE", ["DeleteFromJsonAsync"] = "DELETE",
    };

    private static readonly string[] RefitVerbs = ["Get", "Post", "Put", "Delete", "Patch"];

    /// <param name="Host">The class that asks, or the host written in the address: a clue of who answers.</param>
    internal sealed record Asked(string Protocol, string Method, string Route, string Host, SourcePlace At, string Code);

    public IEnumerable<Asked> Read(IReadOnlyList<SyntaxTree> trees)
    {
        foreach (var root in trees.Select(t => t.GetRoot()))
        {
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name, Expression: var receiver } && Verbs.TryGetValue(name, out var verb)
                    && call.ArgumentList.Arguments is [var address, ..] && sources.Model(receiver).GetTypeInfo(receiver).Type?.Name is "HttpClient" or "IHttpClient" or "DaprClient")
                {
                    yield return Http(verb, address.Expression, call);
                }
            }

            foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                // new HttpRequestMessage(HttpMethod.Post, "/orders")
                if (sources.Model(creation).GetTypeInfo(creation).Type?.Name == "HttpRequestMessage" && creation.ArgumentList?.Arguments is [{ Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var method } }, var address])
                {
                    yield return Http(method.ToUpperInvariant(), address.Expression, creation);
                }
            }

            foreach (var type in root.DescendantNodes().OfType<InterfaceDeclarationSyntax>())
            {
                foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (CodeText.Attribute(method, RefitVerbs) is { ArgumentList.Arguments.Count: > 0 } refit)
                    {
                        yield return new Asked("HTTP", CodeText.NameOf(refit.Name).ToUpperInvariant(), Address(CodeText.Text(CodeText.Argument(refit), sources), out _), type.Identifier.ValueText, sources.Place(method.Identifier.GetLocation()), CodeText.Line(refit));
                    }
                }
            }

            // Orders.OrdersClient, made from the .proto: gRPC. (Generated code isn't here: it's only a name.)
            foreach (var client in root.DescendantNodes().OfType<SimpleNameSyntax>().Where(n => n.Identifier.ValueText.EndsWith("Client", StringComparison.Ordinal)))
            {
                var service = client.Identifier.ValueText[..^"Client".Length];
                var container = client.Parent switch
                {
                    QualifiedNameSyntax q when q.Right == client => q.Left.ToString().Split('.')[^1],
                    MemberAccessExpressionSyntax m when m.Name == client => m.Expression.ToString().Split('.')[^1],
                    _ => null,
                };
                if (container == service && service.Length > 0)
                {
                    yield return new Asked("gRPC", "gRPC", service, service, sources.Place(client), CodeText.Line(client));
                }
                else if (container is null && sources.Model(client).GetTypeInfo(client).Type is { TypeKind: TypeKind.Error }
                         && client.SyntaxTree.GetCompilationUnitRoot().DescendantNodes().OfType<UsingDirectiveSyntax>().Any(u => u.StaticKeyword.RawKind != 0 && u.Name?.ToString().Split('.')[^1] == service))
                {
                    yield return new Asked("gRPC", "gRPC", service, service, sources.Place(client), CodeText.Line(client));
                }
            }
        }
    }

    private Asked Http(string verb, ExpressionSyntax address, SyntaxNode call)
    {
        // new Uri("…"), or a variable assigned more than once: the text inside.
        if (address is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [var uri, ..] })
        {
            address = uri.Expression;
        }

        var route = Address(CodeText.Text(address, sources), out var host);
        return new Asked("HTTP", verb, route, host ?? call.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText ?? string.Empty, sources.Place(call), CodeText.Line(call));
    }

    /// <summary>The route of an address, without who (http://catalog-api) nor the questions (?page=1).</summary>
    internal static string Address(string text, out string? host)
    {
        host = null;
        if (Scheme().Match(text) is { Success: true } scheme)
        {
            host = scheme.Groups[1].Value;
            text = text[scheme.Length..];
        }

        // "{?}" is something unknown, not the start of the questions.
        var hidden = text.Replace("{?}", "\u0001", StringComparison.Ordinal);
        var question = hidden.IndexOf('?', StringComparison.Ordinal);
        return ApiReader.Clean((question < 0 ? hidden : hidden[..question]).Replace("\u0001", "{?}", StringComparison.Ordinal));
    }

    /// <summary>
    /// How well a call fits an endpoint: 0, it doesn't; more, the more it's written that both say the same. A piece that isn't
    /// known fits anything, and an unknown start (the address of the service, from the configuration) may be several pieces.
    /// </summary>
    internal static int Fits(string asked, string route)
    {
        var a = asked.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var r = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var open = a.Length > 0 && a[0] == "{?}";
        if (open)
        {
            a = a[1..];
            if (r.Length < a.Length)
            {
                return 0;
            }

            r = r[(r.Length - a.Length)..];
        }

        if (a.Length != r.Length)
        {
            return 0;
        }

        var same = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var (x, y) = (a[i], r[i]);
            if (x.Equals(y, StringComparison.OrdinalIgnoreCase))
            {
                same += 2;
            }
            else if (y.StartsWith('{'))
            {
                same += x.StartsWith('{') ? 1 : 0;
            }
            else if (!x.Contains("{?}", StringComparison.Ordinal) || !Regex.IsMatch(y, "^" + Regex.Escape(x).Replace("\\{\\?}", ".*", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase) || x == "{?}")
            {
                return 0;
            }
        }

        return a.Length == 0 ? 0 : same;
    }

    [GeneratedRegex(@"^(?:\w+(?:\+\w+)?|\{\?\})://([^/]+)")]
    private static partial Regex Scheme();
}
