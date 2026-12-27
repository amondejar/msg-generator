using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Stratum.Core.Generation;
using Stratum.Core.Model;

namespace Stratum.Core.Adopt;

/// <summary>What somebody chooses for the copy of a service; what isn't said, Stratum proposes (1.5).</summary>
public sealed record CopyChoices(string? Name = null, string? Database = null, string? Broker = null, string? Architecture = null);

/// <summary>Something that isn't the same in the copy, said before making it.</summary>
public sealed record CopyNote(string What, string Es, string En, SourcePlace? At = null);

/// <summary>How an endpoint of the original is in the copy.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CopyWay>))]
public enum CopyWay
{
    /// <summary>Stratum generates it whole.</summary>
    Generated,

    /// <summary>Stratum generates the door; what it does is a task.</summary>
    Operation,

    /// <summary>A task.</summary>
    ByHand,
}

/// <summary>An endpoint of the original and the one of the copy that does the same.</summary>
/// <param name="Verb">list, get, create, update, delete; or the operation.</param>
/// <param name="CopyRoute">Its route in the copy; for one by hand, the same as in the original.</param>
public sealed record CopyEndpoint(string Method, string Route, CopyWay Way, string CopyMethod, string CopyRoute, string? Entity, string? Verb);

/// <summary>An entity of the original and its data in the copy.</summary>
/// <param name="Fields">Name in the original → name in the copy.</param>
/// <param name="References">Name in the original of what points to another entity → that entity in the copy.</param>
public sealed record CopyEntity(string Original, string Name, string? OriginalId, IReadOnlyDictionary<string, string> Fields, IReadOnlyDictionary<string, string> References);

/// <summary>Something of the original that somebody has to bring.</summary>
/// <param name="Kind">endpoint, operation, event, publish, rules or call.</param>
/// <param name="At">Where its code is in the original.</param>
/// <param name="Where">Where it would go in the copy, relative to its folder.</param>
public sealed record CopyTask(string Id, string Kind, string Es, string En, SourcePlace At, string? Where)
{
    public bool Done { get; init; }
}

/// <summary>The copy of a service in Stratum: what it would be like, and what's left by hand.</summary>
public sealed record CopyPlan
{
    public required string System { get; init; }

    /// <summary>The service that was read.</summary>
    public required string Service { get; init; }

    /// <summary>The service of Stratum.</summary>
    public required string Name { get; init; }

    /// <summary>Its folder, relative to the system of Stratum.</summary>
    public string? Folder { get; init; }

    public DateTimeOffset? MadeAt { get; init; }

    [JsonIgnore]
    public ServiceDefinition Definition { get; init; } = null!;

    public IReadOnlyList<CopyEntity> Entities { get; init; } = [];

    public IReadOnlyList<CopyEndpoint> Endpoints { get; init; } = [];

    public IReadOnlyList<CopyTask> Tasks { get; init; } = [];

    public IReadOnlyList<CopyNote> Notes { get; init; } = [];

    /// <summary>The last time both were asked the same.</summary>
    public CompareResult? Compared { get; init; }
}

/// <summary>
/// From what was read of a service to a service of Stratum (1.5). What's clear is carried; what changes is said; what Stratum
/// doesn't make becomes a task that says where the original code is. Nothing is written in the original.
/// </summary>
public static partial class AdoptCopy
{
    public const string OriginalId = "OriginalId";

    private static readonly string[] Kept = ["CreatedAt", "UpdatedAt", "RowVersion", "LastModified", "ModifiedAt", "CreatedOn", "UpdatedOn"];

