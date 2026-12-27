using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Adopt;

/// <summary>How much a finding matters.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Weight>))]
public enum Weight
{
    /// <summary>Something doesn't arrive, or arrives empty.</summary>
    Problem,

    /// <summary>It may be right; someone has to say.</summary>
    Look,
}

/// <summary>Something of a system that was read that doesn't fit.</summary>
/// <param name="Services">The ones it's about.</param>
/// <param name="At">The lines it comes from.</param>
public sealed record AdoptFinding(Weight Weight, IReadOnlyList<string> Services, string Es, string En, IReadOnlyList<SourcePlace> At);

/// <summary>A piece of a service that Stratum wouldn't generate, and why.</summary>
public sealed record ByHand(string What, string Es, string En, SourcePlace? At);

/// <summary>What Stratum could make of a service that was read, and what somebody would have to bring.</summary>
public sealed record ServiceEstimate(string Service)
{
    /// <summary>The endpoints Stratum generates from an entity (list, read, create, change, delete).</summary>
    public IReadOnlyList<ReadEndpoint> Generated { get; init; } = [];

    /// <summary>The rest: with the reason.</summary>
    public IReadOnlyList<ByHand> Endpoints { get; init; } = [];

    /// <summary>Fields of its entities, and how many of them have a type of Stratum.</summary>
    public int Fields { get; init; }

    public int FieldsFit { get; init; }

    /// <summary>Fields that change of type, or have none in Stratum.</summary>
    public IReadOnlyList<ByHand> Types { get; init; } = [];

    /// <summary>Other things to know before copying it.</summary>
    public IReadOnlyList<ByHand> Notes { get; init; } = [];
}

/// <summary>What Stratum says of a system it read: what doesn't fit, and how much of each service it could make (1.4).</summary>
public static partial class AdoptReport
{
    public static IReadOnlyList<AdoptFinding> Findings(ReadSystem system)
    {
        var findings = new List<AdoptFinding>();
        var services = system.Services;
        var publishers = services.SelectMany(s => s.Publishes.Select(m => (Service: s, Message: m))).ToLookup(p => p.Message.Name, StringComparer.Ordinal);
        var listeners = services.SelectMany(s => s.Listens.Select(m => (Service: s, Message: m))).ToLookup(p => p.Message.Name, StringComparer.Ordinal);
        foreach (var heard in listeners)
        {
            var from = publishers[heard.Key].ToList();
            if (from.Count == 0)
            {
                var who = heard.Select(h => h.Service.Name).Distinct().ToList();
                findings.Add(new AdoptFinding(Weight.Problem, who, $"{Join(who, "y")} {(who.Count == 1 ? "escucha" : "escuchan")} {heard.Key}, pero nadie lo publica en lo que se ha leído",
                    $"{Join(who, "and")} {(who.Count == 1 ? "listens" : "listen")} to {heard.Key}, but nothing that was read publishes it", [.. heard.Select(h => h.Message.At)]));
                continue;
            }

            foreach (var (service, message) in heard)
            {
                foreach (var (publisher, sent) in from)
                {
                    Contract(findings, publisher, sent, service, message);
                }
            }
        }

        foreach (var service in services)
        {
            var alone = service.Publishes.Where(p => !listeners.Contains(p.Name)).ToList();
            foreach (var asked in alone.Where(p => p.Question))
            {
                findings.Add(new AdoptFinding(Weight.Problem, [service.Name], $"{service.Name} pregunta con {asked.Name} y espera la respuesta, pero nadie la da en lo que se ha leído",
                    $"{service.Name} asks with {asked.Name} and waits, but nothing that was read answers", [asked.At]));
            }

            var unheard = alone.Where(p => !p.Question).ToList();
            if (unheard.Count > 0)
            {
                var names = unheard.Select(p => p.Name).ToList();
                findings.Add(new AdoptFinding(Weight.Look, [service.Name], $"{service.Name} publica {Join(names, "y")}, y nadie {(names.Count == 1 ? "lo" : "los")} escucha en lo que se ha leído",
                    $"{service.Name} publishes {Join(names, "and")}, and nothing that was read listens to {(names.Count == 1 ? "it" : "them")}", [.. unheard.Select(p => p.At)]));
            }
        }

        // The same database under several services: they can't change it apart.
        foreach (var shared in services.SelectMany(s => s.Databases.Select(d => (Database: d, Service: s))).GroupBy(d => d.Database, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(s => s.Service.Host ?? s.Service.Name).Distinct().Count() > 1))
        {
            var who = shared.Select(s => s.Service.Name).Distinct().ToList();
            findings.Add(new AdoptFinding(Weight.Look, who, $"{Join(who, "y")} usan la misma base de datos ({shared.First().Database}): ninguno puede cambiarla sin el otro",
                $"{Join(who, "and")} use the same database ({shared.First().Database}): neither can change it without the other", []));
        }

        foreach (var service in services)
        {
            foreach (var call in service.Calls.Where(c => c.Protocol == "gRPC" && c.Target is null))
            {
                findings.Add(new AdoptFinding(Weight.Look, [service.Name], $"{service.Name} llama por gRPC a {call.What}, y no se ha encontrado quién responde", $"{service.Name} calls {call.What} by gRPC, and who answers wasn't found", [call.At]));
            }

            foreach (var call in service.Calls.Where(c => c.Protocol == "HTTP"))
            {
                if (call.Target is null && call.OneOf is null)
                {
                    findings.Add(new AdoptFinding(Weight.Look, [service.Name], $"{service.Name} llama a {Shown(call.What)}, y no se ha encontrado quién responde", $"{service.Name} calls {Shown(call.What)}, and who answers wasn't found", [call.At]));
                }
            }

            // They ask each other: if one stops, both do.
            foreach (var other in service.Calls.Select(c => c.Target).OfType<string>().Distinct().Where(t => string.CompareOrdinal(service.Name, t) < 0))
            {
                if (services.FirstOrDefault(s => s.Name == other) is { } back && back.Calls.FirstOrDefault(c => c.Target == service.Name) is { } returned)
                {
                    findings.Add(new AdoptFinding(Weight.Look, [service.Name, other], $"{service.Name} y {other} se llaman el uno al otro: si uno se para, el otro también", $"{service.Name} and {other} call each other: if one stops, so does the other",
                        [service.Calls.First(c => c.Target == other).At, returned.At]));
                }
            }
        }

        return [.. findings.DistinctBy(f => f.Es).OrderBy(f => f.Weight).ThenBy(f => f.Services[0], StringComparer.Ordinal)];
    }

