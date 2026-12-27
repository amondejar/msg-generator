using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>The data: the entities of the Entity Framework contexts, and the documents of MongoDB and Marten.</summary>
internal sealed class DataReader(SystemSources sources)
{
    private static readonly string[] Plumbing = ["Outbox", "Inbox", "IntegrationEventLog", "ProcessedMessage", "PersistMessage", "InternalCommand", "ReceivedMessage", "ClientRequest", "DataProtectionKey"];

    public (List<ReadEntity> Entities, List<ReadEnum> Enums) Read(IReadOnlyList<SyntaxTree> trees, List<Doubt> doubts)
    {
        var found = new Dictionary<string, (INamedTypeSymbol Type, string? Table, string Store, SyntaxNode At, Certainty Certainty)>(StringComparer.Ordinal);
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        var hidden = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var rules = new Dictionary<(string Entity, string Field), Func<ReadField, ReadField>>();
        void Add(TypeSyntax type, string? table, string store, SyntaxNode at, Certainty certainty)
        {
            if (sources.Model(type).GetTypeInfo(type).Type is not INamedTypeSymbol { TypeKind: not TypeKind.TypeParameter } symbol)
            {
                return;
            }

            if (symbol.DeclaringSyntaxReferences.Length == 0)
            {
                if (symbol.TypeKind == TypeKind.Error && !Plumbing.Any(p => symbol.Name.Contains(p, StringComparison.OrdinalIgnoreCase)))
                {
                    doubts.Add(new Doubt("data", $"La clase {symbol.Name} se guarda, pero no está en el código leído (será de un paquete)", $"The class {symbol.Name} is kept, but it isn't in the code that was read (a package, probably)", CodeText.Line(at), sources.Place(at)));
                }

                return;
            }

            if (Plumbing.Any(p => symbol.Name.Contains(p, StringComparison.OrdinalIgnoreCase)))
            {
                return;   // the outbox and the like: Stratum has its own
            }

            found.TryAdd(symbol.Name, (symbol, table, store, at, certainty));
        }

        foreach (var root in trees.Select(t => t.GetRoot()))
        {
            foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var symbol = sources.Model(type).GetDeclaredSymbol(type);
                if (symbol is null)
                {
                    continue;
                }

                var context = CodeText.Bases(symbol).Any(b => b.Name.EndsWith("DbContext", StringComparison.Ordinal) || b.Name.EndsWith("DbContextBase", StringComparison.Ordinal));
                foreach (var property in type.Members.OfType<PropertyDeclarationSyntax>())
                {
                    if (CodeText.NameOf(property.Type) is "DbSet" or "IDbSet" && CodeText.ArgumentsOf(property.Type) is [var entity] && (context || type is InterfaceDeclarationSyntax))
                    {
                        Add(entity, property.Identifier.ValueText, "Entity Framework", property, Certainty.Sure);
                    }
                    else if (CodeText.NameOf(property.Type) == "IMongoCollection" && CodeText.ArgumentsOf(property.Type) is [var document])
                    {
                        Add(document, property.Identifier.ValueText, "MongoDB", property, Certainty.Sure);
                    }
                }

                // IdentityDbContext<ApplicationUser>: the people, with ASP.NET Core Identity.
                foreach (var user in CodeText.Bases(symbol).Where(b => b.Name == "IdentityDbContext").SelectMany(b => b.TypeArguments).OfType<INamedTypeSymbol>().Where(t => t.DeclaringSyntaxReferences.Length > 0))
                {
                    found.TryAdd(user.Name, (user, null, "Entity Framework", type, Certainty.Sure));
                }

                // IEntityTypeConfiguration<Order>: an entity too, and its table.
                if (type.BaseList?.Types.Select(t => t.Type).FirstOrDefault(t => CodeText.NameOf(t) == "IEntityTypeConfiguration") is { } configuration && CodeText.ArgumentsOf(configuration) is [var configured])
                {
                    Add(configured, null, "Entity Framework", type, Certainty.Sure);
                    Configured(type, CodeText.NameOf(configured), tables, parts, hidden, rules);
                }

                if (context)
                {
                    foreach (var call in type.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (call.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "Entity", TypeArgumentList.Arguments: [var modelled] } })
                        {
                            Add(modelled, null, "Entity Framework", call, Certainty.Sure);
                            Configured(call.FirstAncestorOrSelf<StatementSyntax>() ?? (SyntaxNode)call, CodeText.NameOf(modelled), tables, parts, hidden, rules);
                        }
                    }
                }
            }

            // Marten and MongoDB, used without a context: session.Store(product), session.Query<Product>(), database.GetCollection<Product>("products").
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax { Name: var name, Expression: var receiver })
                {
                    continue;
                }

                if (name is GenericNameSyntax { Identifier.ValueText: "GetCollection", TypeArgumentList.Arguments: [var document] })
                {
                    Add(document, call.ArgumentList.Arguments.FirstOrDefault() is { } collection ? CodeText.Text(collection.Expression, sources) : null, "MongoDB", call, Certainty.Sure);
                }
                else if (name.Identifier.ValueText is "Store" or "Query" or "LoadAsync" or "Insert" or "Update" or "Delete"
                         && sources.Model(receiver).GetTypeInfo(receiver).Type?.Name is "IDocumentSession" or "IQuerySession" or "IDocumentStore")
                {
                    if (name is GenericNameSyntax { TypeArgumentList.Arguments: [var stored, ..] })
                    {
                        Add(stored, null, "Marten (PostgreSQL)", call, Certainty.Sure);
                    }
                    else if (call.ArgumentList.Arguments is [var argument, ..] && sources.Model(argument).GetTypeInfo(argument.Expression).Type is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } kept)
                    {
                        found.TryAdd(kept.Name, (kept, null, "Marten (PostgreSQL)", call, Certainty.Sure));
                    }
                }
            }
        }

        // What only the configuration says it's made of (a private list).
        foreach (var root in trees.Select(t => t.GetRoot()))
        {
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (Owned(call) is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } owned && parts.TryGetValue(owned.Name, out var of) && found.TryGetValue(of, out var whole) && CodeText.Wrapped(owned) is null)
                {
                    found.TryAdd(owned.Name, (owned, null, whole.Store, call, Certainty.Sure));
                }
            }
        }

        // What an entity is made of: the classes of its lists and its references that aren't entities of their own.
        var pending = new Queue<(INamedTypeSymbol Type, string Owner, string Store)>(found.Values.SelectMany(f => Parts(f.Type).Select(p => (p, f.Type.Name, f.Store))));
        while (pending.TryDequeue(out var part))
        {
            if (found.TryAdd(part.Type.Name, (part.Type, null, part.Store, part.Type.DeclaringSyntaxReferences[0].GetSyntax(), Certainty.Deduced)))
            {
                parts.TryAdd(part.Type.Name, part.Owner);
                foreach (var next in Parts(part.Type))
                {
                    pending.Enqueue((next, part.Type.Name, part.Store));
                }
            }
        }

        // The base of some comes from a package: what it keeps isn't seen.
        foreach (var hiddenBase in found.Values.Where(f => f.Certainty == Certainty.Sure).SelectMany(f => CodeText.Bases(f.Type).Where(b => b.TypeKind == TypeKind.Error).Select(b => (Base: b.Name, f.Type))).GroupBy(b => b.Base, StringComparer.Ordinal))
        {
            var place = hiddenBase.First().Type.DeclaringSyntaxReferences[0].GetSyntax();
            var names = string.Join(", ", hiddenBase.Select(b => b.Type.Name).Distinct());
            doubts.Add(new Doubt("data", $"{names}: hereda de {hiddenBase.Key}, que no está en el código (será de un paquete). Puede guardar datos que aquí no se ven", $"{names}: based on {hiddenBase.Key}, which isn't in the code (a package, probably). It may keep data that isn't seen here", CodeText.Line(place), sources.Place(place)));
        }

        var enums = new Dictionary<string, ReadEnum>(StringComparer.Ordinal);
        var entities = new List<ReadEntity>();
        foreach (var (name, (type, table, store, at, certainty)) in found)
        {
            var fields = CodeText.Fields(type).ToList();
            if (hidden.TryGetValue(name, out var own))
            {
                foreach (var field in CodeText.Bases(type).Append(type).SelectMany(t => t.GetMembers().OfType<IFieldSymbol>()).Where(f => own.Contains(f.Name)))
                {
                    var called = char.ToUpperInvariant(field.Name[1]) + field.Name[2..];
                    if (fields.All(f => f.Name != called && f.Name != "Get" + called))
                    {
                        fields.Add(CodeText.Field(called, field.Type));
                    }
                }
            }

            foreach (var value in Types(type).Where(t => t.TypeKind == TypeKind.Enum && t.DeclaringSyntaxReferences.Length > 0))
            {
                enums.TryAdd(value.Name, new ReadEnum(value.Name, [.. value.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsConst).Select(f => f.Name)], sources.Place(value.DeclaringSyntaxReferences[0].GetSyntax())));
            }

            for (var i = 0; i < fields.Count; i++)
            {
                fields[i] = rules.TryGetValue((name, fields[i].Name), out var rule) ? rule(fields[i]) : fields[i];
            }

            var place = type.DeclaringSyntaxReferences[0].GetSyntax();
            entities.Add(new ReadEntity(name, fields, sources.Place(place is TypeDeclarationSyntax t ? t.Identifier.GetLocation() : place.GetLocation()), tables.ContainsKey(name) ? Certainty.Sure : certainty)
            {
                Table = tables.GetValueOrDefault(name) ?? table,
                Store = store,
                PartOf = parts.GetValueOrDefault(name),
                Behavior = [.. type.GetMembers().OfType<IMethodSymbol>().Where(m => m is { MethodKind: MethodKind.Ordinary, DeclaredAccessibility: Accessibility.Public, IsImplicitlyDeclared: false, IsOverride: false }).Select(m => m.Name).Distinct()],
            });
        }

        return (entities, [.. enums.Values.OrderBy(e => e.Name, StringComparer.Ordinal)]);
    }

    // builder.ToTable("orders"); builder.OwnsOne(o => o.Address); builder.OwnsMany<OrderLine>("_lines", l => …): what the configuration says of it.
    private void Configured(SyntaxNode where, string entity, Dictionary<string, string> tables, Dictionary<string, string> parts, Dictionary<string, HashSet<string>> hidden,
        Dictionary<(string Entity, string Field), Func<ReadField, ReadField>> rules)
    {
        foreach (var call in where.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax { Name: var name })
            {
                continue;
            }

            // Inside the lambda of an owned type it's about that one.
            var about = call.Ancestors().TakeWhile(a => a != where).OfType<InvocationExpressionSyntax>().Where(a => a.ArgumentList.Span.Contains(call.Span)).Select(Owned).FirstOrDefault(o => o is not null)?.Name ?? entity;
            if (name.Identifier.ValueText == "ToTable" && call.ArgumentList.Arguments is [var table, ..] && CodeText.Text(table.Expression, sources) is var written && written != CodeText.Unknown)
            {
                tables.TryAdd(about, written);
            }
            else if (name.Identifier.ValueText is "HasMaxLength" or "IsRequired" or "IsUnique")
            {
                // builder.Property(o => o.Name).IsRequired().HasMaxLength(50); builder.HasIndex(o => o.Code).IsUnique();
                var unique = name.Identifier.ValueText == "IsUnique";
                ExpressionSyntax? at = call;
                while (at is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax before } && before.Name.Identifier.ValueText != (unique ? "HasIndex" : "Property"))
                {
                    at = before.Expression;
                }

                if (at is InvocationExpressionSyntax { ArgumentList.Arguments: [var chosen, ..] } && call.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString() is var value && value != "false"
                    && (chosen.Expression switch { LambdaExpressionSyntax { Body: MemberAccessExpressionSyntax m } => m.Name.Identifier.ValueText, LiteralExpressionSyntax { Token.Value: string s } => s.TrimStart('_'), _ => null }) is { Length: > 0 } field)
                {
                    var key = (about, char.ToUpperInvariant(field[0]) + field[1..]);
                    var earlier = rules.GetValueOrDefault(key);
                    var length = int.TryParse(value, out var n) ? n : (int?)null;
                    var which = name.Identifier.ValueText;
                    rules[key] = f => (earlier?.Invoke(f) ?? f) is var g && which == "IsUnique" ? g with { Unique = true } : which == "IsRequired" ? g with { Required = true } : g with { MaxLength = length ?? g.MaxLength };
                }
            }
            else if (Owned(call) is { } owned)
            {
                parts.TryAdd(owned.Name, about);
            }
            else if (name.Identifier.ValueText == "Property" && call.ArgumentList.Arguments is [{ Expression: LiteralExpressionSyntax { Token.ValueText: ['_', ..] field } }])
            {
                // Kept, but only the class itself sees it: builder.Property("_orderDate").
                (hidden.TryGetValue(about, out var fields) ? fields : hidden[about] = new HashSet<string>(StringComparer.Ordinal)).Add(field);
            }
        }
    }

    private ITypeSymbol? Owned(InvocationExpressionSyntax call)
    {
        if (call.Expression is not MemberAccessExpressionSyntax { Name: { Identifier.ValueText: "OwnsOne" or "OwnsMany" or "ComplexProperty" } name })
        {
            return null;
        }

        if (name is GenericNameSyntax { TypeArgumentList.Arguments: [.., var written] })
        {
            return sources.Model(written).GetTypeInfo(written).Type;
        }

        return call.ArgumentList.Arguments is [{ Expression: LambdaExpressionSyntax { Body: MemberAccessExpressionSyntax member } }, ..] && sources.Model(member).GetTypeInfo(member).Type is { } type ? CodeText.Item(type) ?? type : null;
    }

    private static IEnumerable<ITypeSymbol> Types(INamedTypeSymbol type) =>
        CodeText.Bases(type).Append(type).SelectMany(t => t.GetMembers().OfType<IPropertySymbol>()).Where(p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && p.Name != "EqualityContract")
            .Select(p => CodeText.Item(p.Type) ?? (p.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var inner] } ? inner : p.Type));

    // Classes with data of their own (an address, the lines of an order), not enums or things of .NET.
    private static IEnumerable<INamedTypeSymbol> Parts(INamedTypeSymbol type) =>
        Types(type).OfType<INamedTypeSymbol>().Where(t => t.TypeKind is TypeKind.Class or TypeKind.Struct && t.DeclaringSyntaxReferences.Length > 0 && !t.IsAbstract && CodeText.Wrapped(t) is null
                                                          && !CodeText.IsTold(t) && CodeText.Fields(t).Count > 0);
}
