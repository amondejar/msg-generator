using System.Globalization;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Code fragments that depend on an entity's properties. The template engine has no loops on purpose:
/// lists are rendered here, in C#, and injected into the templates as tokens.
/// </summary>
public static partial class EntityCodeGen
{
    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    [GeneratedRegex("(?<=[a-z0-9])([A-Z])")]
    private static partial Regex WordBoundary();

    public static bool HasRequiredString(EntityDefinition entity) =>
        entity.Properties.Any(p => IsString(p) && !p.Nullable);

    /// <summary>Tokens for one entity (merged with the service tokens).</summary>
    /// <param name="definition">The service (item types of the lists, architecture); optional for callers that only need names.</param>
    public static Dictionary<string, string> Tokens(EntityDefinition entity, FeatureSet features, ServiceDefinition? definition = null)
    {
        var props = entity.Properties;
        var types = definition?.Types ?? [];
        var integration = definition?.Architecture == Architectures.CleanDdd ? "Integration." : string.Empty;
        var wire = props.Any(p => p.Type == PropertyTypes.ObjectType) && types.Count == 0 ? [] : props.Select(p => PropertyTypes.OnTheWire(p, types)).ToList();
        string EventParameters(string eventClass) => string.Join(", ", wire.Select(p => $"{PropertyTypes.ToCSharp(p, eventClass)} {p.Name}"));
        string EventArguments(string eventClass) => wire.Count == 0 ? string.Empty : string.Join(", ", props.Select(p => PropertyTypes.WireValue(p, "entity", integration + eventClass, types)));

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Entity"] = entity.Name,
            ["FromMethod"] = FromMethod(entity.Properties),
            ["Entities"] = entity.Plural,
            ["entities-kebab"] = WordBoundary().Replace(entity.Plural, "-$1").ToLowerInvariant(),
            ["entities_snake"] = WordBoundary().Replace(entity.Plural, "_$1").ToLowerInvariant(),
            ["entity_snake"] = WordBoundary().Replace(entity.Name, "_$1").ToLowerInvariant(),
            ["entity-kebab"] = Kebab(entity.Name),
            ["IntegrationEventParameters"] = EventParameters(entity.Name + "Created"),
            ["IntegrationEventArguments"] = EventArguments(entity.Name + "Created"),
            ["CreatedEventParameters"] = EventParameters(entity.Name + "Created"),
            ["UpdatedEventParameters"] = EventParameters(entity.Name + "Updated"),
            ["CreatedEventArguments"] = EventArguments(entity.Name + "Created"),
            ["UpdatedEventArguments"] = EventArguments(entity.Name + "Updated"),
            ["IntegrationEventBody"] = ContractBody(wire),

            // --- shared / vertical slice ---
            ["EntityProperties"] = string.Join("\n\n", props.Select(p =>
                $"    public {PropertyTypes.EntityCSharp(p)} {p.Name} {{ get; set; }}{PropertyTypes.EntityInitializer(p, types)}")),
            ["PropertyConfigurations"] = string.Join("\n", props.Select(p => Configuration(p, entity, types, definition?.UsesMongo == true)).Where(l => l.Length > 0)
                .Concat(props.Where(ValueRules.IsUnique).Select(p => $"        builder.HasIndex(e => e.{p.Name}).IsUnique(){(definition?.UsesMongo == true ? OnlyWithValue(p) : string.Empty)};   // no two rows with the same one"))),
            ["RequestParameters"] = string.Join(",\n", props.Select(p => $"    {ValidationAttributes(PropertyTypes.Flat(p.Name == AccessCodeGen.OptionalOwner(entity) ? p with { Nullable = true } : p, types))}{PropertyTypes.ApiCSharp(p, types)} {p.Name}")),
            ["ResponseParameters"] = string.Join("\n", props.Select(p => $"    {PropertyTypes.ApiCSharp(p, types)} {p.Name},")),
            ["ResponseArguments"] = string.Join("\n", props.Select(p => $"            {PropertyTypes.ToApi(p, $"entity.{p.Name}", types)},")),
            ["SameDataAssertions"] = string.Join("\n", props.Select(p => $"        Assert.Equal(expected.{p.Name}, actual.{p.Name});")),
            ["CreateAssignments"] = string.Join("\n", props.Select(p => $"            {p.Name} = {Stored(p, PropertyTypes.FromRequest(p, $"request.{p.Name}", types))},")),
            ["UpdateAssignments"] = string.Join("\n", props.Select(p => $"        entity.{p.Name} = {Stored(p, PropertyTypes.FromRequest(p, $"request.{p.Name}", types))};")),
            ["RequestToEntity"] = string.Join("\n", props.Select(p => $"        {p.Name} = {Stored(p, PropertyTypes.FromRequest(p, p.Name, types))},")),
            ["RequestApplyTo"] = string.Join("\n", props.Select(p => $"        entity.{p.Name} = {Stored(p, PropertyTypes.FromRequest(p, p.Name, types))};")),
            ["SampleArguments"] = string.Join(",\n", props.Select(p => $"        {p.Name}: {PropertyTypes.Sample(p, types, contract: true)}")),
            ["TestClient"] = features.Auth ? "factory.CreateAuthenticatedClient()" : "factory.CreateClient()",

            // --- clean + DDD ---
            ["AggregateProperties"] = string.Join("\n\n", props.Select(p =>
                $"    public {PropertyTypes.EntityCSharp(p)} {p.Name} {{ get; private set; }}{PropertyTypes.EntityInitializer(p, types)}")),
            ["FactoryParameters"] = string.Join(", ", props.Select(p => $"{PropertyTypes.ToCSharp(p)} {Camel(p.Name)}")),
            ["FactoryArguments"] = string.Join(", ", props.Select(p => Camel(p.Name))),
            ["ApplyGuards"] = string.Join("\n\n", props.Where(p => p.IsObject && !p.Nullable && PropertyTypes.ValueObjectOf(p, types) is not null)
                .Select(p => $"        if ({Camel(p.Name)} is null)\n        {{\n            throw new DomainException(\"{p.Name} is required.\");\n        }}")
                .Concat(props.Where(p => IsString(p) || ValueRules.IsNumber(p) && p.Rules is not null).Select(Guard))
                .Concat(props.Where(p => p.IsObjectList && PropertyTypes.ValueObjectOf(p, types) is null).Select(p => ItemGuards(p, types)).Where(g => g.Length > 0))),
            ["ApplyAssignments"] = string.Join("\n", props.Select(p => p.IsList
                ? $"        {p.Name} = [.. {Camel(p.Name)}];"
                : $"        {p.Name} = {Stored(p, Camel(p.Name))};")),
            ["CommandParameters"] = string.Join(", ", props.Select(p => $"{PropertyTypes.ToCSharp(p)} {p.Name}")),
            ["CommandArguments"] = string.Join(", ", props.Select(p => $"command.{p.Name}")),
            ["RequestToCommand"] = string.Join(", ", props.Select(p => PropertyTypes.FromRequest(p, $"request.{p.Name}", types))),
            ["EntityArguments"] = string.Join(", ", props.Select(p => $"entity.{p.Name}")),
            ["DomainSampleArguments"] = string.Join(", ", props.Select(p => PropertyTypes.Sample(p, types))),
            ["DomainInvalidArguments"] = InvalidArguments(props, types),
        };
    }

    /// <summary>
    /// Tokens that depend on the other entities of the service: references (foreign keys, existence checks, test
    /// data) and aggregate operations. Empty strings when the entity has none.
    /// </summary>
    public static Dictionary<string, string> RelationTokens(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        var service = definition.Service.Name;
        var clean = definition.Architecture == Architectures.CleanDdd;
        var references = entity.References.ToList();
        var links = entity.Links.ToList();
        var dependents = ModelRules.Dependents(definition, entity.Name, includeSelf: true, blockingOnly: true);
        var unlinks = Unlinks(definition, entity.Name);
        var unique = references.Where(r => r.IsOneToOne).ToList();
        var values = entity.Properties.Where(ValueRules.IsUnique).ToList();
        string Repeated(PropertyDefinition p, string value, string onRepeated) =>
            $"        if ({value} is {{ }} {Camel(p.Name)}Given)\n        {{\n" +
            $"            var {Camel(p.Name)}Stored = {Stored(p with { Nullable = false }, Camel(p.Name) + "Given")};\n" +
            $"            if (await db.{entity.Plural}.AnyAsync(e => e.{p.Name} == {Camel(p.Name)}Stored && e.Id != id, cancellationToken))\n            {{\n{onRepeated}\n            }}\n        }}";
        string Taken(PropertyDefinition p) => $"Ya hay un {entity.Name} con ese {p.Name}.";
        var operations = entity.Operations ?? [];

        string EntityType(string name) => clean
            ? $"global::{service}.Domain.{Plural(definition, name)}.{name}"
            : $"global::{service}.Api.Features.{Plural(definition, name)}.{name}";

        string Check(PropertyDefinition r, string value, string onMissing)
        {
            var target = Plural(definition, r.References!);
            var variable = Camel(r.Name) + "Value";
            return r.Nullable
                ? $"        if ({value} is {{ }} {variable} && !await db.{target}.AnyAsync(e => e.Id == {variable}, cancellationToken))\n        {{\n{onMissing}\n        }}"
                : $"        if (!await db.{target}.AnyAsync(e => e.Id == {value}, cancellationToken))\n        {{\n{onMissing}\n        }}";
        }

        // N–M: every id of the list exists (one query per relation).
        string LinkCheck(PropertyDefinition l, string value, string onMissing)
        {
            var target = Plural(definition, l.References!);
            var missing = "missing" + l.Name;
            return $"        if ({value} is {{ Count: > 0 }})\n        {{\n" +
                   $"            var found{l.Name} = await db.{target}.Where(e => {value}.Contains(e.Id)).Select(e => e.Id).ToListAsync(cancellationToken);\n" +
                   $"            if ({value}.Except(found{l.Name}).ToList() is {{ Count: > 0 }} {missing})\n            {{\n{onMissing.Replace("{MISSING}", missing, StringComparison.Ordinal)}\n            }}\n        }}";
        }

        var required = RequiredReferenceClosure(definition, entity);

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Configuration: appended after the property configurations (ends with a newline when not empty).
            // 1–N: WithMany; 1–1: WithOne (a unique index on the foreign key). What deleting the target does, in the database.
            ["ReferenceConfigurations"] = string.Concat(references.Select(r => r.IsOneToOne
                ? $"        builder.HasOne<{EntityType(r.References!)}>().WithOne().HasForeignKey<{EntityType(entity.Name)}>(e => e.{r.Name}).OnDelete(DeleteBehavior.{EfDeleteBehavior(r)});\n" +
                  (definition.UsesMongo && r.Nullable ? $"        builder.HasIndex(e => e.{r.Name}).IsUnique(){OnlyWithValue(r)};\n" : string.Empty)
                : $"        builder.HasOne<{EntityType(r.References!)}>().WithMany().HasForeignKey(e => e.{r.Name}).OnDelete(DeleteBehavior.{EfDeleteBehavior(r)});\n")),

            // 1–1: another row can't point to the same target (checked before the database's unique index says so).
            ["UniqueChecks"] = string.Join("\n\n", unique.Select(r => r.Nullable
                ? $"        if (request.{r.Name} is {{ }} {Camel(r.Name)}Value && await db.{entity.Plural}.AnyAsync(e => e.{r.Name} == {Camel(r.Name)}Value && e.Id != id, cancellationToken))\n        {{\n            errors[\"{r.Name}\"] = [$\"Ya hay un {entity.Name} para ese {r.References} (relación 1–1).\"];\n        }}"
                : $"        if (await db.{entity.Plural}.AnyAsync(e => e.{r.Name} == request.{r.Name} && e.Id != id, cancellationToken))\n        {{\n            errors[\"{r.Name}\"] = [$\"Ya hay un {entity.Name} para ese {r.References} (relación 1–1).\"];\n        }}")
                .Concat(values.Select(p => Repeated(p, $"request.{p.Name}", $"                errors[\"{p.Name}\"] = [\"{Taken(p)}\"];")))),
            ["UniqueParameters"] = string.Join(", ", unique.Concat(values).Select(r => $"{PropertyTypes.ToCSharp(r)} {Camel(r.Name)}")),
            ["UniqueArguments"] = string.Join(", ", unique.Concat(values).Select(r => $"command.{r.Name}")),
            ["UniqueQueries"] = string.Join("\n\n", unique.Select(r => r.Nullable
                ? $"        if ({Camel(r.Name)} is {{ }} {Camel(r.Name)}Value && await db.{entity.Plural}.AnyAsync(e => e.{r.Name} == {Camel(r.Name)}Value && e.Id != id, cancellationToken))\n        {{\n            return \"Ya hay un {entity.Name} para ese {r.References} (relación 1–1).\";\n        }}"
                : $"        if (await db.{entity.Plural}.AnyAsync(e => e.{r.Name} == {Camel(r.Name)} && e.Id != id, cancellationToken))\n        {{\n            return \"Ya hay un {entity.Name} para ese {r.References} (relación 1–1).\";\n        }}")
                .Concat(values.Select(p => Repeated(p, Camel(p.Name), $"                return \"{Taken(p)}\";")))),

            // GET /api/v1/<entities>?customerId=…: the rows of one parent (the "N" of a 1–N, or the one of a 1–1).
            // N–M: ?tagId=… (the rows whose list has it).
            ["ListFilterParameters"] = string.Concat(references.Select(r => $"Guid? {Camel(r.Name)}, ").Concat(links.Select(l => $"Guid? {Camel(LinkFilter(l))}, "))),
            ["ListFilterParameterLines"] = string.Concat(references.Select(r => $"\n        Guid? {Camel(r.Name)},").Concat(links.Select(l => $"\n        Guid? {Camel(LinkFilter(l))},"))),
            ["ListFilters"] = string.Concat(references.Select(r => $".Where(e => {Camel(r.Name)} == null || e.{r.Name} == {Camel(r.Name)})")
                .Concat(links.Select(l => $".Where(e => {Camel(LinkFilter(l))} == null || e.{l.Name}.Contains({Camel(LinkFilter(l))}.Value))"))),
            ["McpListFilterParameters"] = string.Concat(references.Select(r => $"[Description(\"Only the {entity.Plural} of this {r.References} (optional).\")] Guid? {Camel(r.Name)}, ")
                .Concat(links.Select(l => $"[Description(\"Only the {entity.Plural} that have this {l.References} (optional).\")] Guid? {Camel(LinkFilter(l))}, "))),
            ["McpListFilterParameterLines"] = string.Concat(references.Select(r => $"\n        [Description(\"Only the {entity.Plural} of this {r.References} (optional).\")] Guid? {Camel(r.Name)},")
                .Concat(links.Select(l => $"\n        [Description(\"Only the {entity.Plural} that have this {l.References} (optional).\")] Guid? {Camel(LinkFilter(l))},"))),
            ["ListFilterArguments"] = string.Concat(references.Select(r => $", {Camel(r.Name)}").Concat(links.Select(l => $", {Camel(LinkFilter(l))}"))),
            ["ListFilterRecordParameters"] = string.Concat(references.Select(r => $", Guid? {r.Name} = null").Concat(links.Select(l => $", Guid? {LinkFilter(l)} = null"))),
            ["ListFilterActive"] = string.Join(" || ", references.Select(r => $"query.{r.Name} is not null")),
            ["ListQueryFilters"] = string.Concat(references.Select(r => $".Where(e => query.{r.Name} == null || e.{r.Name} == query.{r.Name})")
                .Concat(links.Select(l => $".Where(e => query.{LinkFilter(l)} == null || e.{l.Name}.Contains(query.{LinkFilter(l)}.Value))"))),
            ["ListIntegrityParameter"] = references.Count > 0 ? $", I{entity.Name}Integrity integrity" : string.Empty,

            // Vertical slice: checks inside the endpoints.
            ["ReferenceChecks"] = string.Join("\n\n", references.Select(r => Check(r, $"request.{r.Name}",
                $"            errors[\"{r.Name}\"] = [$\"No existe ningún {r.References} con Id {{request.{r.Name}}}.\"];"))
                .Concat(links.Select(l => LinkCheck(l, $"request.{l.Name}",
                    $"                errors[\"{l.Name}\"] = [$\"No existe ningún {l.References} con Id {{string.Join(\", \", {{MISSING}})}}.\"];")))),
            ["DependentChecks"] = string.Join("\n\n", dependents.Select(d =>
                $"        if (await db.{d.Entity.Plural}.AnyAsync(e => {(d.Property.IsLink ? $"e.{d.Property.Name}.Contains(id)" : $"e.{d.Property.Name} == id")}, cancellationToken))\n        {{\n            return \"{d.Entity.Plural} ({d.Entity.Name}.{d.Property.Name})\";\n        }}")),

            // N–M with onDelete cascade: deleting this row takes it out of the lists that have it.
            ["UnlinkStatements"] = string.Join("\n\n", unlinks.Select(u =>
                $"        foreach (var row in await db.{u.Entity.Plural}.Where(e => e.{u.Property.Name}.Contains(id)).ToListAsync(cancellationToken))\n        {{\n            row.{u.Property.Name}.Remove(id);\n        }}")),

            // Clean + DDD: I<Entity>Integrity (Application) and its implementation (Infrastructure).
            ["ReferenceParameters"] = string.Join(", ", references.Concat(links).Select(r => $"{PropertyTypes.ToCSharp(r)} {Camel(r.Name)}")),
            ["ReferenceArguments"] = string.Join(", ", references.Concat(links).Select(r => $"command.{r.Name}")),
            ["ReferenceQueries"] = string.Join("\n\n", references.Select(r => Check(r, Camel(r.Name),
                $"            return $\"No existe ningún {r.References} con Id {{{Camel(r.Name)}}}.\";"))
                .Concat(links.Select(l => LinkCheck(l, Camel(l.Name),
                    $"                return $\"No existe ningún {l.References} con Id {{string.Join(\", \", {{MISSING}})}}.\";")))),

            // Tests: referenced rows are created through the API first (required references only; optional → null).
            ["FirstRequiredReference"] = references.FirstOrDefault(r => !r.Nullable)?.Name ?? string.Empty,
            ["FirstLink"] = links.FirstOrDefault()?.Name ?? string.Empty,
            ["TestSampleArguments"] = TestSample(entity.Properties, definition.Types),
            // The state of a lifecycle stays as it is (an update can't change it): the "changed" data keeps it.
            ["TestChangedArguments"] = TestSample(entity.Properties, definition.Types, changed: true, unchanged: entity.Lifecycle?.Property),
            ["TestReferenceHelpers"] = string.Join("\n\n", required.Select(target =>
            {
                var t = definition.Entities.First(e => e.Name == target);
                var ns = $"global::{service}.Api.Features.{t.Plural}";
                return $"    private static async Task<Guid> Create{t.Name}Async(HttpClient client)\n    {{\n" +
                       $"        var response = await client.PostAsJsonAsync(new Uri(\"/api/v1/{Kebab(t.Plural)}\", UriKind.Relative), new {ns}.{t.Name}Request(\n" +
                       TestSample(t.Properties, definition.Types).Replace("        ", "            ", StringComparison.Ordinal) +
                       $"));\n        response.EnsureSuccessStatusCode();\n" +
                       $"        var created = await response.Content.ReadFromJsonAsync<{ns}.{t.Name}Response>();\n" +
                       "        return created!.Id;\n    }";
            })),

            // Operations (clean + DDD).
            ["OperationEvents"] = string.Join("\n\n", operations.Select(o =>
                $"public sealed record {o.Event}(Guid {entity.Name}Id{string.Concat(o.Parameters.Select(p => $", {PropertyTypes.ToCSharp(p)} {p.Name}"))}) : DomainEvent;")),
            ["OperationDeclarations"] = string.Join("\n\n", operations.Select(o =>
                $"    /// <summary>Implemented by you in {entity.Name}.{o.Name}.cs; raises <see cref=\"{o.Event}\"/>.</summary>\n" +
                $"    public partial void {o.Name}({Parameters(o.Parameters)});" + LifecycleMembers(definition, entity, o))),
            ["OperationCommands"] = string.Join("\n\n", operations.Select(o =>
                $"/// <summary>{entity.Name}.{o.Name}. Returns false when the {entity.Name} does not exist.</summary>\n" +
                $"public sealed record {o.Name}{entity.Name}(Guid Id{string.Concat(o.Parameters.Select(p => $", {PropertyTypes.ToCSharp(p)} {p.Name}"))}) : ICommand<bool>;\n\n" +
                $"public sealed partial class {o.Name}{entity.Name}Handler(I{entity.Name}Repository repository, IUnitOfWork unitOfWork)\n" +
                $"    : ICommandHandler<{o.Name}{entity.Name}, bool>\n{{\n" +
                $"    public async Task<bool> HandleAsync({o.Name}{entity.Name} command, CancellationToken cancellationToken)\n    {{\n" +
                "        ArgumentNullException.ThrowIfNull(command);\n\n" +
                "        var entity = await repository.GetAsync(command.Id, cancellationToken);\n" +
                "        if (entity is null)\n        {\n            return false;\n        }\n\n" +
                $"        entity.{(Transition(entity, o) is null ? o.Name : "Perform" + o.Name)}({string.Join(", ", o.Parameters.Select(p => $"command.{p.Name}"))});\n" +
                "        await unitOfWork.SaveChangesAsync(cancellationToken);\n        return true;\n    }\n}")),
            ["LifecycleCreateGuard"] = LifecycleGuard(definition, entity, create: true),
            ["LifecycleUpdateGuard"] = LifecycleGuard(definition, entity, create: false),
            ["OperationMaps"] = string.Join("\n", operations.Select(o =>
                $"        group.MapPost(\"/{{id:guid}}/{Kebab(o.Name)}\", {o.Name}).WithName(\"{o.Name}{entity.Name}\"){AccessCodeGen.OfOperation(entity, o.Name)};")),
            ["OperationEndpoints"] = string.Join("\n\n", operations.Select(o =>
                $"    private static async Task<Results<NoContent, NotFound>> {o.Name}(\n        Guid id,\n" +
                (o.Parameters.Count > 0 ? $"        {o.Name}{entity.Name}Request request,\n" : string.Empty) +
                $"        ICommandHandler<{o.Name}{entity.Name}, bool> handler,\n        CancellationToken cancellationToken)\n    {{\n" +
                (o.Parameters.Count > 0 ? "        ArgumentNullException.ThrowIfNull(request);\n" : string.Empty) +
                $"        var done = await handler.HandleAsync(new {o.Name}{entity.Name}(id{string.Concat(o.Parameters.Select(p => $", {PropertyTypes.FromRequest(p, $"request.{p.Name}", definition.Types)}"))}), cancellationToken);\n" +
                "        return done ? TypedResults.NoContent() : TypedResults.NotFound();\n    }")),
            ["OperationRequests"] = string.Join("\n\n", operations.Where(o => o.Parameters.Count > 0).Select(o =>
                $"/// <summary>Body of POST /api/v1/{Kebab(entity.Plural)}/{{id}}/{Kebab(o.Name)}.</summary>\n" +
                $"public sealed record {o.Name}{entity.Name}Request(\n{string.Join(",\n", o.Parameters.Select(p => $"    {ValidationAttributes(PropertyTypes.Flat(p, definition.Types))}{PropertyTypes.ApiCSharp(p, definition.Types)} {p.Name}"))});")),
            ["OperationTools"] = string.Concat(operations.Select(o =>
                $"\n\n    [McpServerTool(Name = \"{WordBoundary().Replace(o.Name, "_$1").ToLowerInvariant()}_{WordBoundary().Replace(entity.Name, "_$1").ToLowerInvariant()}\", Title = \"{o.Name} a {entity.Name}\", OpenWorld = false)]\n" +
                $"    [Description(\"{entity.Name}.{o.Name}: business operation of the aggregate (raises {o.Event}).\")]\n" +
                $"    public static Task<string> {o.Name}Tool(\n        Guid id,\n" +
                (o.Parameters.Count > 0 ? $"        {o.Name}{entity.Name}Request request,\n" : string.Empty) +
                $"        ICommandHandler<{o.Name}{entity.Name}, bool> handler,\n        CancellationToken cancellationToken)\n    {{\n" +
                (o.Parameters.Count > 0 ? "        McpResults.Validate(request);\n" : string.Empty) +
                $"        return Rules(async () => McpResults.ToJson(await {o.Name}(id{(o.Parameters.Count > 0 ? ", request" : string.Empty)}, handler, cancellationToken)));\n    }}")),
            ["OperationEventMappings"] = string.Concat(operations.Select(o => OperationMapping(definition, entity, o)).Where(m => m.Length > 0)),
            ["OperationIntegrationEvents"] = string.Concat(IntegrationEvents.Of(definition, entity).Where(e => e.Operation is not null).Select(e =>
            {
                var payload = IntegrationEvents.Payload(definition, e);
                return $"\n\n/// <summary>{entity.Name}.{e.Operation!.Name} (published operation): the {entity.Name} after it and the operation's data.</summary>\n" +
                    $"[IntegrationEvent(\"{e.Topic}\")]\n" +
                    $"public sealed record {e.EventClass}(Guid Id{string.Concat(payload.Select(p => $", {PropertyTypes.ToCSharp(p, e.EventClass)} {p.Name}"))}) : IntegrationEvent{ContractBody(payload)}";
            })),
        };
        AddReplicaChecks(tokens, definition, entity);
        if (RequirementTest(definition, entity) is { } test)
        {
            tokens["RequirementTestReference"] = test.Reference;
            tokens["RequirementTestRow"] = test.Row;
            tokens["RequirementTestDb"] = $"global::{(clean ? $"{service}.Infrastructure.Persistence" : $"{service}.Api.Data")}.{service}DbContext";
        }

        return tokens;
    }

    /// <summary>
    /// Domain event of an operation → integration events: OrderUpdated (if the entity publishes its changes) and, for a
    /// published operation, its own event (OrderShipped) with the entity's data and the operation's parameters.
    /// </summary>
    private static string EfDeleteBehavior(PropertyDefinition reference) => reference.DeleteBehavior switch
    {
        DeleteBehaviors.Cascade => "Cascade",
        DeleteBehaviors.SetNull => "SetNull",
        _ => "Restrict",
    };

    /// <summary>"XResponse.From(x)"; for an entity with a data called From (a campaign: From, To), the method can't be called the same (1.5).</summary>
    public static string FromMethod(IEnumerable<PropertyDefinition> properties) => properties.Any(p => p.Name == "From") ? "FromEntity" : "From";

    private static string OperationMapping(ServiceDefinition definition, EntityDefinition entity, EntityOperation operation)
    {
        var events = new List<string>();
        if (entity.PublishesEvent(Subscription.Updated) && definition.Messaging is not null)
        {
            events.Add($"new Integration.{entity.Name}Updated(entity.Id, {string.Join(", ", entity.Properties.Select(p => PropertyTypes.WireValue(p, "entity", $"Integration.{entity.Name}Updated", definition.Types)))})");
        }

        if (IntegrationEvents.Of(definition, entity).FirstOrDefault(e => e.Operation == operation) is { } published)
        {
            var type = $"Integration.{published.EventClass}";
            var values = entity.Properties.Select(p => PropertyTypes.WireValue(p, "entity", type, definition.Types))
                .Concat(operation.Parameters.Where(p => !entity.Properties.Any(x => x.Name == p.Name)).Select(p => PropertyTypes.WireValue(p, "operation", type, definition.Types)));
            events.Add($"new {type}(entity.Id{string.Concat(values.Select(v => ", " + v))})");
        }

        if (events.Count == 0)
        {
            return string.Empty;
        }

        var pattern = events.Count > 1 || IntegrationEvents.Of(definition, entity).Any(e => e.Operation == operation) ? $"{operation.Event} operation" : operation.Event;
        return $"        ({pattern}, {entity.Name} entity) => [{string.Join(", ", events)}],\n";
    }

    /// <summary>The transition of <paramref name="operation"/> in the entity's lifecycle, if it has one.</summary>
    internal static LifecycleTransition? Transition(EntityDefinition entity, EntityOperation operation) =>
        entity.Lifecycle?.Transitions.FirstOrDefault(t => t.Operation == operation.Name);

    /// <summary>The enum of the lifecycle's state and its first value (where a new aggregate starts).</summary>
    internal static (string Enum, string Initial)? LifecycleState(ServiceDefinition definition, EntityDefinition entity) =>
        entity.Lifecycle is { } lifecycle && entity.Properties.FirstOrDefault(p => p.Name == lifecycle.Property)?.Enum is { } enumName
        && definition.Enums?.FirstOrDefault(e => e.Name == enumName)?.Values is { Count: > 0 } values
            ? (enumName, values[0])
            : null;

    /// <summary>
    /// CanX and PerformX of an operation with a transition: the check of its states (DomainException → 422), the user's
    /// rule (X), and the new state. The command handler calls PerformX.
    /// </summary>
    private static string LifecycleMembers(ServiceDefinition definition, EntityDefinition entity, EntityOperation operation)
    {
        if (Transition(entity, operation) is not { } transition || LifecycleState(definition, entity) is not { } state)
        {
            return string.Empty;
        }

        var property = entity.Lifecycle!.Property;
        var from = transition.From.Count == 1 ? transition.From[0] : $"{string.Join(", ", transition.From.Take(transition.From.Count - 1))} or {transition.From[^1]}";
        var parameters = Parameters(operation.Parameters);
        var arguments = string.Join(", ", operation.Parameters.Select(p => Camel(p.Name)));
        return "\n\n" +
            $"    /// <summary>Whether {operation.Name} can run now: {property} is {from}.</summary>\n" +
            $"    public bool Can{operation.Name} => {property} is {string.Join(" or ", transition.From.Select(v => $"{state.Enum}.{v}"))};\n\n" +
            $"    /// <summary>\n    /// {operation.Name} in its lifecycle: only when {property} is {from} (else a <see cref=\"DomainException\"/>: the API\n" +
            $"    /// answers 422), then your rule ({operation.Name}), then {property} = {transition.To}. The API's command runs it this way.\n    /// </summary>\n" +
            $"    public void Perform{operation.Name}({parameters})\n    {{\n" +
            $"        if (!Can{operation.Name})\n        {{\n" +
            $"            throw new DomainException($\"{operation.Name} needs {property} {from} (it is {{{property}}}).\");\n        }}\n\n" +
            $"        {operation.Name}({arguments});\n" +
            $"        {property} = {state.Enum}.{transition.To};\n    }}";
    }

    /// <summary>
    /// Create starts in the first state; Update keeps it (only the operations change it). Ends with a blank line, so
    /// the template line it precedes keeps its place; empty without a lifecycle.
    /// </summary>
    private static string LifecycleGuard(ServiceDefinition definition, EntityDefinition entity, bool create)
    {
        if (LifecycleState(definition, entity) is not { } state)
        {
            return string.Empty;
        }

        var property = entity.Lifecycle!.Property;
        var parameter = Camel(property);
        var operations = string.Join(", ", entity.Lifecycle.Transitions.Select(t => t.Operation));
        return create
            ? $"        if ({parameter} != {state.Enum}.{state.Initial})\n        {{\n" +
              $"            throw new DomainException(\"A new {entity.Name} starts with {property} {state.Initial}: it changes with its operations ({operations}).\");\n        }}\n\n"
            : $"        if ({parameter} != {property})\n        {{\n" +
              $"            throw new DomainException(\"{property} changes with the operations of {entity.Name} ({operations}), not with an update.\");\n        }}\n\n";
    }

    /// <summary>Operation stub tokens (the create-once file {Entity}.{Operation}.cs).</summary>
    public static Dictionary<string, string> OperationTokens(EntityDefinition entity, EntityOperation operation)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(operation);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Operation"] = operation.Name,
            ["operation-kebab"] = Kebab(operation.Name),
            ["OperationEvent"] = operation.Event,
            ["OperationParameters"] = Parameters(operation.Parameters),
            ["OperationEventArguments"] = string.Concat(operation.Parameters.Select(p => ", " + Camel(p.Name))),
            ["OperationBody"] = OperationBody(entity, operation),
        };
    }

    /// <summary>
    /// A head start for the rule of an operation on a list: AddItem(Item:OrderItem) adds it to the list of OrderItem;
    /// RemoveItem / other names get the lines to adapt as comments. Empty when the operation doesn't touch a list.
    /// </summary>
    private static string OperationBody(EntityDefinition entity, EntityOperation operation)
    {
        var lines = new List<string>();
        foreach (var p in operation.Parameters.Where(p => p.Type == PropertyTypes.ObjectType))
        {
            var lists = entity.Properties.Where(l => l.IsObjectList && l.Of == p.Of).ToList();
            if (lists.Count != 1)
            {
                continue;
            }

            var list = lists[0].Name;
            var arg = Camel(p.Name);
            if (operation.Name.StartsWith("Add", StringComparison.Ordinal) && !p.IsList)
            {
                lines.Add($"        {list}.Add({arg}{(p.Nullable ? "!" : string.Empty)});");
            }
            else if (operation.Name.StartsWith("Add", StringComparison.Ordinal))
            {
                lines.Add($"        {list}.AddRange({arg});");
            }
            else if (operation.Name.StartsWith("Replace", StringComparison.Ordinal) && p.IsList)
            {
                lines.Add($"        {list} = [.. {arg}];");
            }
        }

        foreach (var p in operation.Parameters.Where(p => p.Type != PropertyTypes.ObjectType && !p.IsList))
        {
            var list = entity.Properties.FirstOrDefault(l => l.IsObjectList);
            if (list is not null && operation.Name.StartsWith("Remove", StringComparison.Ordinal))
            {
                lines.Add($"        // For example: if ({list.Name}.RemoveAll(i => i.{p.Name} == {Camel(p.Name)}) == 0) throw new DomainException(\"No such item.\");");
                break;
            }
        }

        return lines.Count == 0 ? string.Empty : string.Join("\n", lines) + "\n";
    }

    private static string Parameters(IEnumerable<PropertyDefinition> parameters) =>
        string.Join(", ", parameters.Select(p => $"{PropertyTypes.ToCSharp(p)} {Camel(p.Name)}"));

    private static string Plural(ServiceDefinition definition, string entity) =>
        definition.Entities.FirstOrDefault(e => e.Name == entity)?.Plural ?? PropertyTypes.Pluralize(entity);

    /// <summary>Named arguments of a sample request for the API tests.</summary>
    /// <summary>The value as it's stored: a unique email in lower case and without spaces around, so Ana@ and ana@ are the same.</summary>
    private static string Stored(PropertyDefinition p, string value) =>
        ValueRules.IsUnique(p) && p.Rules!.Format == TextFormats.Email ? $"{value}{(p.Nullable ? "?" : string.Empty)}.Trim().ToLowerInvariant()" : value;

    private static string TestSample(IEnumerable<PropertyDefinition> properties, IReadOnlyList<ItemTypeDefinition>? types, bool changed = false, string? unchanged = null) =>
        string.Join(",\n", properties.Select(p => $"        {p.Name}: {(ValueRules.IsUnique(p) && !(changed && p.Nullable) ? PropertyTypes.UniqueSample(p, "Interlocked.Increment(ref samples)", changed)
            : p.References is null ? PropertyTypes.Sample(p, types, contract: true, changed: changed && p.Name != unchanged) : p.IsList ? "[]" : p.Nullable ? "null" : $"await Create{p.References}Async(client)")}"));

    /// <summary>Entities a sample of <paramref name="entity"/> needs created first, dependencies before dependents.</summary>
    private static List<string> RequiredReferenceClosure(ServiceDefinition definition, EntityDefinition entity)
    {
        var order = new List<string>();
        void Add(EntityDefinition e)
        {
            foreach (var target in e.References.Where(r => !r.Nullable && r.References != e.Name).Select(r => r.References!))
            {
                if (order.Contains(target) || definition.Entities.FirstOrDefault(x => x.Name == target) is not { } t)
                {
                    continue;
                }

                Add(t);
                if (!order.Contains(target))
                {
                    order.Add(target);
                }
            }
        }

        Add(entity);
        order.Remove(entity.Name);
        return order;
    }

    /// <summary>Service-level tokens listing every entity (registration, DbSets, repositories).</summary>
    public static Dictionary<string, string> ServiceTokens(ServiceDefinition definition)
    {
        var service = definition.Service.Name;
        var entities = definition.Entities;
        var clean = definition.Architecture == Architectures.CleanDdd;

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["EnumNamespace"] = clean ? $"{service}.Domain" : $"{service}.Api.Features",
            ["EnumDeclarations"] = string.Join("\n\n", (definition.Enums ?? []).OrderBy(e => e.Name, StringComparer.Ordinal).Select(e =>
                $"/// <summary>{e.Name} (stratum.json). Stored and sent as text: \"{e.Values[0]}\".</summary>\n" +
                $"[JsonConverter(typeof(JsonStringEnumConverter<{e.Name}>))]\n" +
                $"public enum {e.Name}\n{{\n{string.Join(",\n", e.Values.Select(v => "    " + v))},\n}}")),
            ["FeatureUsings"] = string.Join("\n", entities.Select(e => $"using {service}.Api.Features.{e.Plural};")),
            ["FeatureMaps"] = string.Join("\n", entities.Select(e => $"        api.Map{e.Name}Endpoints();")),
            // Fully qualified: an entity can be called like a namespace (the service itself) or a framework type (Task, Index...).
            ["DbSets"] = string.Join("\n\n", entities.Select(e => $"    public DbSet<global::{EntityNamespace(definition, e)}.{e.Name}> {e.Plural} => Set<global::{EntityNamespace(definition, e)}.{e.Name}>();").Concat(ReplicaCodeGen.DbSets(definition))),
            ["DomainUsings"] = string.Join("\n", entities.Select(e => $"using {service}.Domain.{e.Plural};")),
            ["InfrastructureUsings"] = string.Join("\n", entities.Select(e => $"using {service}.Infrastructure.Persistence.{e.Plural};")),
            ["RepositoryRegistrations"] = string.Join("\n", entities.Select(e => $"        services.AddScoped<I{e.Name}Repository, {e.Name}Repository>();")
                .Concat(entities.Where(e => e.References.Any() || e.Links.Any() || e.Properties.Any(ValueRules.IsUnique) || ReplicaChecks(definition, e).Count > 0 || Unlinks(definition, e.Name).Count > 0
                                            || ModelRules.Dependents(definition, e.Name, includeSelf: true, blockingOnly: true).Count > 0).Select(e =>
                    $"        services.AddScoped<global::{service}.Application.{e.Plural}.I{e.Name}Integrity, global::{service}.Infrastructure.Persistence.{e.Plural}.{e.Name}Integrity>();"))
                .Concat(clean ? entities.Select(e => $"        services.AddScoped<global::{service}.Application.{e.Plural}.I{e.Name}Lister, global::{service}.Infrastructure.Persistence.{e.Plural}.{e.Name}Lister>();") : [])
                .Concat(ReplicaCodeGen.Registrations(definition))),
            ["ReplicaLoaderRegistrations"] = ReplicaCodeGen.LoaderRegistrations(definition),
            ["TestEvents"] = ReplicaCodeGen.TestEvents(definition),
            ["TestReplicaIds"] = ReplicaCodeGen.TestIds(definition),
            ["TestReplicaRows"] = ReplicaCodeGen.TestRows(definition),
            ["TypeDeclarations"] = TypeDeclarations(definition),
            ["TypeContracts"] = TypeContracts(definition),
            ["HttpRequests"] = HttpRequests(definition),
            ["DbContextNamespace"] = clean ? $"{service}.Infrastructure.Persistence" : $"{service}.Api.Data",
            // ", typeof(global::Shop.Api.Features.Products.Product), ...": the entities whose reads are cached.
            ["CachedEntityTypes"] = string.Concat(entities.Where(e => IsCached(definition, e)).Select(e => $", typeof(global::{EntityNamespace(definition, e)}.{e.Name})")),
            ["McpExpectedTools"] = string.Join(", ", entities.Where(e => e.IsEditable).Select(e => $"\"list_{WordBoundary().Replace(e.Plural, "_$1").ToLowerInvariant()}\"")),
        };
    }

    /// <summary>The reads of <paramref name="entity"/> (GET by id and lists) are cached: the service has the cache and the entity doesn't opt out.</summary>
    public static bool IsCached(ServiceDefinition definition, EntityDefinition entity) =>
        definition is { Features.Cache: true, Persistence: not null, IsWorker: false } && entity is { IsEditable: true } && entity.Cache != false;

    /// <summary>The namespace of an entity's class: its feature (vertical slice) or its aggregate in the domain (clean-ddd).</summary>
    public static string EntityNamespace(ServiceDefinition definition, EntityDefinition entity) =>
        definition.Architecture == Architectures.CleanDdd
            ? $"{definition.Service.Name}.Domain.{entity.Plural}"
            : $"{definition.Service.Name}.Api.Features.{entity.Plural}";

    private static bool IsString(PropertyDefinition p) => p.Type.Equals("string", StringComparison.OrdinalIgnoreCase) && !p.IsList;

    /// <summary>
    /// Body of an integration event record: ";" or, when it carries object lists, the records of their items nested in
    /// it (OrderCreated.OrderItem), so the contract is self-contained and a subscriber can copy it as is.
    /// </summary>
    public static string ContractBody(IEnumerable<PropertyDefinition> wireProperties)
    {
        ArgumentNullException.ThrowIfNull(wireProperties);
        // The records of the items and of the value objects inside them (OrderCreated.OrderLine, OrderCreated.Money).
        static IEnumerable<PropertyDefinition> Nested(IEnumerable<PropertyDefinition> properties) =>
            properties.Where(p => p.Type == PropertyTypes.ObjectType && p.Fields is not null).SelectMany(p => Nested(p.Fields!).Prepend(p));
        var items = Nested(wireProperties).DistinctBy(p => p.Of).ToList();
        return items.Count == 0 ? ";"
            : "\n{\n" + string.Join("\n\n", items.Select(p =>
                $"    public sealed record {p.Of}({string.Join(", ", p.Fields!.Select(f => $"{PropertyTypes.ToCSharp(f)} {f.Name}"))});")) + "\n}";
    }

    /// <summary>
    /// Requests of the .http file: CRUD and operations of every entity, with sample bodies. Referenced entities first,
    /// so their ids come from the responses of the requests above (request variables).
    /// </summary>
    public static string HttpRequests(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var entities = definition.Entities.Where(e => e.IsEditable).ToList();
        var ordered = new List<EntityDefinition>();
        void Visit(EntityDefinition e, HashSet<string> path)
        {
            if (ordered.Contains(e) || !path.Add(e.Name))
            {
                return;
            }

            foreach (var target in e.References.Concat(e.Links).Select(r => entities.FirstOrDefault(x => x.Name == r.References)).OfType<EntityDefinition>())
            {
                Visit(target, path);
            }

            ordered.Add(e);
        }

        foreach (var e in entities)
        {
            Visit(e, []);
        }

        var clean = definition.Architecture == Architectures.CleanDdd;
        var text = new System.Text.StringBuilder();
        foreach (var e in ordered)
        {
            var route = "{{baseUrl}}/api/v1/" + Kebab(e.Plural);
            var create = "create" + e.Name;
            var item = $"{route}/{{{{{create}.response.body.$.id}}}}";
            var body = HttpBody(e.Properties, definition, ordered);
            text.Append($"\n### List {e.Plural}\nGET {route}?page=1&pageSize=20\n{{{{auth}}}}");
            var searchable = ListingCodeGen.Searchable(e).FirstOrDefault();
            text.Append(searchable is null
                ? $"\n### List {e.Plural}, newest first\nGET {route}?sort=-createdAt\n{{{{auth}}}}"
                : $"\n### Search {e.Plural} (text in {string.Join(", ", ListingCodeGen.Searchable(e).Select(p => p.Name))}) and sort them\n" +
                  $"GET {route}?search={Uri.EscapeDataString(PropertyTypes.TextSample(searchable))}&sort={Camel(searchable.Name)}\n{{{{auth}}}}");
            text.Append($"\n### Create {e.Name}\n# @name {create}\nPOST {route}\n{{{{auth}}}}Content-Type: application/json\n\n{body}\n");
            text.Append($"\n### Get the {e.Name} created above\nGET {item}\n{{{{auth}}}}");
            text.Append($"\n### Replace the data of that {e.Name} (lists included)\nPUT {item}\n{{{{auth}}}}Content-Type: application/json\n\n{body}\n");
            foreach (var o in clean ? e.Operations ?? [] : [])
            {
                text.Append($"\n### {o.Name} (operation of the aggregate)\nPOST {item}/{Kebab(o.Name)}\n{{{{auth}}}}");
                text.Append(o.Parameters.Count == 0 ? string.Empty : $"Content-Type: application/json\n\n{HttpBody(o.Parameters, definition, ordered)}\n");
            }

            text.Append($"\n### Unknown {e.Name} id: 404\nGET {route}/00000000-0000-0000-0000-000000000000\n{{{{auth}}}}");
        }

        // Deletes last, dependents first (the database refuses to delete what is still referenced: 409).
        foreach (var e in Enumerable.Reverse(ordered))
        {
            var item = "{{baseUrl}}/api/v1/" + Kebab(e.Plural) + $"/{{{{create{e.Name}.response.body.$.id}}}}";
            text.Append($"\n### Delete the {e.Name} created above\nDELETE {item}\n{{{{auth}}}}");
        }

        var auth = definition.Features.IsEnabled("auth") ? "Authorization: Bearer {{token}}\n" : string.Empty;
        return text.ToString().TrimStart('\n').Replace("{{auth}}", auth, StringComparison.Ordinal);
    }

    private static string HttpBody(IEnumerable<PropertyDefinition> properties, ServiceDefinition definition, IReadOnlyList<EntityDefinition> created) =>
        "{\n" + string.Join(",\n", properties.Select(p => $"  \"{CamelJson(p.Name)}\": {HttpValue(p, definition, created, "  ")}")) + "\n}";

    private static string HttpValue(PropertyDefinition p, ServiceDefinition definition, IReadOnlyList<EntityDefinition> created, string indent)
    {
        if (p.References is { } target)
        {
            var id = created.Any(e => e.Name == target) ? $"\"{{{{create{target}.response.body.$.id}}}}\"" : null;
            return p.IsList ? (id is null ? "[]" : $"[{id}]") : id ?? "null";
        }

        if (PropertyTypes.SingleValueOf(p, definition.Types) is not null)
        {
            return HttpValue(PropertyTypes.Flat(p, definition.Types), definition, created, indent);
        }

        if (p.Type == PropertyTypes.ObjectType)
        {
            var item = (definition.Types ?? []).FirstOrDefault(t => t.Name == p.Of);
            var single = item is null ? "{}" : $"{{ {string.Join(", ", item.Properties.Select(x => $"\"{CamelJson(x.Name)}\": {HttpValue(x, definition, created, indent)}"))} }}";
            return p.IsList ? $"[\n{indent}  {single}\n{indent}]" : single;
        }

        var one = p.Type switch
        {
            "string" when p.Rules is not null && !p.IsList => System.Text.Json.JsonSerializer.Serialize(PropertyTypes.TextSample(p), HttpJson),
            "int" or "long" or "decimal" when p.Rules is { Min: not null } or { Max: not null } && !p.IsList => PropertyTypes.NumberSample(p),
            "string" => "\"sample\"",
            "int" or "long" => "1",
            "decimal" => "9.95",
            "bool" => "true",
            "guid" => "\"3fa85f64-5717-4562-b3fc-2c963f66afa6\"",
            "date" => "\"2026-01-01\"",
            "datetime" => "\"2026-01-01T12:00:00Z\"",
            PropertyTypes.EnumType => $"\"{(definition.Enums ?? []).FirstOrDefault(x => x.Name == p.Enum)?.Values[0] ?? string.Empty}\"",
            _ => "null",
        };
        return p.IsList ? $"[{one}]" : one;
    }

    /// <summary>
    /// JSON of an integration event with sample values (Stratum Studio → Event traces → test event): its Id and data,
    /// as the event travels. EventId and OccurredAt are left out: the service gives the test event new ones.
    /// </summary>
    public static string EventSample(ServiceDefinition definition, PublishedEvent published)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(published);
        var fields = IntegrationEvents.Payload(definition, published)
            .Select(p => $"  \"{CamelJson(p.Name)}\": {(p.References is not null ? (p.IsList ? $"[\"{Guid.NewGuid()}\"]" : $"\"{Guid.NewGuid()}\"") : HttpValue(p, definition, [], "  "))}");
        return "{\n" + string.Join(",\n", new[] { $"  \"id\": \"{Guid.NewGuid()}\"" }.Concat(fields)) + "\n}";
    }

    private static readonly System.Text.Json.JsonSerializerOptions HttpJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string CamelJson(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>
    /// Declarations of the item types (stratum.json "types"): plain classes EF Core stores in their own table; and of the
    /// value objects: partial records, valid from their constructor.
    /// </summary>
    public static string TypeDeclarations(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return string.Join("\n\n", (definition.Types ?? []).OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => t.IsValueObject ? ValueObjectDeclaration(t) :
            $"/// <summary>Item of a list (stratum.json \"types\"). Stored in the table of the list, one row per item.</summary>\n" +
            $"public sealed class {t.Name}\n{{\n" +
            string.Join("\n\n", t.Properties.Select(p =>
                $"    public {PropertyTypes.ToCSharp(p)} {p.Name} {{ get; init; }}{PropertyTypes.EntityInitializer(p, definition.Types)}")) +
            "\n}"));
    }

    /// <summary>
    /// A value object: a partial record with a constructor that checks the rules of its fields (DomainException → 422)
    /// and then yours (Check, in the file of yours next to it). Its fields can't change: with private init setters,
    /// a "with" from outside doesn't compile, and EF Core sets them through the constructor.
    /// </summary>
    private static string ValueObjectDeclaration(ItemTypeDefinition type)
    {
        var fields = type.Properties;
        var checks = fields.SelectMany(p => RuleChecks(p, p.Name, $"{type.Name}.{p.Name}", "        "))
            .Select(c => c.Replace("throw new DomainException(", "throw new global::Stratum.Ddd.DomainException(", StringComparison.Ordinal)).ToList();
        return $"/// <summary>\n/// {type.Name}: a value object (stratum.json). Equal by value and valid from its constructor (a DomainException otherwise,\n" +
               $"/// 422 in the API). Its behavior and its own checks go in ValueObjects/{type.Name}.cs, which is yours.\n/// </summary>\n" +
               $"public sealed partial record {type.Name}\n{{\n" +
               $"    public {type.Name}({string.Join(", ", fields.Select(p => $"{PropertyTypes.ToCSharp(p)} {Camel(p.Name)}"))})\n    {{\n" +
               string.Join("\n", fields.Select(p => $"        {p.Name} = {Camel(p.Name)};")) + "\n        Validate();\n    }\n\n" +
               string.Join("\n\n", fields.Select(p => $"    public {PropertyTypes.ToCSharp(p)} {p.Name} {{ get; private init; }}")) + "\n\n" +
               $"    private void Validate()\n    {{\n{string.Concat(checks.Select(c => c + "\n\n"))}        Check();\n    }}\n\n" +
               $"    /// <summary>Your own checks, in ValueObjects/{type.Name}.cs: throw a DomainException when the value isn't valid.</summary>\n" +
               "    partial void Check();\n}";
    }

    /// <summary>
    /// API contracts of the item types (OrderItemContract): what requests and responses carry, validated with the same
    /// rules as the entity's own fields, so the stored type is never exposed. A value object of several fields has one
    /// too (MoneyContract); a single-value one travels as its value.
    /// </summary>
    public static string TypeContracts(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var types = definition.Types ?? [];
        return string.Join("\n\n", types.Where(t => !t.IsSingleValue).OrderBy(t => t.Name, StringComparer.Ordinal).Select(t =>
        {
            // A value object inside an item (OrderLine.UnitPrice:Money) travels as its contract (MoneyContract), or as
            // its value when it has a single field: the same as in an entity.
            var name = PropertyTypes.ContractName(t.Name);
            var toItem = t.IsValueObject
                ? $"    public {t.Name} ToItem() => new({string.Join(", ", t.Properties.Select(p => p.Name))});\n\n"
                : $"    public {t.Name} ToItem() => new()\n    {{\n{string.Join("\n", t.Properties.Select(p => $"        {p.Name} = {PropertyTypes.FromRequest(p, p.Name, types)},"))}\n    }};\n\n";
            return $"/// <summary>A {t.Name} in requests and responses.</summary>\n" +
                $"public sealed record {name}(\n{string.Join(",\n", t.Properties.Select(p => $"    {ValidationAttributes(PropertyTypes.Flat(p, types))}{PropertyTypes.ApiCSharp(p, types)} {p.Name}"))})\n{{\n" +
                toItem +
                $"    public static {name} {FromMethod(t.Properties)}({t.Name} item)\n    {{\n        ArgumentNullException.ThrowIfNull(item);\n" +
                $"        return new({string.Join(", ", t.Properties.Select(p => PropertyTypes.ToApi(p, $"item.{p.Name}", types)))});\n    }}\n}}";
        }));
    }

    /// <summary>Domain checks of the fields of the items of an object list (clean-ddd).</summary>
    private static string ItemGuards(PropertyDefinition list, IReadOnlyList<ItemTypeDefinition> types)
    {
        var item = types.FirstOrDefault(t => t.Name == list.Of);
        var fields = item?.Properties.Where(p => IsString(p) || ValueRules.IsNumber(p) && p.Rules is not null).ToList() ?? [];
        var arg = Camel(list.Name);
        var checks = new List<string>
        {
            $"            if (element is null)\n            {{\n                throw new DomainException(\"{list.Name} can't contain empty items.\");\n            }}",
        };
        checks.AddRange(fields.SelectMany(p => RuleChecks(p, $"element.{p.Name}", $"{list.Name}.{p.Name}", "            ")));
        return $"        foreach (var element in {arg})\n        {{\n{string.Join("\n\n", checks)}\n        }}";
    }

    /// <summary>"OrderLine" → "order-line" (topics, routes).</summary>
    public static string Kebab(string name) => WordBoundary().Replace(name, "-$1").ToLowerInvariant();

    /// <summary>N–M lists that drop <paramref name="entity"/> when it is deleted (onDelete cascade).</summary>
    public static IReadOnlyList<(EntityDefinition Entity, PropertyDefinition Property)> Unlinks(ServiceDefinition definition, string entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return [.. definition.Entities.SelectMany(e => e.Links.Where(l => l.References == entity && l.DeleteBehavior == DeleteBehaviors.Cascade).Select(l => (e, l)))];
    }

    /// <summary>The list filter of an N–M relation: TagIds → TagId (GET ?tagId=…).</summary>
    public static string LinkFilter(PropertyDefinition link)
    {
        ArgumentNullException.ThrowIfNull(link);
        return link.Name.EndsWith("Ids", StringComparison.Ordinal) ? link.Name[..^1] : link.Name + "Id";
    }

    /// <summary>
    /// An id that has to be in a replica of the service (<see cref="PropertyDefinition.ReplicaOf"/>): the entity's own
    /// (Order.CustomerId) or the ones inside its items (Order.Lines[].ProductId, ShippingAddress.ZoneId).
    /// </summary>
    /// <param name="Field">The field of the request the error goes to (CustomerId, Lines).</param>
    /// <param name="Ids">Given the request or command ("request"), the ids to check (Many) or the id.</param>
    internal sealed record ReplicaCheck(string Field, string Parameter, ReplicaDefinition Replica, bool Many, bool Nullable, Func<string, string> Ids)
    {
        /// <summary>What the row it points to has to be like ("Status = Active"), and what the client reads when it isn't.</summary>
        public string? Requires { get; init; }

        public string? RequiresMessage { get; init; }
    }

    internal static IReadOnlyList<ReplicaCheck> ReplicaChecks(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        var replicas = (definition.Replicas ?? []).ToDictionary(r => r.Entity, StringComparer.Ordinal);
        var checks = new List<ReplicaCheck>();
        foreach (var p in entity.Properties)
        {
            if (p.ReplicaOf is { } own && replicas.TryGetValue(own, out var replica) && !p.IsList)
            {
                checks.Add(new ReplicaCheck(p.Name, Camel(p.Name), replica, false, p.Nullable, root => $"{root}.{p.Name}") { Requires = p.Rules?.Requires, RequiresMessage = p.Rules?.RequiresMessage });
            }

            if (p.Type == PropertyTypes.ObjectType && (definition.Types ?? []).FirstOrDefault(t => t.Name == p.Of) is { IsValueObject: false } item)
            {
                foreach (var f in item.Properties.Where(f => f.ReplicaOf is not null && !f.IsList && replicas.ContainsKey(f.ReplicaOf)))
                {
                    // A request's list can come missing (null in the JSON); a command's never does, and "?." on it would make the
                    // compiler think it may be null in the rest of the handler (CS8604 when it's passed to the aggregate).
                    var ids = p.IsList
                        ? (Func<string, string>)(root => root is "command" or "entity"
                            ? $"{root}.{p.Name}.Select(item => (Guid?)item.{f.Name}).OfType<Guid>().Distinct().ToList()"
                            : $"({root}.{p.Name}?.Select(item => (Guid?)item.{f.Name}) ?? []).OfType<Guid>().Distinct().ToList()")
                        : root => $"new[] {{ (Guid?)({root}.{p.Name}{(root is "command" or "entity" && !p.Nullable ? "." : "?.")}{f.Name}) }}.OfType<Guid>().ToList()";
                    checks.Add(new ReplicaCheck(p.Name, Camel(p.Name) + f.Name, replicas[f.ReplicaOf!], true, true, ids) { Requires = f.Rules?.Requires, RequiresMessage = f.Rules?.RequiresMessage });
                }
            }
        }

        return checks;
    }

    /// <summary>The checks of <see cref="ReplicaChecks"/> in the tokens of the existing reference checks (400 / 422).</summary>
    private static void AddReplicaChecks(Dictionary<string, string> tokens, ServiceDefinition definition, EntityDefinition entity)
    {
        var checks = ReplicaChecks(definition, entity);
        if (checks.Count == 0)
        {
            return;
        }

        static string Message(ReplicaCheck c, string ids) =>
            $"$\"No existe ningún {c.Replica.Entity} con Id {{{ids}}} (en la réplica de {c.Replica.Service}: si se acaba de crear, puede tardar un momento en llegar).\"";

        string Code(ReplicaCheck c, string value, Func<string, string> onMissing)
        {
            var set = $"db.{c.Replica.Plural}";
            if (!c.Many)
            {
                var variable = c.Parameter + "Value";
                return c.Nullable
                    ? $"        if ({value} is {{ }} {variable} && !await {set}.AnyAsync(e => e.Id == {variable}, cancellationToken))\n        {{\n{onMissing(Message(c, variable))}\n        }}"
                    : $"        if (!await {set}.AnyAsync(e => e.Id == {value}, cancellationToken))\n        {{\n{onMissing(Message(c, value))}\n        }}";
            }

            var ids = c.Parameter + "Ids";
            var missing = "missing" + char.ToUpperInvariant(c.Parameter[0]) + c.Parameter[1..];
            return $"        var {ids} = {value};\n" +
                   $"        if ({ids}.Count > 0)\n        {{\n" +
                   $"            var found = await {set}.Where(e => {ids}.Contains(e.Id)).Select(e => e.Id).ToListAsync(cancellationToken);\n" +
                   $"            if ({ids}.Except(found).ToList() is {{ Count: > 0 }} {missing})\n            {{\n" +
                   onMissing(Message(c, $"string.Join(\", \", {missing})")).Replace("\n", "\n    ", StringComparison.Ordinal).Insert(0, "    ") +
                   "\n            }\n        }";
        }

        string Join(string current, IEnumerable<string> more, string separator) =>
            string.Join(separator, new[] { current }.Where(x => x.Length > 0).Concat(more));

        // Vertical slice: in MissingReferencesAsync of the endpoints (400, as the other references).
        tokens["ReferenceChecks"] = Join(tokens["ReferenceChecks"],
            checks.Select(c => Code(c, c.Ids("request"), message => $"            errors[\"{c.Field}\"] = [{message}];")), "\n\n");

        // Clean + DDD: I<Entity>Integrity.MissingReferenceAsync, with the ids the command carries (422).
        tokens["ReferenceParameters"] = Join(tokens["ReferenceParameters"],
            checks.Select(c => c.Many ? $"IReadOnlyCollection<Guid> {c.Parameter}" : $"{(c.Nullable ? "Guid?" : "Guid")} {c.Parameter}"), ", ");
        tokens["ReferenceArguments"] = Join(tokens["ReferenceArguments"], checks.Select(c => c.Ids("command")), ", ");
        tokens["ReferenceQueries"] = Join(tokens["ReferenceQueries"],
            checks.Select(c => Code(c, c.Many ? $"{c.Parameter}.Distinct().ToList()" : c.Parameter, message => $"            return {message};")), "\n\n");

        AddRequirements(tokens, [.. checks.Where(c => c.Requires is not null)]);
    }

    /// <summary>
    /// What a row has to be like to be pointed to ("rules.requires"): checked on create, and on update only for the references
    /// that change, so what was valid when it was saved can still be edited.
    /// </summary>
    private static void AddRequirements(Dictionary<string, string> tokens, IReadOnlyList<ReplicaCheck> checks)
    {
        static string Message(ReplicaCheck c, string ids) => c.RequiresMessage is { Length: > 0 } own ? PropertyTypes.CSharpString(own)
            : $"$\"El {c.Replica.Entity} con Id {{{ids}}} no se puede usar aquí: hace falta {c.Requires!.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}.\"";

        static string Code(ReplicaCheck c, string value, Func<string, string> onUnmet)
        {
            var set = $"db.{c.Replica.Plural}";
            var predicate = ReferenceRequirement.Predicate(c.Requires!, c.Replica);
            if (!c.Many)
            {
                var id = c.Parameter + "Value";
                return $"        if ({value} is {{ }} {id} && !await {set}.AnyAsync(e => e.Id == {id} && {predicate}, cancellationToken))\n        {{\n{onUnmet(Message(c, id))}\n        }}";
            }

            var ids = c.Parameter + "Ids";
            var unmet = "unmet" + char.ToUpperInvariant(c.Parameter[0]) + c.Parameter[1..];
            return $"        var {ids} = {value};\n" +
                   $"        if ({ids}.Count > 0)\n        {{\n" +
                   $"            var {unmet} = await {set}.Where(e => {ids}.Contains(e.Id) && !({predicate})).Select(e => e.Id).ToListAsync(cancellationToken);\n" +
                   $"            if ({unmet}.Count > 0)\n            {{\n" +
                   onUnmet(Message(c, $"string.Join(\", \", {unmet})")).Insert(0, "    ") +
                   "\n            }\n        }";
        }

        // Only what changes: the reference as it was (entity), taken out of what is asked for (command, request).
        static string Changed(ReplicaCheck c, string root) => c.Many
            ? $"{c.Ids(root)}.Except({c.Ids("entity")}).ToList()"
            : $"{c.Ids(root)} == {c.Ids("entity")} ? null : {c.Ids(root)}";

        tokens["RequirementParameters"] = string.Join(", ", checks.Select(c => $"{(c.Many ? "IReadOnlyCollection<Guid>" : "Guid?")} {c.Parameter}"));
        tokens["RequirementArguments"] = string.Join(", ", checks.Select(c => c.Ids("command")));
        tokens["RequirementChangedArguments"] = string.Join(", ", checks.Select(c => Changed(c, "command")));
        tokens["RequirementQueries"] = string.Join("\n\n", checks.Select(c => Code(c, c.Many ? $"{c.Parameter}.Distinct().ToList()" : c.Parameter, message => $"            return {message};")));
        tokens["RequirementRequestArguments"] = string.Join(", ", checks.Select(c => c.Ids("request")));
        tokens["RequirementRequestChangedArguments"] = string.Join(", ", checks.Select(c => Changed(c, "request")));
        tokens["RequirementChecks"] = string.Join("\n\n", checks.Select(c => Code(c, c.Many ? $"{c.Parameter}.Distinct().ToList()" : c.Parameter, message => $"            errors[\"{c.Field}\"] = [{message}];")));
    }

    /// <summary>
    /// The generated test of a requirement: another row in the copy, that doesn't meet it, and a request that points to it.
    /// Null when there's none of the entity's own, or no value that breaks it can be told.
    /// </summary>
    internal static (string Reference, string Row)? RequirementTest(ServiceDefinition definition, EntityDefinition entity)
    {
        foreach (var c in ReplicaChecks(definition, entity).Where(c => c is { Requires: not null, Many: false }))
        {
            var condition = ReferenceRequirement.Parse(c.Requires!)[0];
            var property = c.Replica.Properties.First(p => p.Name.Equals(condition.Property, StringComparison.OrdinalIgnoreCase));
            if (ReferenceRequirement.Sample(property, condition, meets: false) is { } value)
            {
                return (c.Field, ReplicaCodeGen.TestRow(definition, c.Replica, "refused", (property.Name, value)));
            }
        }

        return null;
    }

    internal static string Camel(string name)
    {
        var camel = char.ToLowerInvariant(name[0]) + name[1..];
        return CSharpKeywords.Contains(camel) ? "@" + camel : camel;
    }

    private static string Guard(PropertyDefinition p) => string.Join("\n\n", RuleChecks(p, Camel(p.Name), p.Name, "        "));

    /// <summary>
    /// The domain checks of a value (clean-ddd): required, length, format, pattern and range. The same rules as the
    /// attributes of the API request, so the domain stays valid whoever calls it.
    /// </summary>
    private static IEnumerable<string> RuleChecks(PropertyDefinition p, string value, string label, string indent)
    {
        string Check(string condition, string message) =>
            $"{indent}if ({condition})\n{indent}{{\n{indent}    throw new DomainException(\"{label} {message}\");\n{indent}}}";

        var r = p.Rules ?? new PropertyRules();
        if (IsString(p))
        {
            if (!p.Nullable)
            {
                yield return Check($"string.IsNullOrWhiteSpace({value})", "is required.");
            }

            var max = ValueRules.MaxLength(p);
            yield return Check(p.Nullable ? $"{value} is {{ Length: > {max} }}" : $"{value}.Length > {max}", $"must be at most {max} characters.");
            if (r.MinLength is { } min and > 0)
            {
                yield return Check(p.Nullable ? $"{value} is {{ Length: < {min} }}" : $"{value}.Length < {min}", $"must be at least {min} characters.");
            }

            if (r.Format is { } format)
            {
                var (attribute, what) = format switch
                {
                    TextFormats.Email => ("EmailAddressAttribute", "a valid email address"),
                    TextFormats.Url => ("UrlAttribute", "a valid http(s) URL"),
                    _ => ("PhoneAttribute", "a valid phone number"),
                };
                yield return Check($"!new System.ComponentModel.DataAnnotations.{attribute}().IsValid({value})", $"must be {what}.");
            }

            if (r.Pattern is { } pattern)
            {
                var regex = $"System.Text.RegularExpressions.Regex.IsMatch({value}, {Verbatim(pattern)})";
                yield return Check(p.Nullable ? $"{value} is not null && !{regex}" : $"!{regex}", "has an invalid format.");
            }
        }
        else if (ValueRules.IsNumber(p) && (r.Min is not null || r.Max is not null))
        {
            var bounds = new List<string>();
            if (r.Min is { } low)
            {
                bounds.Add($"< {Literal(low, p.Type)}");
            }

            if (r.Max is { } high)
            {
                bounds.Add($"> {Literal(high, p.Type)}");
            }

            var message = r.Min is { } a && r.Max is { } b ? $"must be between {ValueRules.Number(a)} and {ValueRules.Number(b)}."
                : r.Min is { } onlyLow ? $"must be at least {ValueRules.Number(onlyLow)}." : $"must be at most {ValueRules.Number(r.Max!.Value)}.";
            yield return Check($"{value} is {string.Join(" or ", bounds)}", message);
        }
    }

    /// <summary>A C# literal of the type of the property: 5, 5L, 5.5m.</summary>
    private static string Literal(decimal value, string type) => type switch
    {
        "long" => ValueRules.Number(value) + "L",
        "decimal" => ValueRules.Number(value) + "m",
        _ => ValueRules.Number(value),
    };

    /// <summary>A verbatim C# string: @"^\d{5}$".</summary>
    internal static string Verbatim(string text) => "@\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string InvalidArguments(IReadOnlyList<PropertyDefinition> props, IReadOnlyList<ItemTypeDefinition> types)
    {
        var firstRequired = props.FirstOrDefault(p => IsString(p) && !p.Nullable);
        return string.Join(", ", props.Select(p => p == firstRequired ? "\" \"" : PropertyTypes.Sample(p, types)));
    }

    private static string ValidationAttributes(PropertyDefinition p)
    {
        if (p.Type == PropertyTypes.ObjectType && !p.IsList)
        {
            return p.Nullable ? string.Empty : "[property: Required] ";
        }

        var r = p.Rules ?? new PropertyRules();
        var attributes = new List<string>();
        if (IsString(p))
        {
            if (!p.Nullable)
            {
                attributes.Add("Required");
            }

            if (r.MinLength is { } min and > 0)
            {
                attributes.Add($"MinLength({min})");
            }

            attributes.Add($"MaxLength({ValueRules.MaxLength(p)})");
            switch (r.Format)
            {
                case TextFormats.Email: attributes.Add("EmailAddress"); break;
                case TextFormats.Url: attributes.Add("Url"); break;
                case TextFormats.Phone: attributes.Add("Phone"); break;
            }

            if (r.Pattern is { } pattern)
            {
                attributes.Add($"RegularExpression({Verbatim(pattern)})");
            }
        }
        else if (ValueRules.IsNumber(p) && (r.Min is not null || r.Max is not null))
        {
            var (type, lowest, highest) = p.Type switch
            {
                "int" => ("int", int.MinValue.ToString(CultureInfo.InvariantCulture), int.MaxValue.ToString(CultureInfo.InvariantCulture)),
                "long" => ("long", long.MinValue.ToString(CultureInfo.InvariantCulture), long.MaxValue.ToString(CultureInfo.InvariantCulture)),
                _ => ("decimal", decimal.MinValue.ToString(CultureInfo.InvariantCulture), decimal.MaxValue.ToString(CultureInfo.InvariantCulture)),
            };
            var low = r.Min is { } a ? ValueRules.Number(a) : lowest;
            var high = r.Max is { } b ? ValueRules.Number(b) : highest;
            attributes.Add($"Range(typeof({type}), \"{low}\", \"{high}\", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)");
        }

        return attributes.Count == 0 ? string.Empty : $"[property: {string.Join(", ", attributes)}] ";
    }

    private static string Configuration(PropertyDefinition p, EntityDefinition entity, IReadOnlyList<ItemTypeDefinition> types, bool mongo)
    {
        if (PropertyTypes.ValueObjectOf(p, types) is { } valueObject)
        {
            return ValueObjectConfiguration(p, valueObject, mongo);
        }

        if (p.IsObjectList && mongo)
        {
            // An array of documents inside the entity's: nothing to say about tables or keys.
            var fields = (types.FirstOrDefault(t => t.Name == p.Of)?.Properties ?? []).Select(x => ItemFieldConfiguration(x, "items", "i", "            ", types, mongo: true)).Where(l => l.Length > 0).ToList();
            return fields.Count == 0
                ? $"        builder.OwnsMany(e => e.{p.Name});"
                : $"        builder.OwnsMany(e => e.{p.Name}, items =>\n        {{\n{string.Join("\n", fields)}\n        }});";
        }

        if (p.IsObjectList)
        {
            var item = types.FirstOrDefault(t => t.Name == p.Of);
            var lines = new List<string>
            {
                $"            items.ToTable(\"{Snake(entity.Name)}_{Snake(p.Name)}\");",
                $"            items.WithOwner().HasForeignKey(\"{entity.Name}Id\");",
                "            items.Property<int>(\"Id\");",
                "            items.HasKey(\"Id\");",
            };
            lines.AddRange((item?.Properties ?? []).Select(x => ItemFieldConfiguration(x, "items", "i", "            ", types)).Where(l => l.Length > 0));
            return $"        builder.OwnsMany(e => e.{p.Name}, items =>\n        {{\n{string.Join("\n", lines)}\n        }});";
        }

        if (p.IsObject)
        {
            // One item inside the entity: its columns in the entity's table (ShippingAddress_Street…).
            var item = types.FirstOrDefault(t => t.Name == p.Of);
            var lines = (item?.Properties ?? []).Select(x => ItemFieldConfiguration(x, "item", "i", "            ", types, mongo)).Where(l => l.Length > 0).ToList();
            var owns = lines.Count == 0
                ? $"        builder.OwnsOne(e => e.{p.Name});"
                : $"        builder.OwnsOne(e => e.{p.Name}, item =>\n        {{\n{string.Join("\n", lines)}\n        }});";
            return p.Nullable ? owns : owns + $"\n        builder.Navigation(e => e.{p.Name}).IsRequired();";
        }

        if (p.IsList && mongo)
        {
            return string.Empty;   // an array of the document
        }

        if (p.IsList)
        {
            return p.Type switch
            {
                PropertyTypes.EnumType => $"        builder.PrimitiveCollection(e => e.{p.Name}).ElementType(t => t.HasConversion<string>());",
                "decimal" => $"        builder.PrimitiveCollection(e => e.{p.Name}).ElementType(t => t.HasPrecision(18, 2));",
                _ => string.Empty,   // EF Core maps lists of basic types on its own (JSON column, or an array in PostgreSQL)
            };
        }

        var configured = Configuration(p, "builder", "e", "        ");
        return mongo && p.Type == PropertyTypes.EnumType
            ? configured[..^1] + ".HasOrderPreservingStorage();   // ?sort= by its name, as in the other databases"
            : configured;
    }

    /// <summary>MongoDB counts an empty value as one more in a unique index: this one only looks at the ones that have it.</summary>
    private static string OnlyWithValue(PropertyDefinition p) => !p.Nullable ? string.Empty
        : ".HasCreateIndexOptions(new global::MongoDB.Driver.CreateIndexOptions<global::MongoDB.Bson.BsonDocument>\n        {\n" +
          $"            PartialFilterExpression = \"{{ \\\"{p.Name}\\\": {{ \\\"$type\\\": \\\"{(p.References is not null ? "binData" : p.Type == "string" ? "string" : "number")}\\\" }} }}\",   // the empty ones don't repeat\n        }})";

    /// <summary>
    /// A value object in EF Core: a complex type (its columns in the entity's table, Price_Currency…; a list, a JSON
    /// column), or a single-value one as a column with a conversion. Its fields are mapped one by one: they only have
    /// private init setters.
    /// </summary>
    private static string ValueObjectConfiguration(PropertyDefinition p, ItemTypeDefinition valueObject, bool mongo)
    {
        if (valueObject.IsSingleValue && !p.IsList)
        {
            var field = valueObject.Properties[0];
            var facet = field.Type switch
            {
                "string" => $".HasMaxLength({ValueRules.MaxLength(field)})",
                "decimal" => ".HasPrecision(18, 2)",
                _ => string.Empty,
            };
            return $"        builder.Property(e => e.{p.Name}).HasConversion(v => v!.{field.Name}, v => new {valueObject.Name}(v)){facet}{(p.Nullable ? ";" : ".IsRequired();")}";
        }

        // In a JSON column only the enumerations need saying (as text); the column facets don't apply.
        var lines = valueObject.Properties.Select(f =>
            !p.IsList && Configuration(f, "value", "v", "            ") is { Length: > 0 } configured ? configured
            : f.Type == PropertyTypes.EnumType ? $"            value.Property(v => v.{f.Name}).HasConversion<string>();"
            : $"            value.Property(v => v.{f.Name});");
        if (mongo)
        {
            // A document inside the entity's (its provider doesn't have complex types). EF Core follows it as part of its entity:
            // two entities can't share the same instance (with { } makes a copy).
            var owned = $"        builder.{(p.IsList ? "OwnsMany" : "OwnsOne")}(e => e.{p.Name}, value =>\n        {{\n{string.Join("\n", lines)}\n        }});";
            return p.IsList || p.Nullable ? owned : owned + $"\n        builder.Navigation(e => e.{p.Name}).IsRequired();";
        }

        return p.IsList
            ? $"        builder.ComplexCollection(e => e.{p.Name}, value =>\n        {{\n            value.ToJson();\n{string.Join("\n", lines)}\n        }});"
            : $"        builder.ComplexProperty(e => e.{p.Name}, value =>\n        {{\n{string.Join("\n", lines)}\n        }});";
    }

    /// <summary>
    /// A field of an item type (an owned type in EF Core): a value object in it (OrderLine.UnitPrice:Money) is a column
    /// with a conversion: its value when it has a single field, or its fields as JSON (Money: {"Currency":"EUR","Amount":9.95}).
    /// Owned types can't hold complex types, and an owned type would make the value object an entity (two items couldn't
    /// share the same Money).
    /// </summary>
    private static string ItemFieldConfiguration(PropertyDefinition p, string builder, string lambda, string indent, IReadOnlyList<ItemTypeDefinition> types, bool mongo = false)
    {
        if (PropertyTypes.ValueObjectOf(p, types) is not { } valueObject)
        {
            return Configuration(p, builder, lambda, indent);
        }

        var required = p.Nullable ? ";" : ".IsRequired();";
        if (valueObject.IsSingleValue)
        {
            var field = valueObject.Properties[0];
            var facet = field.Type switch
            {
                "string" => $".HasMaxLength({ValueRules.MaxLength(field)})",
                "decimal" => ".HasPrecision(18, 2)",
                _ => string.Empty,
            };
            return $"{indent}{builder}.Property({lambda} => {lambda}.{p.Name}).HasConversion(v => v!.{field.Name}, v => new {valueObject.Name}(v)){facet}{required}";
        }

        if (mongo)
        {
            // One more document inside.
            var lines = valueObject.Properties.Select(f => Configuration(f, "value", "v", indent + "    ") is { Length: > 0 } configured ? configured : $"{indent}    value.Property(v => v.{f.Name});");
            return $"{indent}{builder}.OwnsOne({lambda} => {lambda}.{p.Name}, value =>\n{indent}{{\n{string.Join("\n", lines)}\n{indent}}});"
                   + (p.Nullable ? string.Empty : $"\n{indent}{builder}.Navigation({lambda} => {lambda}.{p.Name}).IsRequired();");
        }

        // Its constructor checks it again when it's read (its enumerations go as text: [JsonConverter] on them).
        return $"{indent}{builder}.Property({lambda} => {lambda}.{p.Name}).HasConversion(\n" +
               $"{indent}    v => global::System.Text.Json.JsonSerializer.Serialize(v, (global::System.Text.Json.JsonSerializerOptions?)null),\n" +
               $"{indent}    v => global::System.Text.Json.JsonSerializer.Deserialize<{valueObject.Name}>(v, (global::System.Text.Json.JsonSerializerOptions?)null)!){required}";
    }

    private static string Configuration(PropertyDefinition p, string builder, string lambda, string indent) => p.Type.ToLowerInvariant() switch
    {
        "string" => $"{indent}{builder}.Property({lambda} => {lambda}.{p.Name}).HasMaxLength({ValueRules.MaxLength(p)})" +
                    (p.Nullable ? ";" : ".IsRequired();"),
        "decimal" => $"{indent}{builder}.Property({lambda} => {lambda}.{p.Name}).HasPrecision(18, 2);",
        PropertyTypes.EnumType => $"{indent}{builder}.Property({lambda} => {lambda}.{p.Name}).HasConversion<string>().HasMaxLength({PropertyTypes.EnumColumnLength})" +
                    (p.Nullable ? ";" : ".IsRequired();"),
        _ => string.Empty,
    };

    /// <summary>"order_lines": the entity's table, or its collection in MongoDB.</summary>
    internal static string Collection(EntityDefinition entity) => Snake(entity.Plural);

    private static string Snake(string name) => WordBoundary().Replace(name, "_$1").ToLowerInvariant();
}