    // The class each side has of the same event: what one expects and the other doesn't send.
    private static void Contract(List<AdoptFinding> findings, ReadService publisher, ReadMessage sent, ReadService listener, ReadMessage heard)
    {
        if (publisher.Name == listener.Name || sent.FullName is null || heard.FullName is null || sent.Fields is null || heard.Fields is null)
        {
            return;
        }

        // MassTransit and NServiceBus tell messages apart by their whole name, namespace included.
        var library = publisher.Messaging.FirstOrDefault(m => m is "MassTransit" or "NServiceBus" or "Rebus");
        if (library is not null && sent.FullName != heard.FullName && sent.Topic is null && heard.Topic is null)
        {
            findings.Add(new AdoptFinding(Weight.Problem, [publisher.Name, listener.Name], $"{sent.Name} no llega a {listener.Name}: {library} distingue los mensajes por su nombre completo, y {publisher.Name} publica {sent.FullName} mientras {listener.Name} espera {heard.FullName}",
                $"{sent.Name} doesn't reach {listener.Name}: {library} tells messages apart by their full name; {publisher.Name} publishes {sent.FullName} while {listener.Name} expects {heard.FullName}", [sent.At, heard.At]));
            return;
        }

        var missing = heard.Fields.Where(f => sent.Fields.All(s => !s.Name.Equals(f.Name, StringComparison.OrdinalIgnoreCase))).Select(f => f.Name).ToList();
        if (missing.Count > 0)
        {
            findings.Add(new AdoptFinding(Weight.Problem, [publisher.Name, listener.Name], $"{listener.Name} espera {Join(missing, "y")} en {heard.Name}, pero {publisher.Name} no lo envía: le llega vacío",
                $"{listener.Name} expects {Join(missing, "and")} in {heard.Name}, but {publisher.Name} doesn't send it: it arrives empty", [sent.At, heard.At]));
        }

        foreach (var field in heard.Fields)
        {
            if (sent.Fields.FirstOrDefault(s => s.Name.Equals(field.Name, StringComparison.OrdinalIgnoreCase)) is { } other && (Loose(other.Type) != Loose(field.Type) || other.List != field.List) && other.Target is null && field.Target is null)
            {
                findings.Add(new AdoptFinding(Weight.Look, [publisher.Name, listener.Name], $"{heard.Name}.{field.Name} es {Type(other)} en {publisher.Name} y {Type(field)} en {listener.Name}",
                    $"{heard.Name}.{field.Name} is {Type(other)} in {publisher.Name} and {Type(field)} in {listener.Name}", [sent.At, heard.At]));
            }
        }
    }