    public static CopyPlan Plan(ReadSystem system, string service, CopyChoices choices)
    {
        var read = system.Services.FirstOrDefault(s => s.Name.Equals(service, StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"No hay ningún servicio '{service}' en {system.Name}. Hay: {string.Join(", ", system.Services.Select(s => s.Name))}.");
        if (read.Kind != ReadKind.Service)
        {
            throw new StratumException(read.Kind switch
            {
                ReadKind.Identity => $"{read.Name} da la identidad: en Stratum no se copia, se usa Keycloak (stratum identity keycloak).",
                ReadKind.Gateway => $"{read.Name} es la puerta de entrada: Stratum tiene la suya (stratum gateway on), con los servicios que ya estén en el sistema.",
                _ => $"{read.Name} son páginas: Stratum no genera webs.",
            });
        }

        return new Maker(system, read, choices).Make();
    }

    private sealed class Maker(ReadSystem system, ReadService read, CopyChoices choices)
    {
        // What the service does, before how it talks to others.
        private static readonly string[] Order = ["operation", "endpoint", "rules", "publish", "event", "call"];

        private readonly List<CopyNote> notes = [];
        private readonly List<CopyTask> tasks = [];
        private readonly Dictionary<string, ItemTypeDefinition> types = new(StringComparer.Ordinal);
        private readonly HashSet<string> enums = new(StringComparer.Ordinal);
        private List<ReadEntity> roots = [];

        public CopyPlan Make()
        {
            var name = ServiceName.Normalize(choices.Name ?? Regex.Replace(read.Name, "[^A-Za-z0-9]", string.Empty));
            var stores = read.Entities.Where(e => e.PartOf is null).GroupBy(e => e.Store).OrderByDescending(g => g.Key == "Entity Framework").ThenByDescending(g => g.Count()).ToList();
            foreach (var other in stores.Skip(1))
            {
                notes.Add(new CopyNote(string.Join(", ", other.Select(e => e.Name)), $"están también en {other.Key}, además de en {stores[0].Key}: no se copian; en Stratum, lo que se lee sale de los mismos datos",
                    $"are also in {other.Key}, besides {stores[0].Key}: they aren't copied; in Stratum, reads come from the same data", other.First().At));
            }

            roots = stores.Count == 0 ? [] : [.. stores[0]];
            var provider = Provider();
            var children = Children();
            roots = [.. roots.Where(r => !children.ContainsKey(r.Name))];
            if (choices.Name is null && roots.Any(r => Pascal(r.Name) == name) && !(name.EndsWith('s') && !name.EndsWith("ss", StringComparison.Ordinal)))
            {
                notes.Add(new CopyNote(name, $"el servicio se llama {PropertyTypes.Pluralize(name)}: en Stratum no puede llamarse como una de sus entidades (cámbialo con --name)", $"the service is called {PropertyTypes.Pluralize(name)}: in Stratum it can't have the name of one of its entities (change it with --name)"));
                name = PropertyTypes.Pluralize(name);
            }
            var actions = read.Endpoints.Select(e => (Endpoint: e, Action: Action(e))).Where(a => a.Action is not null).ToDictionary(a => a.Endpoint, a => a.Action!.Value);
            var architecture = choices.Architecture is { } chosen ? Architectures.Validate(chosen) : actions.Count > 0 || roots.Any(r => r.Behavior.Count > 0) ? Architectures.CleanDdd : Architectures.VerticalSlice;
            var definition = new ServiceDefinition { Service = new ServiceInfo { Name = name }, Architecture = architecture, Persistence = roots.Count == 0 ? null : PersistenceSettings.For(provider, name) };
            if (roots.Count == 0 && read.Endpoints.Count == 0)
            {
                definition = ServiceKinds.AsWorker(definition, provider);
            }

            var entities = new List<EntityDefinition>();
            var copies = new List<CopyEntity>();
            foreach (var root in roots)
            {
                var (entity, copy) = Entity(root, name, children);
                entities.Add(entity);
                copies.Add(copy);
            }

            Together(entities, copies);
            definition = definition with
            {
                Enums = enums.Count == 0 ? null : [.. read.Enums.Where(e => enums.Contains(e.Name)).Select(e => new EnumDefinition { Name = e.Name, Values = [.. e.Values.Select(Pascal)] })],
                Types = types.Count == 0 ? null : [.. types.Values],
            };

            var broker = Broker();
            if (broker is not null)
            {
                definition = definition with { Messaging = new MessagingSettings { Broker = broker } };
            }

            definition = Accepted(definition, entities, copies);
            definition = Operations(definition, copies, actions);
            definition = Events(definition, copies);
            var endpoints = Endpoints(definition, copies, actions);
            Hand(definition, endpoints);
            ModelRules.Validate(definition);
            return new CopyPlan { System = system.Name, Service = read.Name, Name = name, Definition = definition, Entities = copies, Endpoints = endpoints, Tasks = [.. tasks.OrderBy(t => Array.IndexOf(Order, t.Kind)).Select((t, i) => t with { Id = $"T{i + 1}" })], Notes = notes };
        }

        private string Provider()
        {
            if (choices.Database is { } chosen)
            {
                return ServicePlanner.ResolveProvider(chosen.ToLowerInvariant(), null);
            }

            var own = read.Stores.Select(s => s switch { "PostgreSQL" => PersistenceSettings.Postgres, "SQL Server" => PersistenceSettings.SqlServer, "MongoDB" => PersistenceSettings.MongoDb, _ => null }).OfType<string>().ToList();
            var relational = own.Where(o => o != PersistenceSettings.MongoDb).ToList();
            var fits = roots.Count > 0 && roots[0].Store == "MongoDB" ? PersistenceSettings.MongoDb : relational.FirstOrDefault() ?? PersistenceSettings.Postgres;
            if (relational.Count > 1)
            {
                notes.Add(new CopyNote("Base de datos", $"el original puede usar {string.Join(" o ", read.Stores)}: se usa {fits} (cámbialo con --db)", $"the original can use {string.Join(" or ", read.Stores)}: {fits} is used (change it with --db)"));
            }
            else if (own.Count == 0 && read.Stores.Count > 0)
            {
                notes.Add(new CopyNote("Base de datos", $"{string.Join(", ", read.Stores)} no vale como base de datos en Stratum: se usa {fits} (cámbialo con --db)", $"{string.Join(", ", read.Stores)} isn't a database for Stratum: {fits} is used (change it with --db)"));
            }

            return fits;
        }

        private string? Broker()
        {
            if (read.Publishes.Count + read.Listens.Count == 0 && choices.Broker is null)
            {
                return null;
            }

            var broker = choices.Broker is { } chosen ? MessagingSettings.Validate(chosen) : read.Messaging.Contains("Azure Service Bus") && !read.Messaging.Contains("RabbitMQ") ? MessagingSettings.AzureServiceBus : MessagingSettings.Kafka;
            if (choices.Broker is null && !read.Messaging.Any(m => m is "Kafka" or "Azure Service Bus"))
            {
                notes.Add(new CopyNote("Eventos", $"el original usa {string.Join(", ", read.Messaging)}, y Stratum, Kafka o Azure Service Bus: se usa {broker} (cámbialo con --broker). Mientras convivan, los eventos de uno no llegan al otro",
                    $"the original uses {string.Join(", ", read.Messaging)}, and Stratum, Kafka or Azure Service Bus: {broker} is used (change it with --broker). While both live, the events of one don't reach the other"));
            }

            return broker;
        }

        // ---- data ----

        /// <summary>
        /// The entities that only exist inside another (the lines of an order): a list of only one of them, without an API of
        /// their own nor anything that points to other entities. In Stratum, the list goes with its owner.
        /// </summary>
        private Dictionary<string, string> Children()
        {
            var children = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entity in roots)
            {
                var owners = roots.Where(r => r.Name != entity.Name && r.Fields.Any(f => f.List && f.Target == entity.Name)).ToList();
                if (owners is not [var owner] || children.ContainsKey(owner.Name) || read.Endpoints.Any(e => AdoptReport.CrudOf(e, [entity]) is not null)
                    || roots.Any(r => r.Name != owner.Name && r.Fields.Any(f => f.Target == entity.Name)))
                {
                    continue;
                }

                if (entity.Fields.All(f => f.Name == "Id" || Kept.Contains(f.Name) || Back(f, owner) || !f.List && (f.Target is null || read.Enums.Any(e => e.Name == f.Target))) && !entity.Fields.Any(f => !Back(f, owner) && Pointed(entity, f) is not null))
                {
                    children[entity.Name] = owner.Name;
                }
            }

            return children;
        }

        private static bool Back(ReadField field, ReadEntity owner) => field.Target == owner.Name || field.Name == owner.Name + "Id";

        /// <summary>The entity a field points to by its name (CatalogTypeId), when there's one and their types fit.</summary>
        private ReadEntity? Pointed(ReadEntity entity, ReadField field)
        {
            if (field.List || field.Target is not null || field.Name.Length < 3 || !field.Name.EndsWith("Id", StringComparison.Ordinal))
            {
                return null;
            }

            var said = field.Name[..^2];
            var to = entity.Fields.FirstOrDefault(f => f.Name == said && !f.List)?.Target ?? said;
            return roots.FirstOrDefault(r => r.Name == to) is { } target && (target.Fields.FirstOrDefault(f => f.Name == "Id")?.Type ?? field.Type) == field.Type ? target : null;
        }

        private (EntityDefinition Entity, CopyEntity Copy) Entity(ReadEntity root, string service, Dictionary<string, string> children)
        {
            var name = Named(root.Name, service);
            var properties = new List<PropertyDefinition>();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            var references = new Dictionary<string, string>(StringComparer.Ordinal);
            var id = root.Fields.FirstOrDefault(f => f.Name == "Id");
            string? original = null;
            var idType = id is null ? "Guid" : id.Type;
            if (idType is "int" or "long" or "short" or "string" or "Guid")
            {
                original = OriginalId;
                var text = idType is "string" or "Guid";
                properties.Add(new PropertyDefinition { Name = OriginalId, Type = text ? "string" : idType == "long" ? "long" : "int", Nullable = true, Rules = new PropertyRules { Unique = true, MaxLength = text ? 100 : null } });
            }

            foreach (var field in root.Fields.Where(f => f.Name != "Id"))
            {
                if (Kept.Contains(field.Name))
                {
                    if (notes.All(n => n.What != "CreatedAt, UpdatedAt"))
                    {
                        notes.Add(new CopyNote("CreatedAt, UpdatedAt", "los datos de cuándo se creó y se cambió cada fila los lleva ya Stratum: no se copian los del original", "when each row was created and changed is already kept by Stratum: the original's aren't copied", root.At));
                    }

                    continue;
                }

                if (Pointed(root, field) is { } target)
                {
                    var to = Named(target.Name, service);
                    var own = target.Name == root.Name;
                    properties.Add(new PropertyDefinition { Name = field.Name, Type = "guid", References = to, Nullable = field.Nullable || own, Unique = field.Unique && !own ? true : null });
                    fields[field.Name] = field.Name;
                    references[field.Name] = to;
                    continue;
                }

                if (field.Target is { } other && roots.FirstOrDefault(r => r.Name == other) is { } near)
                {
                    Navigation(root, field, near, service, properties, fields, references);
                    continue;
                }

                if (field.List && field.Target is { } item && children.GetValueOrDefault(item) == root.Name)
                {
                    var child = read.Entities.First(e => e.Name == item);
                    if (Type(child, valueObject: false, root) is { } line)
                    {
                        properties.Add(new PropertyDefinition { Name = Pascal(field.Name), Type = PropertyTypes.ObjectType, List = true, Of = line });
                        fields[field.Name] = Pascal(field.Name);
                        notes.Add(new CopyNote(item, $"va dentro de {root.Name}, como su lista {field.Name}: no tiene API propia", $"goes inside {root.Name}, as its list {field.Name}: it has no API of its own", child.At));
                    }

                    continue;
                }

                if (field.Target is { } part && read.Entities.FirstOrDefault(e => e.Name == part) is { } inside)
                {
                    if (Type(inside, valueObject: !field.List, root) is { } of)
                    {
                        // "Without address" and "an empty address" are the same when nothing in it is required.
                        var optional = !field.List && (field.Nullable || field.Unsaid && !field.Required) && types[of].Properties.Any(p => !p.Nullable);
                        properties.Add(new PropertyDefinition { Name = Pascal(field.Name), Type = PropertyTypes.ObjectType, List = field.List ? true : null, Of = of, Nullable = optional });
                        fields[field.Name] = Pascal(field.Name);
                    }

                    continue;
                }

                if (Plain(root, field) is { } plain)
                {
                    properties.Add(plain);
                    fields[field.Name] = plain.Name;
                }
            }

            var entity = new EntityDefinition { Name = name, Plural = PropertyTypes.Pluralize(name), Properties = properties, Layout = EntityDefinition.CurrentLayout };
            return (entity, new CopyEntity(root.Name, name, original, fields, references));
        }

        // Order.Buyer: with a BuyerId, that's the one; a list, the other side has it; neither, one is made.
        private void Navigation(ReadEntity root, ReadField field, ReadEntity target, string service, List<PropertyDefinition> properties, Dictionary<string, string> fields, Dictionary<string, string> references)
        {
            var back = target.Fields.Any(f => f.Target == root.Name && !f.List || Pointed(target, f)?.Name == root.Name);
            if (root.Fields.Any(f => f.Name is var n && (n == field.Name + "Id" || n == target.Name + "Id") && Pointed(root, f) is not null) || back)
            {
                return;
            }

            if (field.List)
            {
                notes.Add(new CopyNote($"{root.Name}.{field.Name}", $"es una lista de {target.Name}, y {target.Name} no dice a cuál pertenece: revisa la relación", $"is a list of {target.Name}, and {target.Name} doesn't say which one it belongs to: check the relation", root.At));
                return;
            }

            var own = target.Name == root.Name;
            var to = Named(target.Name, service);
            properties.Add(new PropertyDefinition { Name = field.Name + "Id", Type = "guid", References = to, Nullable = field.Nullable || field.Unsaid && !field.Required || own });
            fields[field.Name + "Id"] = field.Name + "Id";
            references[field.Name + "Id"] = to;
        }

        private PropertyDefinition? Plain(ReadEntity owner, ReadField field)
        {
            var (type, es, en) = AdoptReport.Fit(field, read);
            if (type is null)
            {
                notes.Add(new CopyNote($"{owner.Name}.{field.Name}: {field.Type}{(field.List ? "[]" : string.Empty)}", $"no se copia: {es}", $"isn't copied: {en}", owner.At));
                return null;
            }

            if (es is not null)
            {
                notes.Add(new CopyNote($"{owner.Name}.{field.Name}: {field.Type}", es, en!, owner.At));
            }

            var named = read.Enums.Any(e => e.Name == type) ? type : null;
            if (named is not null)
            {
                enums.Add(named);
            }

            var text = type == "string" && !field.List;
            var number = type is "int" or "long" or "decimal" && !field.List;
            var rules = new PropertyRules
            {
                // Without a length, a text of Stratum has 200 characters at most: the original didn't say so.
                MaxLength = text ? Math.Min(field.MaxLength ?? 4000, ValueRules.MaxTextLength) : null,
                Unique = field.Unique && !field.List && type is "string" or "int" or "long" && field.Unique ? true : null,
                Min = number ? field.Min : null,
                Max = number ? field.Max : null,
            }.OrNull();
            return new PropertyDefinition
            {
                Name = Pascal(field.Name), Type = named is null ? type : PropertyTypes.EnumType, Enum = named, List = field.List ? true : null,
                Nullable = !field.List && !field.Required && (field.Nullable || field.Unsaid), Rules = rules,
            };
        }

        private string? Type(ReadEntity part, bool valueObject, ReadEntity owner)
        {
            var name = part.Name;
            if (types.TryGetValue(name, out var done))
            {
                return done.IsValueObject == valueObject ? name : null;
            }

            var properties = new List<PropertyDefinition>();
            foreach (var field in part.Fields.Where(f => f.Name != "Id" && !Kept.Contains(f.Name) && !Back(f, owner)))
            {
                if (field.List || field.Target is { } inner && read.Entities.Any(e => e.Name == inner))
                {
                    notes.Add(new CopyNote($"{name}.{field.Name}", $"no se copia: en Stratum, {name} lleva dentro datos sencillos", $"isn't copied: in Stratum, {name} has simple data inside", part.At));
                    continue;
                }

                if (Plain(part, field) is { } plain)
                {
                    properties.Add(plain with { Rules = plain.Rules is null ? null : (plain.Rules with { Unique = null }).OrNull() });
                }
            }

            if (properties.Count == 0)
            {
                notes.Add(new CopyNote(name, "no se copia: no se han visto sus datos", "isn't copied: its data wasn't seen", part.At));
                return null;
            }

            types[name] = new ItemTypeDefinition { Name = name, Properties = properties, ValueObject = valueObject ? true : null };
            return name;
        }

        // Two that need each other: neither could be created first.
        private void Together(List<EntityDefinition> entities, List<CopyEntity> copies)
        {
            for (var round = 0; round < entities.Count; round++)
            {
                var circle = entities.SelectMany(e => e.References.Where(r => !r.Nullable).Select(r => (Entity: e, Reference: r))).FirstOrDefault(x => Reaches(x.Reference.References!, x.Entity.Name, []));
                if (circle.Entity is null)
                {
                    return;
                }

                var at = entities.IndexOf(circle.Entity);
                entities[at] = circle.Entity with { Properties = [.. circle.Entity.Properties.Select(p => p == circle.Reference ? p with { Nullable = true } : p)] };
                notes.Add(new CopyNote($"{circle.Entity.Name}.{circle.Reference.Name}", "pasa a ser opcional: las dos entidades se necesitan la una a la otra, y ninguna se podría crear primero", "becomes optional: the two entities need each other, and neither could be created first",
                    read.Entities.FirstOrDefault(e => e.Name == copies[at].Original)?.At));
            }

            bool Reaches(string from, string to, HashSet<string> seen) => from == to || seen.Add(from) && entities.FirstOrDefault(e => e.Name == from) is { } e && e.References.Any(r => !r.Nullable && Reaches(r.References!, to, seen));
        }

        // The same checks as "stratum add entity": the one that doesn't pass is left out, saying why.
        private ServiceDefinition Accepted(ServiceDefinition definition, List<EntityDefinition> entities, List<CopyEntity> copies)
        {
            var order = new List<EntityDefinition>();
            foreach (var entity in entities)
            {
                try
                {
                    // References to the ones that come after are checked together, at the end.
                    var alone = entity with { Properties = [.. entity.Properties.Select(p => p.References is { } r && r != entity.Name && order.All(o => o.Name != r) ? p with { References = null, Unique = null } : p)] };
                    ServicePlanner.ValidateEntity(alone, definition with { Entities = [.. order.Select(o => o with { Properties = [.. o.Properties.Select(p => p with { References = null, Unique = null })] })] });
                    order.Add(entity);
                }
                catch (StratumException ex)
                {
                    var copy = copies.First(c => c.Name == entity.Name);
                    copies.Remove(copy);
                    notes.Add(new CopyNote(copy.Original, $"no se copia: {ex.Message}", $"isn't copied: {ex.Message}", read.Entities.First(e => e.Name == copy.Original).At));
                }
            }

            var names = order.Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
            return definition with { Entities = [.. order.Select(e => e with { Properties = [.. e.Properties.Select(p => p.References is { } r && !names.Contains(r) ? p with { References = null, Unique = null } : p)] })] };
        }

        // ---- API ----

        /// <summary>POST /orders/{id}/ship, or PUT /orders/cancel with the order in the body: something that's done to an entity.</summary>
        private (ReadEntity Entity, string Name, IReadOnlyList<ReadField> Data)? Action(ReadEndpoint endpoint)
        {
            if (endpoint.Method is not ("POST" or "PUT" or "PATCH") || AdoptReport.CrudOf(endpoint, roots) is not null)
            {
                return null;
            }

            var parts = AdoptReport.Parts(endpoint.Route);
            if (parts.Count < 2 || parts[^1].StartsWith('{') || !Regex.IsMatch(parts[^1], "^[A-Za-z][A-Za-z-]*$"))
            {
                return null;
            }

            var one = parts[^2].StartsWith('{');
            var collection = one ? parts.ElementAtOrDefault(parts.Count - 3) : parts[^2];
            if (collection is null || parts.Take(parts.Count - (one ? 3 : 2)).Any(p => p.StartsWith('{')) || AdoptReport.EntityOf(collection, roots) is not { } entity)
            {
                return null;
            }

            var data = endpoint.Body ?? [];
            if (!one)
            {
                // Which one it's done to has to be in the body, or it isn't about one.
                var which = data.FirstOrDefault(f => f.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) || f.Name.Equals(entity.Name + "Id", StringComparison.OrdinalIgnoreCase) || f.Name.Equals(entity.Name + "Number", StringComparison.OrdinalIgnoreCase));
                if (which is null)
                {
                    return null;
                }

                data = [.. data.Where(f => f != which)];
            }

            // A thing in plural is something the entity has (/orders/{id}/items), not something that's done to it.
            // PUT /products/{id}/price: what changes the price can't be called like the price.
            var name = Pascal(parts[^1]);
            name = entity.Fields.Any(f => Pascal(f.Name) == name) ? "Change" + name : name;
            return name.EndsWith('s') && !name.EndsWith("ss", StringComparison.Ordinal) ? null : (entity, name, data);
        }

