namespace Stratum.Core.Model;

/// <summary>
/// Names the generated classes can't take because the compiler would confuse them: a .NET type the code uses by its
/// short name (Task, Guid, Type...), or the service's own root namespace (an entity Product in the service Product).
/// </summary>
public static class NameClashes
{
    /// <summary>
    /// .NET types used by their short name in every service: the implicit usings of a web project (System, System.IO,
    /// System.Threading(.Tasks), Microsoft.AspNetCore.Http...), EF Core and the Stratum libraries. A class of the model
    /// with one of these names hides it in its namespace, and makes it ambiguous in every file that imports that namespace.
    /// Only the non-generic ones: List&lt;T&gt; and a class List don't collide.
    /// </summary>
    private static readonly Dictionary<string, string> DotNetTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Action"] = "System.Action", ["Array"] = "System.Array", ["Attribute"] = "System.Attribute",
        ["Boolean"] = "System.Boolean", ["Byte"] = "System.Byte", ["Char"] = "System.Char", ["Console"] = "System.Console",
        ["Convert"] = "System.Convert", ["DateOnly"] = "System.DateOnly", ["DateTime"] = "System.DateTime",
        ["DateTimeOffset"] = "System.DateTimeOffset", ["Decimal"] = "System.Decimal", ["Delegate"] = "System.Delegate",
        ["Double"] = "System.Double", ["Enum"] = "System.Enum", ["Environment"] = "System.Environment",
        ["Exception"] = "System.Exception", ["Guid"] = "System.Guid", ["Index"] = "System.Index", ["Int16"] = "System.Int16",
        ["Int32"] = "System.Int32", ["Int64"] = "System.Int64", ["Math"] = "System.Math", ["Nullable"] = "System.Nullable",
        ["Object"] = "System.Object", ["Random"] = "System.Random", ["Range"] = "System.Range", ["Single"] = "System.Single",
        ["String"] = "System.String", ["TimeOnly"] = "System.TimeOnly", ["TimeSpan"] = "System.TimeSpan",
        ["TimeZoneInfo"] = "System.TimeZoneInfo", ["Tuple"] = "System.Tuple", ["Type"] = "System.Type", ["Uri"] = "System.Uri",
        ["Version"] = "System.Version", ["ArgumentException"] = "System.ArgumentException",
        ["ArgumentNullException"] = "System.ArgumentNullException", ["InvalidOperationException"] = "System.InvalidOperationException",
        ["File"] = "System.IO.File", ["Directory"] = "System.IO.Directory", ["Path"] = "System.IO.Path", ["Stream"] = "System.IO.Stream",
        ["CancellationToken"] = "System.Threading.CancellationToken", ["Thread"] = "System.Threading.Thread",
        ["Timer"] = "System.Threading.Timer", ["Lock"] = "System.Threading.Lock", ["Monitor"] = "System.Threading.Monitor",
        ["Task"] = "System.Threading.Tasks.Task", ["ValueTask"] = "System.Threading.Tasks.ValueTask",
        ["Parallel"] = "System.Threading.Tasks.Parallel", ["Enumerable"] = "System.Linq.Enumerable", ["Queryable"] = "System.Linq.Queryable",
        ["Results"] = "Microsoft.AspNetCore.Http.Results", ["TypedResults"] = "Microsoft.AspNetCore.Http.TypedResults",
        ["HttpContext"] = "Microsoft.AspNetCore.Http.HttpContext", ["Endpoint"] = "Microsoft.AspNetCore.Http.Endpoint",
        ["StatusCodes"] = "Microsoft.AspNetCore.Http.StatusCodes", ["Route"] = "Microsoft.AspNetCore.Routing.Route",
        ["Host"] = "Microsoft.Extensions.Hosting.Host", ["Logger"] = "Microsoft.Extensions.Logging.Logger",
        ["LogLevel"] = "Microsoft.Extensions.Logging.LogLevel", ["DbContext"] = "Microsoft.EntityFrameworkCore.DbContext",
        ["EF"] = "Microsoft.EntityFrameworkCore.EF",
        ["Entity"] = "Stratum.Ddd.Entity", ["AggregateRoot"] = "Stratum.Ddd.AggregateRoot", ["DomainEvent"] = "Stratum.Ddd.DomainEvent",
        ["DomainException"] = "Stratum.Ddd.DomainException", ["IntegrationEvent"] = "Stratum.Messaging.IntegrationEvent",
        ["MessageContext"] = "Stratum.Messaging.MessageContext", ["MessageEnvelope"] = "Stratum.Messaging.MessageEnvelope",
        ["InboxMessage"] = "Stratum.Messaging.InboxMessage", ["OutboxMessage"] = "Stratum.Messaging.OutboxMessage",
    };

    /// <summary>A more specific name for the usual ones.</summary>
    private static readonly Dictionary<string, string> Suggestions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Task"] = "WorkItem, TodoItem", ["Type"] = "Category, ProductType", ["File"] = "Document, Attachment",
        ["Route"] = "DeliveryRoute, Itinerary", ["Version"] = "Revision, Release", ["Index"] = "IndexEntry",
        ["Range"] = "PriceRange", ["Action"] = "UserAction", ["Thread"] = "Conversation", ["Timer"] = "Countdown",
        ["Exception"] = "Incident", ["Path"] = "Trail", ["Host"] = "HostServer", ["Lock"] = "Reservation",
        ["Entity"] = "Record", ["Endpoint"] = "ApiEndpoint", ["Results"] = "Outcome", ["Logger"] = "AuditLog",
        ["Directory"] = "Folder", ["Stream"] = "Channel", ["Environment"] = "Stage",
    };

    /// <summary>The .NET type a name would hide (System.Threading.Tasks.Task for "Task"), or null.</summary>
    public static string? DotNetType(string name) => DotNetTypes.TryGetValue(name, out var full) ? full : null;

    /// <summary>
    /// Throws when a new class of the model (<paramref name="kind"/>, with its article: "la entidad", "el enumerado", "el tipo") can't have
    /// <paramref name="name"/> in the service <paramref name="service"/>.
    /// </summary>
    public static void CheckModelName(string name, string kind, string service)
    {
        if (string.Equals(name, service, StringComparison.OrdinalIgnoreCase))
        {
            throw new StratumException(
                $"{char.ToUpperInvariant(kind[0])}{kind[1..]} no puede llamarse igual que el servicio ({name}): {service} ya es el espacio de nombres de todo el servicio " +
                $"({service}.Api, {service}.Domain...) y el compilador confundiría la clase {name} con él fuera de su carpeta " +
                $"(\"'{name}' is a namespace but is used like a type\"). Dale otro nombre, o llama al servicio por su dominio " +
                $"o en plural (p. ej. el servicio Catalog o {name}s, con {kind} {name}).");
        }

        if (DotNetType(name) is { } full)
        {
            throw new StratumException(
                $"'{name}' coincide con {full}, un tipo de .NET que usa el código generado (y el tuyo) por su nombre corto: " +
                $"{kind} lo taparía y el compilador los confundiría. Elige un nombre más concreto " +
                $"(p. ej. {(Suggestions.TryGetValue(name, out var better) ? better : $"{service}{name}")}).");
        }
    }

    /// <summary>
    /// The classes of an existing service with one of those names (from before Stratum 0.54, which didn't check them):
    /// the generated code works around them, but your own code outside their folder may not.
    /// </summary>
    public static IReadOnlyList<string> Existing(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var service = definition.Service.Name;
        var found = new List<string>();
        if (DotNetType(service) is { } serviceType)
        {
            found.Add($"el servicio {service} tapa {serviceType} en todo su código (su espacio de nombres)");
        }

        foreach (var (name, kind) in definition.Entities.Select(e => (e.Name, "la entidad"))
                     .Concat(definition.EnumNames.Select(n => (n, "el enumerado"))).Concat(definition.TypeNames.Select(n => (n, "el tipo"))))
        {
            if (string.Equals(name, service, StringComparison.OrdinalIgnoreCase))
            {
                var entity = definition.Entities.FirstOrDefault(e => e.Name == name);
                var full = entity is null ? null
                    : definition.Architecture == Architectures.CleanDdd ? $"{service}.Domain.{entity.Plural}.{name}" : $"{service}.Api.Features.{entity.Plural}.{name}";
                found.Add(full is null
                    ? $"{kind} {name} se llama igual que el servicio: fuera de su carpeta, escríbelo con su nombre completo (global::{service}...)"
                    : $"{kind} {name} se llama igual que el servicio: en tus archivos que la usen fuera de su carpeta{(definition.Architecture == Architectures.CleanDdd ? $" (p. ej. {name}Repository.cs)" : string.Empty)}, " +
                      $"añade bajo la línea namespace: using {name} = global::{full};");
            }
            else if (DotNetType(name) is { } full)
            {
                found.Add($"{kind} {name} tapa {full}: donde importes su espacio de nombres, escribe el de .NET con su nombre completo");
            }
        }

        return found;
    }

    /// <summary>Throws when a new service can't be called <paramref name="name"/>: its root namespace would hide a .NET type.</summary>
    public static void CheckServiceName(string name)
    {
        if (DotNetType(name) is { } full)
        {
            throw new StratumException(
                $"'{name}' coincide con {full}, un tipo de .NET que usa el código generado por su nombre corto: el espacio de " +
                $"nombres del servicio ({name}.Api...) lo taparía en todo el servicio. Elige otro nombre (p. ej. {name}s o {name}Service).");
        }
    }
}
