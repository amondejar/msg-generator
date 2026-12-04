using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Stratum.Studio.Editor;

/// <summary>A suggestion: the symbol (null for a keyword), how many overloads share its name, its order.</summary>
public sealed record CodeSuggestion(string Label, string Kind, string Sort, ISymbol? Symbol, int Overloads, string? Detail);

/// <summary>What the mouse is over: a signature (C#) and its documentation (Markdown), and the span of the word.</summary>
public sealed record CodeHover(string Signature, string Documentation, TextSpan Span);

/// <summary>A parameter of a signature: its place in the label and its documentation.</summary>
public sealed record CodeParameter(int Start, int End, string Documentation);

public sealed record CodeSignature(string Label, string Documentation, IReadOnlyList<CodeParameter> Parameters);

/// <summary>The overloads that fit the call being typed, the one chosen and the argument the cursor is in.</summary>
public sealed record CodeSignatures(IReadOnlyList<CodeSignature> Signatures, int Active, int Parameter);

/// <summary>An error or warning of the file being edited (lines and columns from 1, as the editor counts them).</summary>
public sealed record CodeProblem(int Line, int Column, int EndLine, int EndColumn, string Code, string Message, bool Error);

/// <summary>
/// The editor's C# features over a compilation: suggestions (members after ".", what's in scope, object initializers,
/// attributes, usings), hover, signature help and the errors of the file while typing.
/// </summary>
public static class CodeFeatures
{
    /// <summary>Over this many suggestions, the detail of each comes when it's selected (not all at once).</summary>
    private const int DetailedUpTo = 400;