        private ServiceDefinition Operations(ServiceDefinition definition, List<CopyEntity> copies, Dictionary<ReadEndpoint, (ReadEntity Entity, string Name, IReadOnlyList<ReadField> Data)> actions)
        {
            foreach (var (endpoint, action) in actions.ToList())
            {
                var copy = copies.FirstOrDefault(c => c.Original == action.Entity.Name);
                if (definition.Architecture != Architectures.CleanDdd || copy is null)
                {
                    actions.Remove(endpoint);
                    continue;
                }

                try
                {
                    var data = action.Data.Where(f => !f.List && f.Target is null || read.Enums.Any(e => e.Name == f.Target)).Select(f => Plain(new ReadEntity(action.Name, [], endpoint.At, Certainty.Sure) { Store = string.Empty }, f)).OfType<PropertyDefinition>()
                        .Where(p => p.Enum is null || definition.EnumNames.Contains(p.Enum)).Select(p => p with { Rules = null }).ToList();
                    if (data.Count < action.Data.Count)
                    {
                        notes.Add(new CopyNote($"{copy.Name}.{action.Name}", "no lleva todos los datos que pide el original: revísalos", "doesn't have all the data the original asks for: check them", endpoint.At));
                    }

                    definition = ServicePlanner.AddOperation(definition, copy.Name, new EntityOperation { Name = action.Name, Parameters = data, Event = ModelRules.DefaultEvent(copy.Name, action.Name) });
                }
                catch (StratumException ex)
                {
                    actions.Remove(endpoint);
                    notes.Add(new CopyNote($"{endpoint.Method} {endpoint.Route}", $"queda a mano: {ex.Message}", $"left by hand: {ex.Message}", endpoint.At));
                }
            }

            return definition;
        }