    private static string Type(ReadField field) => field.Type + (field.List ? "[]" : string.Empty);

    // Written the same in JSON.
    private static string Loose(string type) => type switch { "int" or "long" or "short" or "byte" => "int", "decimal" or "double" or "float" => "decimal", "DateTime" or "DateTimeOffset" => "datetime", _ => type };

    public static ServiceEstimate Estimate(ReadService service, ReadSystem system)
    {
        var roots = service.Entities.Where(e => e.PartOf is null).ToList();
        var generated = new List<ReadEndpoint>();
        var hand = new List<ByHand>();
        var done = new HashSet<(string, string)>();
        foreach (var endpoint in service.Endpoints)
        {
            if (service.Kind == ReadKind.Service && CrudOf(endpoint, roots) is { } crud && done.Add(crud))
            {
                generated.Add(endpoint);
                continue;
            }

            var (es, en) = endpoint.Method == "gRPC" ? ("Stratum no genera gRPC", "Stratum doesn't generate gRPC")
                : CrudOf(endpoint, roots) is not null ? ("otra versión de uno que ya se genera", "another version of one that's generated")
                : endpoint.Method == "GET" ? ("consulta propia", "a query of its own") : ("acción propia", "an action of its own");
            hand.Add(new ByHand($"{endpoint.Method} {endpoint.Route}", es, en, endpoint.At));
        }

        var types = new List<ByHand>();
        int fields = 0, fit = 0;
        foreach (var entity in service.Entities)
        {
            foreach (var field in entity.Fields.Where(f => f.Name != "Id"))
            {
                fields++;
                var (type, es, en) = Fit(field, service);
                fit += type is null ? 0 : 1;
                if (es is not null)
                {
                    types.Add(new ByHand($"{entity.Name}.{field.Name}: {Type(field)}", es, en!, entity.At));
                }
            }
        }

        var notes = new List<ByHand>();
        if (roots.Where(e => e.Fields.FirstOrDefault(f => f.Name == "Id") is { Type: not "Guid" }).ToList() is { Count: > 0 } ids)
        {
            var kinds = string.Join(", ", ids.Select(e => e.Fields.First(f => f.Name == "Id").Type).Distinct());
            notes.Add(new ByHand("Id", $"{ids.Count} de sus entidades se identifican con {kinds}; las de Stratum, con Guid", $"{ids.Count} of its entities are identified by {kinds}; Stratum's, by Guid", ids[0].At));
        }

        foreach (var store in service.Stores.Where(s => s is not ("PostgreSQL" or "SQL Server" or "MongoDB")))
        {
            notes.Add(store == "Redis" ? new ByHand(store, service.Stores.Count == 1 && service.Kind == ReadKind.Service ? "guarda sus datos en Redis, y Stratum solo lo usa de caché" : "en Stratum, Redis es solo caché",
                    service.Stores.Count == 1 && service.Kind == ReadKind.Service ? "keeps its data in Redis, and Stratum uses it only as a cache" : "in Stratum, Redis is only a cache", null)
                : new ByHand(store, "Stratum genera para PostgreSQL, SQL Server y MongoDB", "Stratum generates for PostgreSQL, SQL Server and MongoDB", null));
        }

        if (roots.Where(e => e.Behavior.Count > 0).ToList() is { Count: > 0 } rules)
        {
            notes.Add(new ByHand(string.Join(", ", rules.Select(r => r.Name)), $"con reglas dentro ({rules.Sum(r => r.Behavior.Count)} {(rules.Sum(r => r.Behavior.Count) == 1 ? "método" : "métodos")}): se pasan a mano", $"with rules inside (methods: {rules.Sum(r => r.Behavior.Count)}): to bring by hand", rules[0].At));
        }

        if (service.Listens.Count > 0)
        {
            notes.Add(new ByHand($"{service.Listens.Count}", service.Listens.Count == 1 ? "evento que escucha: Stratum genera la suscripción; lo que hace con él, a mano" : "eventos que escucha: Stratum genera las suscripciones; lo que hace con ellos, a mano",
                service.Listens.Count == 1 ? "event it listens to: Stratum generates the subscription; what it does with it, by hand" : "events it listens to: Stratum generates the subscriptions; what it does with them, by hand", service.Listens[0].At));
        }

        if (service.Messaging.Contains("RabbitMQ") && !service.Messaging.Any(m => m is "Kafka" or "Azure Service Bus"))
        {
            notes.Add(new ByHand("RabbitMQ", "los mensajes de Stratum van por Kafka o Azure Service Bus", "Stratum's messages go through Kafka or Azure Service Bus", null));
        }

        if (service.Publishes.Any(p => p.Question) || service.Listens.Any(l => l.Question))
        {
            notes.Add(new ByHand("Request/Respond", "pregunta y espera la respuesta por el bus: en Stratum, una llamada o una copia de los datos", "asks and waits for the answer through the bus: in Stratum, a call or a copy of the data", null));
        }

        if (service.Kind == ReadKind.Identity)
        {
            notes.Add(new ByHand(service.Name, "da la identidad: Stratum lo resuelve con Keycloak, no lo copia", "signs people in: Stratum uses Keycloak for that, it doesn't copy it", null));
        }

        return new ServiceEstimate(service.Name) { Generated = generated, Endpoints = hand, Fields = fields, FieldsFit = fit, Types = types, Notes = notes };
    }