    internal static readonly SymbolDisplayFormat Signature = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeContainingType
                       | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeConstantValue,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeNamespaceKeyword,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue
                          | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeExtensionThis,
        localOptions: SymbolDisplayLocalOptions.IncludeType | SymbolDisplayLocalOptions.IncludeConstantValue,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
                              | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier | SymbolDisplayMiscellaneousOptions.AllowDefaultLiteral);

    private static readonly SymbolDisplayFormat Prefix = Signature
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeContainingType)
        .WithKindOptions(SymbolDisplayKindOptions.None);

    private static readonly SymbolDisplayFormat Parameter = Signature
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue
                              | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    private static readonly string[] Keywords =
    [
        "abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false",
        "finally", "fixed", "float", "for", "foreach", "get", "goto", "if", "implicit", "in", "init", "int", "interface",
        "internal", "is", "lock", "long", "nameof", "namespace", "new", "not", "null", "object", "operator", "out",
        "override", "params", "partial", "private", "protected", "public", "readonly", "record", "ref", "required", "return",
        "sbyte", "sealed", "set", "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw",
        "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "var", "virtual", "void",
        "volatile", "when", "where", "while", "with", "yield", "and", "or", "file", "global", "scoped", "dynamic",
    ];

    // ------------------------------------------------------------------ suggestions

    /// <summary>The suggestions at <paramref name="position"/> (the editor filters them by what's typed).</summary>
    public static IReadOnlyList<CodeSuggestion> Complete(SemanticModel model, int position, CancellationToken cancellationToken = default)
    {
        var root = model.SyntaxTree.GetRoot(cancellationToken);
        if (InCommentOrText(root, position))
        {
            return [];
        }

        var left = root.FindToken(Math.Max(0, position - 1));
        var typingWord = left.Span.End == position && (left.IsKind(SyntaxKind.IdentifierToken) || SyntaxFacts.IsKeywordKind(left.Kind()) || SyntaxFacts.IsContextualKeyword(left.Kind()));
        var token = typingWord ? left.GetPreviousToken() : left;

        IEnumerable<(ISymbol Symbol, string Sort)> symbols;
        var keywords = false;
        var attribute = false;
        if (token.IsKind(SyntaxKind.DotToken) || token.IsKind(SyntaxKind.MinusGreaterThanToken))
        {
            symbols = token.Parent switch
            {
                MemberAccessExpressionSyntax access when access.OperatorToken == token => Members(model, access.Expression, position, typesOnly: false),
                // "order." with a declaration on the next line parses as the type "order.var": in code, it's an expression.
                QualifiedNameSyntax name when name.DotToken == token && InCode(name) => AsExpression(model, name.Left, position),
                QualifiedNameSyntax name when name.DotToken == token => Members(model, name.Left, position, typesOnly: true),
                MemberBindingExpressionSyntax binding when binding.Parent?.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } conditional
                    => Instance(model, conditional.Expression, position, unwrapNullable: true),
                _ => [],
            };
            attribute = token.Parent?.FirstAncestorOrSelf<AttributeSyntax>() is not null;
        }
        else if (ObjectInitializer(model, token, position) is { } members)
        {
            symbols = members;
        }
        else if ((token.IsKind(SyntaxKind.OpenBracketToken) || token.IsKind(SyntaxKind.CommaToken)) && token.Parent is AttributeListSyntax)
        {
            var attributeType = model.Compilation.GetTypeByMetadataName("System.Attribute");
            symbols = model.LookupNamespacesAndTypes(position)
                .Where(s => s is INamespaceSymbol || (s is INamedTypeSymbol type && Inherits(type, attributeType)))
                .Select(s => (s, "1"));
            attribute = true;
        }
        else if (token.Parent is UsingDirectiveSyntax || token.IsKind(SyntaxKind.UsingKeyword))
        {
            symbols = model.LookupNamespacesAndTypes(position).OfType<INamespaceSymbol>().Select(s => ((ISymbol)s, "1"));
        }
        else if (token.IsKind(SyntaxKind.NewKeyword) && token.Parent is ObjectCreationExpressionSyntax or BaseObjectCreationExpressionSyntax)
        {
            symbols = model.LookupNamespacesAndTypes(position)
                .Where(s => s is INamespaceSymbol || s is INamedTypeSymbol { IsStatic: false, IsAbstract: false } or INamedTypeSymbol { TypeKind: TypeKind.Struct })
                .Select(s => (s, "1"));
        }
        else
        {
            symbols = InScope(model, position);
            keywords = true;
        }

        return Group(model, position, symbols, keywords, attribute);
    }

    /// <summary>The detail and documentation of one suggestion (when it's selected).</summary>
    public static (string Detail, string Documentation) Describe(CodeSuggestion suggestion, bool english)
    {
        if (suggestion.Symbol is not { } symbol)
        {
            return (suggestion.Label, string.Empty);
        }

        var detail = Display(symbol);
        if (suggestion.Overloads > 1)
        {
            detail += english ? $" (+{suggestion.Overloads - 1} overload(s))" : $" (+{suggestion.Overloads - 1} sobrecarga(s))";
        }

        return (detail, CodeDocs.Describe(symbol, english));
    }

    private static IEnumerable<(ISymbol, string)> Members(SemanticModel model, ExpressionSyntax left, int position, bool typesOnly)
    {
        var symbol = model.GetSymbolInfo(left).Symbol;
        switch (symbol)
        {
            case INamespaceSymbol space:
                return model.LookupNamespacesAndTypes(position, space).Select(s => (s, "1"));
            case ITypeSymbol type when typesOnly:
                return model.LookupNamespacesAndTypes(position, type).Select(s => (s, "1"));
            case ITypeSymbol type when left is not ThisExpressionSyntax and not BaseExpressionSyntax
                                    && model.GetTypeInfo(left).Type is var valueType && (valueType is null || SymbolEqualityComparer.Default.Equals(valueType, type)):
                // Type.Member: the static members and nested types ("Color Color" binds as the value: below).
                return model.LookupStaticMembers(position, type)
                    .Concat(model.LookupNamespacesAndTypes(position, type))
                    .Where(s => s.CanBeReferencedByName)
                    .Select(s => (s, s.ContainingType is { SpecialType: SpecialType.System_Object } ? "2" : "0"));
        }

        return typesOnly ? [] : Instance(model, left, position, unwrapNullable: false);
    }

    /// <summary>Inside a body (a method, a lambda, top-level statements), where a name before "." is usually a value.</summary>
    private static bool InCode(SyntaxNode node) =>
        node.Ancestors().Any(a => a is BlockSyntax or ArrowExpressionClauseSyntax or GlobalStatementSyntax or EqualsValueClauseSyntax)
        && node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is null;

    /// <summary>
    /// <paramref name="left"/> bound as an expression where it is (the parser took it for a type): a namespace, a
    /// type (its static members) or a value (its members).
    /// </summary>
    private static IEnumerable<(ISymbol, string)> AsExpression(SemanticModel model, NameSyntax left, int position)
    {
        var expression = SyntaxFactory.ParseExpression(left.ToString());
        var info = model.GetSpeculativeSymbolInfo(left.SpanStart, expression, SpeculativeBindingOption.BindAsExpression);
        var symbol = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
        switch (symbol)
        {
            case INamespaceSymbol space:
                return model.LookupNamespacesAndTypes(position, space).Select(s => (s, "1"));
            case ITypeSymbol type:
                return model.LookupStaticMembers(position, type)
                    .Concat(model.LookupNamespacesAndTypes(position, type))
                    .Where(s => s.CanBeReferencedByName)
                    .Select(s => (s, s.ContainingType is { SpecialType: SpecialType.System_Object } ? "2" : "0"));
        }

        return InstanceOf(model, model.GetSpeculativeTypeInfo(left.SpanStart, expression, SpeculativeBindingOption.BindAsExpression).Type, position, unwrapNullable: false);
    }

    /// <summary>value.Member: instance members, then extension methods, then object's.</summary>
    private static IEnumerable<(ISymbol, string)> Instance(SemanticModel model, ExpressionSyntax receiver, int position, bool unwrapNullable) =>
        InstanceOf(model, model.GetTypeInfo(receiver).Type, position, unwrapNullable);

    private static IEnumerable<(ISymbol, string)> InstanceOf(SemanticModel model, ITypeSymbol? type, int position, bool unwrapNullable)
    {
        if (unwrapNullable && type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        if (type is null || type.TypeKind == TypeKind.Error)
        {
            return [];
        }

        return model.LookupSymbols(position, type, includeReducedExtensionMethods: true)
            .Where(s => s.CanBeReferencedByName && (!s.IsStatic || s is IMethodSymbol { ReducedFrom: not null }) && s.Kind != SymbolKind.NamedType)
            .Select(s => (s, s switch
            {
                IMethodSymbol { ReducedFrom: not null } => "1",
                { ContainingType.SpecialType: SpecialType.System_Object } => "2",
                _ => "0",
            }));
    }

    /// <summary>Everything in scope: locals and parameters first, then the members of the type, then the rest.</summary>
    private static IEnumerable<(ISymbol, string)> InScope(SemanticModel model, int position)
    {
        var enclosing = model.GetEnclosingSymbol(position);
        var member = enclosing;
        while (member is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction } && member.ContainingSymbol is not null)
        {
            member = member.ContainingSymbol;   // a lambda or local function is as static as the member it's in
        }

        var staticContext = member is { IsStatic: true };
        var container = enclosing?.ContainingType ?? enclosing as INamedTypeSymbol;
        foreach (var symbol in model.LookupSymbols(position))
        {
            if (!symbol.CanBeReferencedByName)
            {
                continue;
            }

            if (staticContext && !symbol.IsStatic && symbol.Kind is SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event
                && symbol is not IMethodSymbol { MethodKind: MethodKind.LocalFunction })
            {
                continue;   // an instance member, from a static method
            }

            var sort = symbol.Kind switch
            {
                SymbolKind.Local or SymbolKind.Parameter or SymbolKind.RangeVariable => "0",
                _ when symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "0",
                _ when container is not null && SymbolEqualityComparer.Default.Equals(symbol.ContainingType, container) => "1",
                SymbolKind.Namespace => "3",
                _ => "2",
            };
            yield return (symbol, sort);
        }
    }

    /// <summary>new Order { | }: the members that can be set (not those already set).</summary>
    private static IEnumerable<(ISymbol, string)>? ObjectInitializer(SemanticModel model, SyntaxToken token, int position)
    {
        if (!(token.IsKind(SyntaxKind.OpenBraceToken) || token.IsKind(SyntaxKind.CommaToken))
            || token.Parent is not InitializerExpressionSyntax initializer
            || !initializer.IsKind(SyntaxKind.ObjectInitializerExpression) && !initializer.IsKind(SyntaxKind.CollectionInitializerExpression)
            || initializer.Parent is not (BaseObjectCreationExpressionSyntax or WithExpressionSyntax))
        {
            return null;
        }

        var type = model.GetTypeInfo(initializer.Parent).Type;
        if (type is null || type.TypeKind == TypeKind.Error
            || initializer.IsKind(SyntaxKind.CollectionInitializerExpression) && type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable))
        {
            return null;   // a collection: its items are expressions
        }

        var assigned = initializer.Expressions.OfType<AssignmentExpressionSyntax>()
            .Select(a => (a.Left as IdentifierNameSyntax)?.Identifier.ValueText)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return model.LookupSymbols(position, type)
            .Where(s => !s.IsStatic && !assigned.Contains(s.Name) && s switch
            {
                IPropertySymbol { SetMethod: { } setter } => model.IsAccessible(position, setter),
                IPropertySymbol { IsReadOnly: true, Type.TypeKind: TypeKind.Class or TypeKind.Interface } => true,   // Items = { … }
                IFieldSymbol { IsReadOnly: false, IsConst: false } => true,
                _ => false,
            })
            .Select(s => (s, "0"));
    }

    /// <summary>One suggestion per name (the overloads together), with its kind and order.</summary>
    private static List<CodeSuggestion> Group(SemanticModel model, int position, IEnumerable<(ISymbol Symbol, string Sort)> symbols, bool keywords, bool attribute)
    {
        var result = new List<CodeSuggestion>();
        var byName = new Dictionary<(string, string), int>();
        foreach (var (symbol, sort) in symbols)
        {
            if (symbol.Name.Length == 0)
            {
                continue;   // the entry point of top-level statements, discards…
            }

            var label = attribute && symbol is INamedTypeSymbol && symbol.Name.EndsWith("Attribute", StringComparison.Ordinal) && symbol.Name.Length > "Attribute".Length
                ? symbol.Name[..^"Attribute".Length]
                : symbol.Name;
            var kind = Kind(symbol);
            if (byName.TryGetValue((label, kind), out var index))
            {
                var known = result[index];
                result[index] = known with { Overloads = known.Overloads + 1, Sort = string.CompareOrdinal(sort, known.Sort) < 0 ? sort : known.Sort };
                continue;
            }

            byName[(label, kind)] = result.Count;
            result.Add(new CodeSuggestion(label, kind, sort, symbol, 1, null));
        }

        if (keywords)
        {
            var names = result.Select(r => r.Label).ToHashSet(StringComparer.Ordinal);
            result.AddRange(Keywords.Where(k => !names.Contains(k)).Select(k => new CodeSuggestion(k, "Keyword", "4", null, 1, null)));
        }

        if (result.Count <= DetailedUpTo)
        {
            for (var i = 0; i < result.Count; i++)
            {
                if (result[i].Symbol is { } symbol)
                {
                    result[i] = result[i] with { Detail = Short(model, position, symbol) };
                }
            }
        }
        else
        {
            for (var i = 0; i < result.Count; i++)
            {
                if (result[i].Symbol is INamedTypeSymbol { ContainingNamespace: { IsGlobalNamespace: false } space })
                {
                    result[i] = result[i] with { Detail = space.ToDisplayString() };
                }
            }
        }

        return result;
    }

    /// <summary>The kind as the editor names it (Monaco's CompletionItemKind).</summary>
    public static string Kind(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "Function",
        IMethodSymbol { MethodKind: MethodKind.Constructor } => "Constructor",
        IMethodSymbol => "Method",
        IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "EnumMember",
        IFieldSymbol { IsConst: true } => "Constant",
        IFieldSymbol => "Field",
        IPropertySymbol => "Property",
        IEventSymbol => "Event",
        ILocalSymbol or IParameterSymbol or IRangeVariableSymbol => "Variable",
        INamespaceSymbol => "Module",
        ITypeParameterSymbol => "TypeParameter",
        INamedTypeSymbol { TypeKind: TypeKind.Interface } => "Interface",
        INamedTypeSymbol { TypeKind: TypeKind.Enum } => "Enum",
        INamedTypeSymbol { TypeKind: TypeKind.Struct } => "Struct",
        INamedTypeSymbol { TypeKind: TypeKind.Delegate } => "Function",
        INamedTypeSymbol => "Class",
        _ => "Text",
    };

    private static string Short(SemanticModel model, int position, ISymbol symbol)
    {
        try
        {
            return symbol switch
            {
                INamespaceSymbol => symbol.ToDisplayString(),
                INamedTypeSymbol type => type.ToMinimalDisplayString(model, position, Signature) is var shown && type.ContainingNamespace is { IsGlobalNamespace: false } space
                    ? $"{shown} ({space.ToDisplayString()})"
                    : type.ToMinimalDisplayString(model, position, Signature),
                _ => symbol.ToMinimalDisplayString(model, position, Signature),
            };
        }
        catch (ArgumentOutOfRangeException)
        {
            return symbol.ToDisplayString(Signature);
        }
    }

    private static string Display(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { ReducedFrom: not null } method => "(extension) " + method.ToDisplayString(Signature),
        _ => symbol.ToDisplayString(Signature),
    };

    private static bool Inherits(INamedTypeSymbol type, INamedTypeSymbol? baseType)
    {
        for (var current = type.BaseType; current is not null && baseType is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Inside a comment or a string's text: nothing to suggest there.</summary>
    internal static bool InCommentOrText(SyntaxNode root, int position)
    {
        if (position <= 0)
        {
            return false;
        }

        var trivia = root.FindTrivia(position - 1, findInsideTrivia: true);
        if (trivia.Span.Contains(position - 1) && trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
                or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia)
        {
            return true;
        }

        var token = root.FindToken(position - 1, findInsideTrivia: true);
        if (token.Parent?.FirstAncestorOrSelf<DocumentationCommentTriviaSyntax>(ascendOutOfTrivia: false) is not null)
        {
            return true;
        }

        return token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or SyntaxKind.InterpolatedStringTextToken
                   or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8StringLiteralToken
               && token.SpanStart < position && (position < token.Span.End || token.IsKind(SyntaxKind.InterpolatedStringTextToken) || !Closed(token));

        static bool Closed(SyntaxToken token) => token.Text.Length >= 2 && token.Text[^1] is '"' or '\'';
    }

    // ------------------------------------------------------------------ hover

    /// <summary>The signature and documentation of what's at <paramref name="position"/>.</summary>
    public static CodeHover? Hover(SemanticModel model, int position, bool english, CancellationToken cancellationToken = default)
    {
        var root = model.SyntaxTree.GetRoot(cancellationToken);
        var token = root.FindToken(position);
        if (!(token.IsKind(SyntaxKind.IdentifierToken) || SyntaxFacts.IsPredefinedType(token.Kind()) || token.IsKind(SyntaxKind.ThisKeyword)
              || token.IsKind(SyntaxKind.BaseKeyword) || token.IsKind(SyntaxKind.NewKeyword)) || token.Parent is null)
        {
            return null;
        }

        var node = token.Parent;
        var info = model.GetSymbolInfo(node, cancellationToken);
        var symbol = info.Symbol ?? model.GetDeclaredSymbol(node, cancellationToken) ?? info.CandidateSymbols.FirstOrDefault();
        if (symbol is null && node is ObjectCreationExpressionSyntax creation)
        {
            symbol = model.GetSymbolInfo(creation, cancellationToken).Symbol;
        }

        if (symbol is null)
        {
            return null;
        }

        var signature = symbol switch
        {
            ILocalSymbol => (english ? "(local variable) " : "(variable local) ") + symbol.ToDisplayString(Signature),
            IParameterSymbol => (english ? "(parameter) " : "(parámetro) ") + symbol.ToDisplayString(Signature),
            IRangeVariableSymbol => (english ? "(range variable) " : "(variable de rango) ") + symbol.ToDisplayString(Signature),
            IMethodSymbol { ReducedFrom: not null } => (english ? "(extension) " : "(extensión) ") + symbol.ToDisplayString(Signature),
            _ => symbol.ToDisplayString(Signature),
        };
        if (info.Symbol is null && info.CandidateSymbols.Length > 1)
        {
            signature += english ? $" (+{info.CandidateSymbols.Length - 1} overload(s))" : $" (+{info.CandidateSymbols.Length - 1} sobrecarga(s))";
        }

        return new CodeHover(signature, CodeDocs.Describe(symbol, english), token.Span);
    }

    // ------------------------------------------------------------------ signature help

    /// <summary>The overloads of the call (or new, or attribute) around <paramref name="position"/>.</summary>
    public static CodeSignatures? Signatures(SemanticModel model, int position, CancellationToken cancellationToken = default)
    {
        var root = model.SyntaxTree.GetRoot(cancellationToken);
        var token = root.FindToken(Math.Max(0, position - 1));
        foreach (var node in token.Parent?.AncestorsAndSelf() ?? [])
        {
            if (node is ArgumentListSyntax arguments && Inside(arguments.OpenParenToken, arguments.CloseParenToken, position))
            {
                var (group, chosen) = arguments.Parent switch
                {
                    InvocationExpressionSyntax call => (model.GetMemberGroup(call.Expression, cancellationToken).OfType<IMethodSymbol>().ToList(), model.GetSymbolInfo(call, cancellationToken)),
                    BaseObjectCreationExpressionSyntax creation => (Constructors(model, position, model.GetTypeInfo(creation, cancellationToken).Type), model.GetSymbolInfo(creation, cancellationToken)),
                    ConstructorInitializerSyntax initializer => (Candidates(model.GetSymbolInfo(initializer, cancellationToken)), model.GetSymbolInfo(initializer, cancellationToken)),
                    PrimaryConstructorBaseTypeSyntax primary => (Candidates(model.GetSymbolInfo(primary, cancellationToken)), model.GetSymbolInfo(primary, cancellationToken)),
                    _ => ([], default),
                };
                return Build(model, group, chosen, arguments.Arguments, position);
            }

            if (node is AttributeArgumentListSyntax attributeArguments && Inside(attributeArguments.OpenParenToken, attributeArguments.CloseParenToken, position)
                && attributeArguments.Parent is AttributeSyntax attribute)
            {
                var chosen = model.GetSymbolInfo(attribute, cancellationToken);
                var type = (chosen.Symbol ?? chosen.CandidateSymbols.FirstOrDefault())?.ContainingType;
                return Build(model, Constructors(model, position, type), chosen, attributeArguments.Arguments, position);
            }

            if (node is StatementSyntax or MemberDeclarationSyntax)
            {
                break;
            }
        }

        return null;
    }

    private static List<IMethodSymbol> Constructors(SemanticModel model, int position, ITypeSymbol? type) =>
        type is INamedTypeSymbol named ? [.. named.InstanceConstructors.Where(c => model.IsAccessible(position, c))] : [];

    private static List<IMethodSymbol> Candidates(SymbolInfo info) =>
        info.Symbol is IMethodSymbol { ContainingType: { } type } ? [.. type.InstanceConstructors] : [.. info.CandidateSymbols.OfType<IMethodSymbol>()];

    private static CodeSignatures? Build<TArgument>(SemanticModel model, List<IMethodSymbol> group, SymbolInfo chosen, SeparatedSyntaxList<TArgument> arguments, int position)
        where TArgument : SyntaxNode
    {
        if (group.Count == 0)
        {
            return null;
        }

        var index = arguments.GetSeparators().Count(s => s.SpanStart < position);
        var name = index < arguments.Count
            ? arguments[index] switch
            {
                ArgumentSyntax { NameColon: { } colon } => colon.Name.Identifier.ValueText,
                AttributeArgumentSyntax { NameColon: { } colon } => colon.Name.Identifier.ValueText,
                _ => null,
            }
            : null;

        var ordered = group.Distinct<IMethodSymbol>(SymbolEqualityComparer.Default).OrderBy(m => m.Parameters.Length).ToList();
        var picked = chosen.Symbol as IMethodSymbol;
        var active = picked is null ? -1 : ordered.FindIndex(m => SymbolEqualityComparer.Default.Equals(m, picked) || SymbolEqualityComparer.Default.Equals(m, picked.ReducedFrom) || SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, picked.OriginalDefinition));
        if (active < 0)
        {
            // Not chosen yet (the call is being typed): the one the arguments typed so far fit best.
            var typed = arguments.Take(index).Select(a => a switch
            {
                ArgumentSyntax argument => model.GetTypeInfo(argument.Expression).Type,
                AttributeArgumentSyntax argument => model.GetTypeInfo(argument.Expression).Type,
                _ => null,
            }).ToList();
            var best = int.MinValue;
            for (var i = 0; i < ordered.Count; i++)
            {
                var candidate = ordered[i];
                if (candidate.Parameters.Length <= index && candidate.Parameters.LastOrDefault()?.IsParams != true)
                {
                    continue;
                }

                var score = 0;
                for (var a = 0; a < typed.Count && a < candidate.Parameters.Length; a++)
                {
                    if (typed[a] is not { } argumentType)
                    {
                        continue;
                    }

                    var conversion = model.Compilation.ClassifyConversion(argumentType, candidate.Parameters[a].Type);
                    score += conversion.IsIdentity ? 3 : conversion.IsImplicit && !conversion.IsUserDefined ? 1 : -100;
                }

                if (score > best)
                {
                    (best, active) = (score, i);
                }
            }

            active = Math.Max(0, active);
        }

        var signatures = ordered.Select(Describe).ToList();
        var method = ordered[active];
        var parameter = name is not null
            ? method.Parameters.Select(p => p.Name).ToList().IndexOf(name)
            : method.Parameters.Length > 0 && index >= method.Parameters.Length && method.Parameters[^1].IsParams ? method.Parameters.Length - 1 : index;
        return new CodeSignatures(signatures, active, parameter);
    }

    private static CodeSignature Describe(IMethodSymbol method)
    {
        var prefix = method.MethodKind == MethodKind.Constructor
            ? method.ContainingType.ToDisplayString(Signature)
            : method.ToDisplayString(Prefix);
        var label = new System.Text.StringBuilder(prefix).Append('(');
        var parameters = new List<CodeParameter>();
        foreach (var parameter in method.Parameters)
        {
            if (parameters.Count > 0)
            {
                label.Append(", ");
            }

            var start = label.Length;
            label.Append(parameter.ToDisplayString(Parameter));
            parameters.Add(new CodeParameter(start, label.Length, CodeDocs.Parameter(method.ReducedFrom ?? method, parameter.Name)));
        }

        label.Append(')');
        return new CodeSignature(label.ToString(), CodeDocs.Summary(method), parameters);
    }

    private static bool Inside(SyntaxToken open, SyntaxToken close, int position) =>
        position > open.SpanStart && (close.IsMissing || position <= close.SpanStart);

    // ------------------------------------------------------------------ errors

    /// <summary>The compiler's errors and warnings in this file (the analyzers' come with "Compilar").</summary>
    public static IReadOnlyList<CodeProblem> Problems(SemanticModel model, CancellationToken cancellationToken = default)
    {
        var options = model.Compilation.Options.SpecificDiagnosticOptions;
        var text = model.SyntaxTree.GetText(cancellationToken);
        return [.. model.GetDiagnostics(cancellationToken: cancellationToken)
            .Where(d => d.Severity >= DiagnosticSeverity.Warning && !d.IsSuppressed && d.Location.IsInSource
                        && d.Location.SourceTree == model.SyntaxTree
                        && !(options.TryGetValue(d.Id, out var report) && report == ReportDiagnostic.Suppress))
            .OrderBy(d => d.Location.SourceSpan.Start)
            .Take(200)
            .Select(d =>
            {
                var span = d.Location.SourceSpan;
                var start = text.Lines.GetLinePosition(span.Start);
                var end = text.Lines.GetLinePosition(span.End);
                return new CodeProblem(start.Line + 1, start.Character + 1, end.Line + 1, end.Character + 1, d.Id,
                    d.GetMessage(System.Globalization.CultureInfo.InvariantCulture), d.Severity == DiagnosticSeverity.Error);
            })];
    }

    /// <summary>A line and column of the editor (from 1) as a position in the text.</summary>
    public static int Position(SourceText text, int line, int column)
    {
        if (text.Lines.Count == 0)
        {
            return 0;
        }

        var row = text.Lines[Math.Clamp(line - 1, 0, text.Lines.Count - 1)];
        return Math.Clamp(row.Start + Math.Max(0, column - 1), row.Start, row.End);
    }

    /// <summary>A span as the editor's lines and columns (from 1).</summary>
    public static (int Line, int Column, int EndLine, int EndColumn) Range(SourceText text, TextSpan span)
    {
        var start = text.Lines.GetLinePosition(span.Start);
        var end = text.Lines.GetLinePosition(span.End);
        return (start.Line + 1, start.Character + 1, end.Line + 1, end.Character + 1);
    }
}