        private List<CopyEndpoint> Endpoints(ServiceDefinition definition, List<CopyEntity> copies, Dictionary<ReadEndpoint, (ReadEntity Entity, string Name, IReadOnlyList<ReadField> Data)> actions)
        {
            var endpoints = new List<CopyEndpoint>();
            var done = new HashSet<(string, string)>();
            foreach (var endpoint in read.Endpoints)
            {
                if (AdoptReport.CrudOf(endpoint, roots) is var (entity, verb) && copies.FirstOrDefault(c => c.Original == entity) is { } copy && done.Add((entity, verb)))
                {
                    var route = Route(definition, copy.Name);
                    var (method, own) = verb switch { "list" => ("GET", route), "get" => ("GET", route + "/{id}"), "create" => ("POST", route), "update" => ("PUT", route + "/{id}"), _ => ("DELETE", route + "/{id}") };
                    endpoints.Add(new CopyEndpoint(endpoint.Method, endpoint.Route, CopyWay.Generated, method, own, copy.Name, verb));
                }
                else if (actions.TryGetValue(endpoint, out var action) && copies.FirstOrDefault(c => c.Original == action.Entity.Name) is { } acted)
                {
                    endpoints.Add(new CopyEndpoint(endpoint.Method, endpoint.Route, CopyWay.Operation, "POST", $"{Route(definition, acted.Name)}/{{id}}/{EntityCodeGen.Kebab(action.Name)}", acted.Name, action.Name));
                }
                else
                {
                    endpoints.Add(new CopyEndpoint(endpoint.Method, endpoint.Route, CopyWay.ByHand, endpoint.Method, endpoint.Route, null, null));
                }
            }

            return endpoints;
        }