    /// <summary>The type of Stratum a field would have; null and why, when there's none.</summary>
    public static (string? Type, string? Es, string? En) Fit(ReadField field, ReadService service)
    {
        if (field.Target is { } target)
        {
            return service.Enums.Any(e => e.Name == target) || service.Entities.Any(e => e.Name == target) ? (target, null, null)
                : (null, $"{target} no se ha leído como dato: hay que mirarlo", $"{target} wasn't read as data: someone has to look");
        }

        return field.Type switch
        {
            "string" or "int" or "long" or "decimal" or "bool" => (field.Type, null, null),
            "Guid" => ("guid", null, null),
            "DateOnly" => ("date", null, null),
            "DateTime" or "DateTimeOffset" => ("datetime", null, null),
            "short" or "byte" or "ushort" or "uint" => ("int", "pasaría a int", "would be int"),
            "double" or "float" => ("decimal", "pasaría a decimal", "would be decimal"),
            "Uri" or "char" => ("string", "pasaría a string", "would be string"),
            _ => (null, "Stratum no tiene ese tipo", "Stratum has no such type"),
        };
    }

    /// <summary>The entity and which of the five an endpoint is, if Stratum would generate it; null if it's something else.</summary>
    internal static (string Entity, string Verb)? CrudOf(ReadEndpoint endpoint, IReadOnlyList<ReadEntity> entities)
    {
        var parts = Parts(endpoint.Route);
        var one = parts.Count > 1 && parts[^1].StartsWith('{') && parts[^1].Contains("id", StringComparison.OrdinalIgnoreCase);
        var name = one ? parts[^2] : parts.LastOrDefault();
        if (name is null || name.StartsWith('{') || parts.Take(parts.Count - (one ? 2 : 1)).Any(p => p.StartsWith('{')))
        {
            return null;
        }

        var verb = (endpoint.Method, one) switch { ("GET", false) => "list", ("GET", true) => "get", ("POST", false) => "create", ("PUT", _) => "update", ("DELETE", true) => "delete", _ => null };
        return verb is null || EntityOf(name, entities) is not { } entity ? null : (entity.Name, verb);
    }

    /// <summary>The pieces of a route, without what goes before what it's about (api, v1).</summary>
    internal static List<string> Parts(string route) => [.. route.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => !Version().IsMatch(p))];

    /// <summary>The entity a piece of a route is about: orders → Order; /api/catalog/items → CatalogItem.</summary>
    internal static ReadEntity? EntityOf(string piece, IReadOnlyList<ReadEntity> entities)
    {
        var plain = piece.Replace("-", string.Empty, StringComparison.Ordinal);
        return entities.FirstOrDefault(e => e.Name.Equals(plain, StringComparison.OrdinalIgnoreCase) || PropertyTypes.Pluralize(e.Name).Equals(plain, StringComparison.OrdinalIgnoreCase))
            ?? entities.FirstOrDefault(e => PropertyTypes.Pluralize(e.Name).EndsWith(plain, StringComparison.OrdinalIgnoreCase) && plain.Length > 3);
    }

    /// <summary>A route as it's shown: what isn't known, as "…".</summary>
    public static string Shown(string route) => route.Replace("/{?}/", "/…/", StringComparison.Ordinal).Replace("{?}", "…", StringComparison.Ordinal);

    private static string Join(IReadOnlyList<string> names, string and) => names.Count < 2 ? names.FirstOrDefault() ?? string.Empty : string.Join(", ", names.SkipLast(1)) + $" {and} " + names[^1];

    [GeneratedRegex(@"^(api|v\d+(\.\d+)?|v?\{.*version.*\})$", RegexOptions.IgnoreCase)]
    private static partial Regex Version();
}
