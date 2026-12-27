using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>What pieces of code say, for the readers: the value of a text, the name of a type, the data of a class.</summary>
internal static partial class CodeText
{
    /// <summary>
    /// The text an expression is worth, following constants, fields with their value next to them or set in the constructor,
    /// and methods that only make the text; {?} for what isn't known.
    /// </summary>
    public static string Text(ExpressionSyntax? expression, SystemSources sources, int depth = 0, Dictionary<string, string>? given = null)
    {
        if (expression is null || depth > 8)
        {
            return Unknown;
        }

        string Of(ExpressionSyntax? e) => Text(e, sources, depth + 1, given);
        var model = sources.Model(expression);
        if (model.GetConstantValue(expression) is { HasValue: true, Value: string constant })
        {
            return constant;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax p:
                return Of(p.Expression);
            case AwaitExpressionSyntax a:
                return Of(a.Expression);
            case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } sure:
                return Of(sure.Operand);
            case InterpolatedStringExpressionSyntax interpolated:
                return string.Concat(interpolated.Contents.Select(c => c switch
                {
                    InterpolatedStringTextSyntax t => t.TextToken.ValueText.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal),
                    InterpolationSyntax i => Of(i.Expression),
                    _ => string.Empty,
                }));
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } sum:
                return Of(sum.Left) + Of(sum.Right);
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Empty", Expression: PredefinedTypeSyntax or IdentifierNameSyntax { Identifier.ValueText: "String" } }:
                return string.Empty;
            case BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [var uri, ..] } when model.GetTypeInfo(expression).Type?.Name == "Uri":
                return Of(uri.Expression);
            case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }, ArgumentList.Arguments: [var named] }:
                return named.Expression is MemberAccessExpressionSyntax m ? m.Name.Identifier.ValueText : named.Expression.ToString();
            // uri.TrimEnd('&', '?'), QueryHelpers.AddQueryString(uri, …)
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Trim" or "TrimEnd" or "TrimStart" or "ToString" or "ToLower" or "ToLowerInvariant", Expression: var trimmed } }:
                return Of(trimmed);
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "AddQueryString" }, ArgumentList.Arguments: [var uri, ..] }:
                return Of(uri.Expression);
        }

        var symbol = model.GetSymbolInfo(expression).Symbol;
        if (symbol is IParameterSymbol parameter && given is not null && given.TryGetValue(parameter.Name, out var value))
        {
            return value;
        }

        // API.Orders.Get(baseUri, id) => $"{baseUri}/orders/{id}": a method that only makes the text.
        if (expression is InvocationExpressionSyntax made && symbol is IMethodSymbol { ReturnType.SpecialType: SpecialType.System_String, DeclaringSyntaxReferences: [var body] } method)
        {
            var returned = body.GetSyntax() switch
            {
                MethodDeclarationSyntax { ExpressionBody.Expression: var e } => e,
                LocalFunctionStatementSyntax { ExpressionBody.Expression: var e } => e,
                var other => other.DescendantNodes().OfType<ReturnStatementSyntax>().LastOrDefault()?.Expression,
            };
            var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in method.Parameters)
            {
                var argument = made.ArgumentList.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == p.Name) ?? made.ArgumentList.Arguments.ElementAtOrDefault(p.Ordinal);
                arguments[p.Name] = argument is null ? Unknown : Of(argument.Expression);
            }

            return returned is null ? Unknown : Text(returned, sources, depth + 1, arguments);
        }

        // A field or a property with its value next to it, or given once in the constructor.
        if (symbol is (IFieldSymbol or IPropertySymbol or ILocalSymbol) and { DeclaringSyntaxReferences: [var reference] })
        {
            var declared = reference.GetSyntax();
            var written = declared switch
            {
                VariableDeclaratorSyntax { Initializer.Value: var v } => v,
                PropertyDeclarationSyntax { Initializer.Value: var v } => v,
                PropertyDeclarationSyntax { ExpressionBody.Expression: var v } => v,
                _ => null,
            };
            if (written is null && symbol is not ILocalSymbol && symbol.ContainingType.DeclaringSyntaxReferences is [var type]
                && type.GetSyntax().DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => (a.Left is MemberAccessExpressionSyntax { Name: var n } ? n : a.Left as SimpleNameSyntax)?.Identifier.ValueText == symbol.Name).Take(2).ToList() is [var once])
            {
                written = once.Right;
            }

            if (written is not null)
            {
                return Text(written, sources, depth + 1, symbol is ILocalSymbol ? given : null);
            }
        }

        return Unknown;
    }

    public const string Unknown = "{?}";

    /// <summary>The name of a type without its arguments, also when it's in a package that isn't here.</summary>
    public static string NameOf(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => NameOf(q.Right),
        AliasQualifiedNameSyntax a => NameOf(a.Name),
        SimpleNameSyntax s => s.Identifier.ValueText,
        NullableTypeSyntax n => NameOf(n.ElementType),
        _ => type.ToString(),
    };

    public static IReadOnlyList<TypeSyntax> ArgumentsOf(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => ArgumentsOf(q.Right),
        AliasQualifiedNameSyntax a => ArgumentsOf(a.Name),
        GenericNameSyntax g => g.TypeArgumentList.Arguments,
        NullableTypeSyntax n => ArgumentsOf(n.ElementType),
        _ => [],
    };

    public static AttributeSyntax? Attribute(MemberDeclarationSyntax member, params string[] names) => Attributes(member, names).FirstOrDefault();

    public static IEnumerable<AttributeSyntax> Attributes(MemberDeclarationSyntax member, params string[] names) =>
        member.AttributeLists.SelectMany(l => l.Attributes).Where(a => NameOf(a.Name) is var n && names.Any(x => n == x || n == x + "Attribute"));

    public static ExpressionSyntax? Argument(AttributeSyntax? attribute, int index = 0) =>
        attribute?.ArgumentList?.Arguments.Where(a => a.NameEquals is null).ElementAtOrDefault(index)?.Expression;

    /// <summary>The bases of a class, up to the first one that isn't in the code: its own names, whatever package they come from.</summary>
    public static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type)
    {
        for (var at = type.BaseType; at is not null && at.SpecialType != SpecialType.System_Object; at = at.BaseType)
        {
            yield return at;
        }
    }

    /// <summary>What a type is called for the reader: Guid, Dictionary&lt;Guid, int&gt;, OrderStatus.</summary>
    public static string Display(ITypeSymbol type) =>
        Namespace().Replace(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).TrimEnd('?'), string.Empty);

    /// <summary>A type as it's written, without its namespaces.</summary>
    public static string Written(TypeSyntax type) => Namespace().Replace(type.ToString(), string.Empty);

    [GeneratedRegex(@"\b(?:\w+\.)+(?=\w)")]
    private static partial Regex Namespace();

    /// <summary>The data of a class: its public properties, the ones of its bases too.</summary>
    public static IReadOnlyList<ReadField> Fields(INamedTypeSymbol type)
    {
        var fields = new List<ReadField>();
        foreach (var at in Bases(type).Where(b => b.DeclaringSyntaxReferences.Length > 0).Reverse().Append(type))
        {
            foreach (var property in at.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.GetMethod is null || property.DeclaredAccessibility != Accessibility.Public || property.Name == "EqualityContract"
                    || Computed(property) || Told(property.Type) || fields.Any(f => f.Name == property.Name))
                {
                    continue;
                }

                fields.Add(Ruled(Field(property.Name, property.Type), property));
            }

            // Public fields (rare, but there are): the old way.
            fields.AddRange(at.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst && f.DeclaredAccessibility == Accessibility.Public && !f.IsImplicitlyDeclared && fields.All(x => x.Name != f.Name))
                .Select(f => Field(f.Name, f.Type)));
        }

        return fields;
    }

    public static ReadField Field(string name, ITypeSymbol type)
    {
        var nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var inner] })
        {
            (type, nullable) = (inner, true);
        }

        var item = Item(type);
        var element = item ?? type;
        if (Wrapped(element) is { } value)
        {
            return new ReadField(name, Display(value.Type), nullable && item is null, item is not null) { Wrapper = element.Name };
        }

        var target = element is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } own ? own.Name : null;
        return new ReadField(name, Display(element), nullable && item is null, item is not null, target)
        {
            Unsaid = item is null && type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.None,
        };
    }

    // [Required], [MaxLength(50)], [Range(1, 10)]: the rules written next to it (or in the parameter of its record).
    private static ReadField Ruled(ReadField field, IPropertySymbol property)
    {
        var lists = property.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).SelectMany(s => s switch
        {
            PropertyDeclarationSyntax p => p.AttributeLists, ParameterSyntax p => p.AttributeLists, _ => default(SyntaxList<AttributeListSyntax>),
        });
        foreach (var attribute in lists.SelectMany(l => l.Attributes))
        {
            var arguments = attribute.ArgumentList?.Arguments.Where(a => a.NameEquals is null).Select(a => a.Expression.ToString().TrimEnd('m', 'M', 'd', 'D')).ToList() ?? [];
            decimal? Number(int at) => arguments.Count > at && decimal.TryParse(arguments[at], System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
            field = NameOf(attribute.Name).Replace("Attribute", string.Empty, StringComparison.Ordinal) switch
            {
                "Required" => field with { Required = true },
                "MaxLength" or "StringLength" when Number(0) is { } max => field with { MaxLength = (int)max },
                "Range" when arguments.Count == 2 => field with { Min = Number(0), Max = Number(1) },
                _ => field,
            };
        }

        return property.IsRequired ? field with { Required = true } : field;
    }

    /// <summary>What a list is of (List&lt;OrderItem&gt; → OrderItem), or null if it isn't one.</summary>
    public static ITypeSymbol? Item(ITypeSymbol type) =>
        type is IArrayTypeSymbol array ? array.ElementType.SpecialType == SpecialType.System_Byte ? null : array.ElementType
        : type is INamedTypeSymbol { TypeArguments: [var one] } named && named.Name is "List" or "IList" or "ICollection" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection" or "HashSet" or "ISet" or "Collection" or "ObservableCollection" or "ImmutableList" or "ImmutableArray"
            ? ((INamedTypeSymbol)type).TypeArguments[0]
            : null;

    /// <summary>CustomerId(Guid Value), Email(string Value): a class with one simple value inside, or null.</summary>
    public static IPropertySymbol? Wrapped(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false, IsGenericType: false, DeclaringSyntaxReferences.Length: > 0 } own || Bases(own).Any(b => b.Name is "Entity" or "AggregateRoot" or "Enumeration" or "BaseEntity"))
        {
            return null;
        }

        var kept = Bases(own).Append(own).SelectMany(t => t.GetMembers().OfType<IPropertySymbol>()).Where(p => p is { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public } && p.Name != "EqualityContract").ToList();
        return kept is [var only] && only.Name is "Value" or "Id" or "Address" or "Name" or "Code" or "Number" && kept[0].Type is var t
               && (t.SpecialType is not SpecialType.None and not SpecialType.System_Object || t.Name is "Guid" or "DateOnly" or "TimeOnly" or "DateTimeOffset" or "TimeSpan") && Item(t) is null ? kept[0] : null;
    }

    // What happened to it, waiting to be told: not its data.
    private static bool Told(ITypeSymbol type) => IsTold(Item(type) ?? type);

    public static bool IsTold(ITypeSymbol type) => EventName().IsMatch(type.Name) || type.Name.EndsWith("DomainEvent", StringComparison.Ordinal);

    [GeneratedRegex("^(INotification|I?(Domain)?Event(Base)?|I?DomainEvent\\w*)$")]
    private static partial Regex EventName();

    // "public decimal Total => Lines.Sum(...)": worked out, not kept. A get that gives a private list is kept.
    private static bool Computed(IPropertySymbol property)
    {
        if (property.SetMethod is not null || property.DeclaringSyntaxReferences is not [var reference] || reference.GetSyntax() is not PropertyDeclarationSyntax syntax)
        {
            return false;
        }

        var body = syntax.ExpressionBody?.Expression ?? syntax.AccessorList?.Accessors.FirstOrDefault()?.ExpressionBody?.Expression;
        return body is not null && Item(property.Type) is null && body is not IdentifierNameSyntax;
    }

    /// <summary>A line of code, as it's written, to show it.</summary>
    public static string Line(SyntaxNode node)
    {
        var line = node.SyntaxTree.GetText().Lines[node.GetLocation().GetLineSpan().StartLinePosition.Line].ToString().Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    public static string Method(SyntaxNode node)
    {
        var text = new StringBuilder();
        foreach (var at in node.AncestorsAndSelf())
        {
            if (at is BaseMethodDeclarationSyntax method)
            {
                text.Insert(0, method is MethodDeclarationSyntax m ? "." + m.Identifier.ValueText : string.Empty);
            }
            else if (at is TypeDeclarationSyntax type)
            {
                return type.Identifier.ValueText + text;
            }
        }

        return text.Length == 0 ? "Program" : text.ToString().TrimStart('.');
    }
}