        private static string Route(ServiceDefinition definition, string entity) => "/api/v1/" + EntityCodeGen.Kebab(definition.Entities.First(e => e.Name == entity).Plural);

        // ---- events ----

        // OrderCreatedIntegrationEvent → what Stratum publishes when an Order is created; OrderShipped → when it's shipped.
        private ServiceDefinition Events(ServiceDefinition definition, List<CopyEntity> copies)
        {
            foreach (var said in read.Publishes)
            {
                var plain = Regex.Replace(said.Name, "(Integration)?(Event|Message)$", string.Empty);
                var made = copies.SelectMany(c => Subscription.Events.Select(e => (Entity: c.Name, Event: e, Name: c.Original + e))).FirstOrDefault(e => e.Name == plain);
                var done = definition.Entities.SelectMany(e => (e.Operations ?? []).Select(o => (Entity: e.Name, Operation: o))).FirstOrDefault(o => o.Operation.Event == plain);
                if (made.Entity is not null)
                {
                    definition = ServicePlanner.SetPublishedEvent(definition, made.Entity, made.Event, true);
                    notes.Add(new CopyNote(said.Name, $"lo publica Stratum, como {made.Entity}{made.Event}, con todos los datos de {made.Entity}", $"Stratum publishes it, as {made.Entity}{made.Event}, with all the data of {made.Entity}", said.At));
                }
                else if (done.Entity is not null)
                {
                    definition = ServicePlanner.PublishOperation(definition, done.Entity, done.Operation.Name, true);
                    notes.Add(new CopyNote(said.Name, $"lo publica Stratum al hacer {done.Entity}.{done.Operation.Name}", $"Stratum publishes it when {done.Entity}.{done.Operation.Name} is done", said.At));
                }
                else
                {
                    Task("publish", $"Publicar {said.Name}{Carries(said)}: di qué operación lo provoca", $"Publish {said.Name}{Carries(said)}: say which operation causes it", said.At, null);
                }
            }

            return definition;
        }

