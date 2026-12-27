using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>The APIs: controllers, minimal APIs (Carter and the like too), FastEndpoints and gRPC.</summary>
internal sealed partial class ApiReader(SystemSources sources)
{
    private static readonly Dictionary<string, string> Verbs = new(StringComparer.Ordinal)
    {
        ["HttpGet"] = "GET", ["HttpPost"] = "POST", ["HttpPut"] = "PUT", ["HttpDelete"] = "DELETE", ["HttpPatch"] = "PATCH", ["HttpHead"] = "HEAD",
        ["MapGet"] = "GET", ["MapPost"] = "POST", ["MapPut"] = "PUT", ["MapDelete"] = "DELETE", ["MapPatch"] = "PATCH",
    };

    private ILookup<string, InvocationExpressionSyntax>? calls;

    public IEnumerable<ReadEndpoint> Read(IReadOnlyList<SyntaxTree> trees, List<Doubt> doubts)
    {
        foreach (var root in trees.Select(t => t.GetRoot()))
        {
            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                foreach (var endpoint in Controller(type))
                {
                    yield return endpoint;
                }

                foreach (var endpoint in Fast(type))
                {
                    yield return endpoint;
                }
            }

            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                foreach (var endpoint in Minimal(call, doubts))
                {
                    yield return endpoint;
                }
            }
        }
    }

    // ---- controllers ----
    private IEnumerable<ReadEndpoint> Controller(ClassDeclarationSyntax type)
    {
        if (type.Modifiers.Any(SyntaxKind.AbstractKeyword) || sources.Model(type).GetDeclaredSymbol(type) is not { } symbol)
        {
            yield break;
        }

        var bases = CodeText.Bases(symbol).Select(b => b.Name).ToList();
        if (!bases.Any(b => b is "Controller" or "ControllerBase" or "ApiController" or "ODataController") && CodeText.Attribute(type, "ApiController") is null)
        {
            yield break;
        }

        var name = type.Identifier.ValueText.EndsWith("Controller", StringComparison.Ordinal) ? type.Identifier.ValueText[..^"Controller".Length] : type.Identifier.ValueText;
        var prefixes = Routes(type);
        foreach (var at in CodeText.Bases(symbol).TakeWhile(_ => prefixes.Count == 0))
        {
            prefixes = at.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<ClassDeclarationSyntax>().SelectMany(Routes).ToList();
        }

        var area = CodeText.Argument(CodeText.Attribute(type, "Area")) is { } a ? CodeText.Text(a, sources) : string.Empty;
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Modifiers.Any(SyntaxKind.PublicKeyword)))
        {
            var verbs = CodeText.Attributes(method, [.. Verbs.Keys.Where(k => k.StartsWith("Http", StringComparison.Ordinal))]).ToList();
            if (verbs.Count == 0 || Page(method))
            {
                continue;
            }

            var own = Routes(method);
            foreach (var verb in verbs)
            {
                var written = CodeText.Argument(verb) is { } template ? [CodeText.Text(template, sources)] : own.Count > 0 ? own : [string.Empty];
                var (request, data) = Body(method.ParameterList.Parameters);
                foreach (var route in written.SelectMany(r => r.StartsWith('/') || r.StartsWith("~/", StringComparison.Ordinal) || prefixes.Count == 0 ? [r.TrimStart('~')] : prefixes.Select(p => p + "/" + r)))
                {
                    var whole = Clean(route.Replace("[controller]", name, StringComparison.OrdinalIgnoreCase).Replace("[action]", method.Identifier.ValueText, StringComparison.OrdinalIgnoreCase)
                        .Replace("[area]", area, StringComparison.OrdinalIgnoreCase));
                    yield return new ReadEndpoint(Verbs[CodeText.NameOf(verb.Name).Replace("Attribute", string.Empty, StringComparison.Ordinal)], whole,
                        $"{type.Identifier.ValueText}.{method.Identifier.ValueText}", sources.Place(method.Identifier.GetLocation()), whole.Contains("{?}", StringComparison.Ordinal) ? Certainty.Deduced : Certainty.Sure)
                    {
                        Request = request,
                        Body = data,
                        Response = Declared(method) ?? Answer(method.ReturnType),
                    };
                }
            }
        }
    }

    private List<string> Routes(MemberDeclarationSyntax member) =>
        [.. CodeText.Attributes(member, "Route", "RoutePrefix").Select(a => CodeText.Text(CodeText.Argument(a), sources))];

    // It answers with a page, not with data: a web, not an API.
    private static bool Page(MethodDeclarationSyntax method) =>
        method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "View" or "PartialView" or "RedirectToAction" or "RedirectToPage" });

    // ---- minimal APIs ----
    private IEnumerable<ReadEndpoint> Minimal(InvocationExpressionSyntax call, List<Doubt> doubts)
    {
        if (call.Expression is not MemberAccessExpressionSyntax { Name: var member, Expression: var receiver })
        {
            yield break;
        }

        var name = member.Identifier.ValueText;
        if (name == "MapGrpcService" && member is GenericNameSyntax { TypeArgumentList.Arguments: [var service] })
        {
            foreach (var endpoint in Grpc(service))
            {
                yield return endpoint;
            }

            yield break;
        }

        var arguments = call.ArgumentList.Arguments;
        var verbs = name == "MapMethods" && arguments.Count > 2 ? [.. arguments[1].DescendantNodes().OfType<LiteralExpressionSyntax>().Select(l => l.Token.ValueText.ToUpperInvariant())]
            : Verbs.TryGetValue(name, out var verb) ? new List<string> { verb } : [];
        if (verbs.Count == 0 || arguments.Count < 1 || arguments.Count > 4)
        {
            yield break;
        }

        // api.MapGet(Handler) with the route after (some libraries), or without it.
        var handler = arguments.Count == 1 ? arguments[0].Expression : arguments[^1].Expression;
        var route = arguments.Count == 1 ? string.Empty : CodeText.Text(arguments[0].Expression, sources);
        var prefixes = Prefixes(receiver, [], 0).Distinct().ToList();
        foreach (var prefix in prefixes)
        {
            var whole = Clean(prefix + "/" + route);
            if (whole.Contains("{?}", StringComparison.Ordinal))
            {
                doubts.Add(new Doubt("api", $"La ruta de este endpoint se forma al arrancar: {AdoptReport.Shown(whole)}", $"The route of this endpoint is made when it starts: {AdoptReport.Shown(whole)}", CodeText.Line(member), sources.Place(member)));
            }

            var (label, parameters, type, code) = Handler(handler);
            var (request, data) = Body(parameters);
            var declared = Produces(call);
            foreach (var v in verbs)
            {
                yield return new ReadEndpoint(v, whole, label ?? CodeText.Method(call), sources.Place(member), whole.Contains("{?}", StringComparison.Ordinal) ? Certainty.Deduced : Certainty.Sure)
                {
                    Request = v is "GET" or "DELETE" ? null : request,
                    Body = v is "GET" or "DELETE" ? null : data,
                    Code = code,
                    Response = declared ?? (type is null ? null : Answer(type)),
                };
            }
        }
    }

    /// <summary>What goes before the route: the groups of the chain, of the variable it comes from, and of who calls the method it's in.</summary>
    private IEnumerable<string> Prefixes(ExpressionSyntax receiver, HashSet<SyntaxNode> seen, int depth)
    {
        if (depth > 12 || !seen.Add(receiver))
        {
            return [string.Empty];
        }

        switch (receiver)
        {
            case ParenthesizedExpressionSyntax p:
                return Prefixes(p.Expression, seen, depth + 1);
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "MapGroup", Expression: var before }, ArgumentList.Arguments: [var group, ..] }:
                return Prefixes(before, seen, depth + 1).Select(p => p + "/" + CodeText.Text(group.Expression, sources)).ToList();
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: var before } }:
                return Prefixes(before, seen, depth + 1);
            case IdentifierNameSyntax identifier:
                switch (sources.Model(identifier).GetSymbolInfo(identifier).Symbol)
                {
                    case ILocalSymbol { DeclaringSyntaxReferences: [var local] } when local.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var value }:
                        return Prefixes(value, seen, depth + 1);
                    case IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Ordinary } method } parameter when method.IsExtensionMethod || method.IsStatic || method.DeclaredAccessibility == Accessibility.Private:
                        // Who calls it, with what: app.MapGroup("/orders").MapOrders(), or MapOrders(app.MapGroup("/orders")).
                        var from = Calls[method.Name].Where(c => Same(c, method)).Select(c => c.Expression is MemberAccessExpressionSyntax member && method.IsExtensionMethod && parameter.Ordinal == 0
                                ? member.Expression
                                : c.ArgumentList.Arguments.ElementAtOrDefault(method.IsExtensionMethod && c.Expression is MemberAccessExpressionSyntax ? parameter.Ordinal - 1 : parameter.Ordinal)?.Expression)
                            .OfType<ExpressionSyntax>().ToList();
                        return from.Count is 0 or > 6 ? [string.Empty] : from.SelectMany(f => Prefixes(f, seen, depth + 1)).ToList();
                }

                break;
        }

        return [string.Empty];
    }

    // Another service may have a method called the same: only the calls to this one.
    private bool Same(InvocationExpressionSyntax call, IMethodSymbol method)
    {
        var info = sources.Model(call).GetSymbolInfo(call);
        return (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is IMethodSymbol called && (called.ReducedFrom ?? called.OriginalDefinition) is var original && original.ContainingAssembly?.Name == method.ContainingAssembly?.Name
            && original.ContainingType?.ToDisplayString() == method.ContainingType?.ToDisplayString() && original.Parameters.Length == method.OriginalDefinition.Parameters.Length;
    }

    private ILookup<string, InvocationExpressionSyntax> Calls => calls ??= sources.Read.SelectMany(p => p.Trees).SelectMany(t => t.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        .ToLookup(c => c.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => string.Empty,
        });

    private (string? Label, IEnumerable<ParameterSyntax> Parameters, TypeSyntax? Returns, SourcePlace? Code) Handler(ExpressionSyntax handler)
    {
        switch (handler)
        {
            case ParenthesizedLambdaExpressionSyntax lambda:
                return (null, lambda.ParameterList.Parameters, lambda.ReturnType, null);
            case SimpleLambdaExpressionSyntax simple:
                return (null, [simple.Parameter], null, null);
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                var info = sources.Model(handler).GetSymbolInfo(handler);
                if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is IMethodSymbol { DeclaringSyntaxReferences: [var reference, ..] } method && reference.GetSyntax() is { } syntax)
                {
                    return syntax switch
                    {
                        MethodDeclarationSyntax m => ($"{method.ContainingType.Name}.{method.Name}", m.ParameterList.Parameters, m.ReturnType, sources.Place(m.Identifier.GetLocation())),
                        LocalFunctionStatementSyntax l => (method.Name, l.ParameterList.Parameters, l.ReturnType, sources.Place(l.Identifier.GetLocation())),
                        _ => (method.Name, [], null, null),
                    };
                }

                break;
        }

        return (null, [], null, null);
    }

    // .Produces<Order>(200) after the endpoint.
    private static string? Produces(InvocationExpressionSyntax call)
    {
        for (SyntaxNode at = call; at.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } member; at = next)
        {
            if (member.Name is GenericNameSyntax { Identifier.ValueText: "Produces", TypeArgumentList.Arguments: [var type] })
            {
                return CodeText.Written(type);
            }
        }

        return null;
    }

    // ---- FastEndpoints: a class per endpoint, with Get("/orders/{id}") in Configure ----
    private IEnumerable<ReadEndpoint> Fast(ClassDeclarationSyntax type)
    {
        if (type.BaseList?.Types.FirstOrDefault(t => CodeText.NameOf(t.Type) is "Endpoint" or "EndpointWithoutRequest" or "EndpointWithMapping")?.Type is not { } based)
        {
            yield break;
        }

        foreach (var call in type.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == "Configure").SelectMany(m => m.DescendantNodes().OfType<InvocationExpressionSyntax>()))
        {
            if (call.Expression is IdentifierNameSyntax { Identifier.ValueText: "Get" or "Post" or "Put" or "Delete" or "Patch" } verb && call.ArgumentList.Arguments.Count > 0)
            {
                var arguments = CodeText.ArgumentsOf(based);
                var asks = CodeText.NameOf(based) != "EndpointWithoutRequest";
                foreach (var route in call.ArgumentList.Arguments)
                {
                    yield return new ReadEndpoint(verb.Identifier.ValueText.ToUpperInvariant(), Clean(CodeText.Text(route.Expression, sources)), type.Identifier.ValueText, sources.Place(call), Certainty.Sure)
                    {
                        Request = asks ? arguments.FirstOrDefault()?.ToString() : null,
                        Response = arguments.ElementAtOrDefault(asks ? 1 : 0)?.ToString(),
                    };
                }
            }
        }
    }

    // ---- gRPC: the methods that override the ones of the generated base (Orders.OrdersBase) ----
    private IEnumerable<ReadEndpoint> Grpc(TypeSyntax service)
    {
        if (sources.Model(service).GetTypeInfo(service).Type is not INamedTypeSymbol { DeclaringSyntaxReferences: [var reference, ..] } || reference.GetSyntax() is not ClassDeclarationSyntax type)
        {
            yield break;
        }

        var based = type.BaseList?.Types.Select(t => t.Type.ToString()).FirstOrDefault(t => t.EndsWith("Base", StringComparison.Ordinal));
        var name = based is null ? type.Identifier.ValueText : based.Split('.')[^1][..^"Base".Length];
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Modifiers.Any(SyntaxKind.OverrideKeyword)))
        {
            yield return new ReadEndpoint("gRPC", $"{name}/{method.Identifier.ValueText}", $"{type.Identifier.ValueText}.{method.Identifier.ValueText}", sources.Place(method.Identifier.GetLocation()), Certainty.Sure)
            {
                Request = method.ParameterList.Parameters.FirstOrDefault()?.Type?.ToString(),
                Response = Answer(method.ReturnType),
            };
        }
    }

    // ---- the body and the answer ----
    private (string? Name, IReadOnlyList<ReadField>? Fields) Body(IEnumerable<ParameterSyntax> parameters)
    {
        foreach (var parameter in parameters)
        {
            if (parameter.Type is null || Has(parameter, "FromServices", "FromRoute", "FromQuery", "FromHeader", "AsParameters", "FromKeyedServices"))
            {
                continue;
            }

            if (Has(parameter, "FromBody", "FromForm"))
            {
                return Said(parameter);
            }

            // Without saying so, the body is the class of the system that isn't a service (what's injected has things injected in it too).
            if (sources.Model(parameter).GetTypeInfo(parameter.Type).Type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsStatic: false, DeclaringSyntaxReferences.Length: > 0 } type
                && !ServiceName().IsMatch(type.Name) && CodeText.Fields(type).Count > 0 && !type.InstanceConstructors.Any(c => c.Parameters.Any(p => p.Type.TypeKind == TypeKind.Interface && CodeText.Item(p.Type) is null)))
            {
                return Said(parameter);
            }
        }

        return (null, null);
    }

    private (string?, IReadOnlyList<ReadField>?) Said(ParameterSyntax parameter) =>
        (CodeText.Written(parameter.Type!), sources.Model(parameter).GetTypeInfo(parameter.Type!).Type is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } type ? CodeText.Fields(type) : null);

    private static bool Has(ParameterSyntax parameter, params string[] names) =>
        parameter.AttributeLists.SelectMany(l => l.Attributes).Any(a => names.Contains(CodeText.NameOf(a.Name)));

    // [ProducesResponseType(typeof(Order), 200)] or [ProducesResponseType<Order>(200)]
    private static string? Declared(MethodDeclarationSyntax method) =>
        CodeText.Attributes(method, "ProducesResponseType", "SwaggerResponse", "ResponseType")
            .Select(a => a.Name is GenericNameSyntax { TypeArgumentList.Arguments: [var type] } ? CodeText.Written(type)
                : a.DescendantNodes().OfType<TypeOfExpressionSyntax>().FirstOrDefault()?.Type is { } declared ? CodeText.Written(declared) : null)
            .FirstOrDefault(t => t is not null && !t.EndsWith("ProblemDetails", StringComparison.Ordinal) && t is not ("void" or "string"));

    /// <summary>Task&lt;ActionResult&lt;Order&gt;&gt; → Order; Results&lt;Ok&lt;Order&gt;, NotFound&gt; → Order; IActionResult → nothing known.</summary>
    private static string? Answer(TypeSyntax type)
    {
        var arguments = CodeText.ArgumentsOf(type);
        return CodeText.NameOf(type) switch
        {
            "Task" or "ValueTask" or "ActionResult" or "Ok" or "Created" or "CreatedAtRoute" or "Accepted" or "JsonHttpResult" or "IResult" when arguments.Count > 0 => Answer(arguments[0]),
            "Results" => arguments.Select(a => CodeText.NameOf(a) is "Ok" or "Created" or "CreatedAtRoute" or "Accepted" && CodeText.ArgumentsOf(a).Count > 0 ? Answer(a) : null).FirstOrDefault(a => a is not null),
            "Task" or "ValueTask" or "void" or "IActionResult" or "ActionResult" or "IResult" or "Ok" or "Created" or "NoContent" or "NotFound" or "IHttpActionResult" or "HttpResponseMessage" => null,
            _ => CodeText.Written(type),
        };
    }

    [GeneratedRegex("(Services?|Context|Repository|Handler|Client|Factory|Manager|Queries|Options|Settings)$")]
    private static partial Regex ServiceName();

    public static string Clean(string route)
    {
        var parts = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join('/', parts);
    }
}