        private static string Carries(ReadMessage message) => message.Fields?.Where(f => f.Name is not ("Id" or "EventId" or "CreationDate" or "OccurredOn" or "OccurredAt" or "Timestamp")).ToList() is { Count: > 0 } fields ? $" ({string.Join(", ", fields.Select(f => f.Name))})" : string.Empty;

        // ---- what's left ----
        private void Hand(ServiceDefinition definition, List<CopyEndpoint> endpoints)
        {
            var clean = definition.Architecture == Architectures.CleanDdd;
            string File(string entity, string file) => clean ? $"src/{definition.Service.Name}.Domain/{definition.Entities.First(e => e.Name == entity).Plural}/{file}" : $"src/{definition.Service.Name}.Api/Features/{definition.Entities.First(e => e.Name == entity).Plural}/{file}";
            string Endpoints(string entity) => $"src/{definition.Service.Name}.Api/Features/{definition.Entities.First(e => e.Name == entity).Plural}/{entity}Endpoints.cs";
            foreach (var (endpoint, copy) in read.Endpoints.Zip(endpoints))
            {
                var at = endpoint.Code ?? endpoint.At;
                if (copy.Way == CopyWay.Operation)
                {
                    Task("operation", $"Lo que hace {copy.Entity}.{copy.Verb} ({endpoint.Method} {endpoint.Route})", $"What {copy.Entity}.{copy.Verb} does ({endpoint.Method} {endpoint.Route})", at, File(copy.Entity!, $"{copy.Entity}.{copy.Verb}.cs"));
                }
                else if (copy.Way == CopyWay.ByHand && endpoints.Any(e => e != copy && e.Way != CopyWay.ByHand && e.Method == copy.Method && e.Route == copy.Route))
                {
                    // Another version (v1, v2) of one that's already done.
                    notes.Add(new CopyNote($"{endpoint.Method} {endpoint.Route}", "tiene otra versión en el original: se hace una sola", "has another version in the original: only one is made", at));
                }
                else if (copy.Way == CopyWay.ByHand)
                {
                    var about = AdoptReport.Parts(endpoint.Route).Select(p => AdoptReport.EntityOf(p, roots)?.Name).OfType<string>().Select(n => definition.Entities.FirstOrDefault(e => e.Name == n || e.Name == Named(n, definition.Service.Name))?.Name).FirstOrDefault(n => n is not null);
                    Task("endpoint", $"{endpoint.Method} {AdoptReport.Shown(endpoint.Route)}{(endpoint.Method == "gRPC" ? " (Stratum no genera gRPC: hazlo como un endpoint)" : string.Empty)}", $"{endpoint.Method} {AdoptReport.Shown(endpoint.Route)}{(endpoint.Method == "gRPC" ? " (Stratum doesn't generate gRPC: make it an endpoint)" : string.Empty)}", at, about is null ? null : Endpoints(about));
                }
            }

            foreach (var root in roots)
            {
                // What an operation already does has its own task.
                if (definition.Entities.FirstOrDefault(e => e.Name == Named(root.Name, definition.Service.Name)) is { } entity && root.Behavior.Except((entity.Operations ?? []).Select(o => o.Name)).ToList() is { Count: > 0 } rules)
                {
                    Task("rules", $"Las reglas de {root.Name}: {string.Join(", ", rules)}", $"The rules of {root.Name}: {string.Join(", ", rules)}", root.At, File(entity.Name, $"{entity.Name}.cs"));
                }
            }

            foreach (var heard in read.Listens)
            {
                var from = system.Services.Where(s => s.Publishes.Any(p => p.Name == heard.Name)).Select(s => s.Name).ToList();
                Task("event", $"Escuchar {heard.Name}{(from.Count > 0 ? $", de {string.Join(", ", from)}" : string.Empty)}: suscríbete cuando su servicio esté también en Stratum", $"Listen to {heard.Name}{(from.Count > 0 ? $", from {string.Join(", ", from)}" : string.Empty)}: subscribe when its service is in Stratum too", heard.At, null);
            }

            foreach (var target in read.Calls.GroupBy(c => c.Target ?? AdoptReport.Shown(c.What)))
            {
                Task("call", $"Llama a {target.Key} ({string.Join(", ", target.Select(c => AdoptReport.Shown(c.What)).Distinct())}): en Stratum, una copia de sus datos o un cliente", $"It calls {target.Key} ({string.Join(", ", target.Select(c => AdoptReport.Shown(c.What)).Distinct())}): in Stratum, a copy of its data or a client", target.First().At, null);
            }

            foreach (var doubt in read.Doubts.Where(d => d.Topic == "data"))
            {
                notes.Add(new CopyNote("Datos", doubt.Es, doubt.En, doubt.At));
            }
        }

        private void Task(string kind, string es, string en, SourcePlace at, string? where) => tasks.Add(new CopyTask($"T{tasks.Count + 1}", kind, es, en, at, where));

        // An entity can't be called like its service (Locations, in Locations): in singular.
        private static string Named(string entity, string service)
        {
            var name = Pascal(entity);
            return name == service && name.EndsWith('s') && !name.EndsWith("ss", StringComparison.Ordinal) ? name[..^1] : name;
        }
    }

    private static string Pascal(string text)
    {
        var parts = NotWord().Split(text).Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p[1..]);
        var name = string.Concat(parts);
        return name.Length > 0 && char.IsDigit(name[0]) ? "N" + name : name;
    }

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex NotWord();

    // ---- what's kept of each copy ----
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string FileOf(string workspace, string system, string service) => Path.Combine(Path.GetDirectoryName(AdoptStore.PathOf(workspace, system))!, "copies", $"{AdoptStore.Slug(system)}.{AdoptStore.Slug(service)}.json");

    public static IReadOnlyList<CopyPlan> List(string workspace, string? system = null)
    {
        var folder = Path.Combine(Path.GetFullPath(workspace), AdoptStore.Folder, "copies");
        return !Directory.Exists(folder) ? [] : [.. Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal).Select(Read).OfType<CopyPlan>().Where(c => system is null || c.System == system)];
    }

    private static CopyPlan? Read(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<CopyPlan>(AdoptStore.Text(file), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static CopyPlan Load(string workspace, string system, string service) =>
        List(workspace, system).FirstOrDefault(c => c.Service.Equals(service, StringComparison.OrdinalIgnoreCase) || c.Name.Equals(service, StringComparison.OrdinalIgnoreCase))
        ?? throw new StratumException($"{service}, de {system}, no tiene copia en este sistema. Hazla con: stratum adopt copy {system} {service}");

    public static void Save(string workspace, CopyPlan copy)
    {
        var file = FileOf(workspace, copy.System, copy.Service);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        AdoptStore.Write(file, JsonSerializer.Serialize(copy, Json) + "\n");
    }

    /// <summary>Makes the copy: a new service in <paramref name="folder"/> (relative to the system of Stratum).</summary>
    public static CopyPlan Apply(string workspace, ReadSystem system, CopyPlan plan, string? folder, GenerationOptions? options = null)
    {
        folder ??= ServiceName.ToKebab(plan.Name);
        var full = Path.GetFullPath(Path.Combine(Path.GetFullPath(workspace), folder));
        AdoptStore.Outside(system, full);
        if (List(workspace, plan.System).FirstOrDefault(c => c.Service == plan.Service) is { Folder: { } before } && Directory.Exists(Path.Combine(workspace, before)))
        {
            throw new StratumException($"{plan.Service} ya tiene su copia en {before}. Para hacerla otra vez, elimina antes ese servicio.");
        }

        ServicePlanner.CheckNewService(plan.Definition);
        ServicePlanner.NewService(full, plan.Definition, options).Apply();
        var made = plan with { Folder = Path.GetRelativePath(Path.GetFullPath(workspace), full).Replace('\\', '/'), MadeAt = DateTimeOffset.UtcNow };
        Save(workspace, made);
        return made;
    }

    /// <summary>What would be sent to an AI to ask it for a task: this and nothing else. What looks like a password goes hidden.</summary>
    public static string Prompt(ReadSystem system, CopyPlan copy, CopyTask task, IEnumerable<(string At, string Code)> pieces, bool en = false)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(en ? $"The service {copy.Service}, of a system that already exists ({system.Name}), is being copied to Stratum: it's the service {copy.Name}, in {copy.Folder}. This piece has to be brought by hand:"
            : $"El servicio {copy.Service}, de un sistema que ya existe ({system.Name}), se está copiando a Stratum: es el servicio {copy.Name}, en {copy.Folder}. Falta pasar esto a mano:");
        text.AppendLine().AppendLine($"**{(en ? task.En : task.Es)}**").AppendLine();
        text.AppendLine(en ? "This is the original code. Write what does the same in the copy, the way Stratum works (look at the service's model and files first), and propose it with propose_file: it's saved only if I accept it. Never write in the *.g.cs files, nor in the original."
            : "Este es el código original. Escribe lo que hace lo mismo en la copia, a la manera de Stratum (mira antes el modelo y los archivos del servicio), y proponlo con propose_file: solo se guarda si lo acepto. No escribas en los *.g.cs ni en el original.");
        if (task.Where is not null)
        {
            text.AppendLine(en ? $"It would go in {copy.Folder}/{task.Where}." : $"Iría en {copy.Folder}/{task.Where}.");
        }

        text.AppendLine(en ? "The entities of the copy are identified by a Guid; the id they had is in OriginalId. If something of the original can't be done the same way, say so instead of guessing."
            : "Las entidades de la copia se identifican con un Guid; el identificador que tenían está en OriginalId. Si algo del original no se puede hacer igual, dilo en vez de suponerlo.");
        foreach (var (at, code) in pieces)
        {
            text.AppendLine().AppendLine(at).AppendLine("```csharp").AppendLine(AdoptStore.Hidden(code)).AppendLine("```");
        }

        return text.ToString();
    }

    public static CopyTask SetTask(string workspace, string system, string service, string id, bool done)
    {
        var copy = Load(workspace, system, service);
        var task = copy.Tasks.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new StratumException($"No hay ninguna tarea '{id}' en la copia de {copy.Service}.");
        Save(workspace, copy with { Tasks = [.. copy.Tasks.Select(t => t.Id == task.Id ? t with { Done = done } : t)] });
        return task with { Done = done };
    }
}
