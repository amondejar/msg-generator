namespace Stratum.Core.Model;

/// <summary>
/// Single source of truth for a generated service. It is serialized as <c>stratum.json</c>
/// at the root of every generated service, so the CLI and the visual editor can
/// read it back later (regenerate, add entities, upgrade templates...).
/// </summary>
public sealed record ServiceDefinition
{
    public string StratumVersion { get; init; } = StratumInfo.Version;

    public required ServiceInfo Service { get; init; }

    /// <summary><see cref="Architectures.VerticalSlice"/> (default) or <see cref="Architectures.CleanDdd"/>.</summary>
    public string Architecture { get; init; } = Architectures.VerticalSlice;

    /// <summary>
    /// What the service is: null (or <see cref="ServiceKinds.Api"/>) a service with its entities' API;
    /// <see cref="ServiceKinds.Worker"/> a service without a public API that reacts (events, replicas, scheduled jobs).
    /// </summary>
    public string? Kind { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsWorker => Kind == ServiceKinds.Worker;

    /// <summary>Its database is MongoDB: documents, without schemas or migrations (1.1).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesMongo => Persistence?.Provider == PersistenceSettings.MongoDb;

    /// <summary>It has a database whose changes go in EF Core migrations.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMigrations => Persistence is not null && !UsesMongo;

    public FeatureSet Features { get; init; } = new();

    /// <summary>Scheduled jobs: tasks run in the background every interval ("stratum job add"). Null when there are none.</summary>
    public IReadOnlyList<JobDefinition>? Jobs { get; init; }

    /// <summary>Null until the first entity is added.</summary>
    public PersistenceSettings? Persistence { get; init; }

    public IReadOnlyList<EntityDefinition> Entities { get; init; } = [];

    /// <summary>Integration events between services. Null: the service doesn't use messaging.</summary>
    public MessagingSettings? Messaging { get; init; }

    /// <summary>Events of other services this one reacts to. Null when there are none.</summary>
    public IReadOnlyList<Subscription>? Subscriptions { get; init; }

    /// <summary>
    /// Local copies of entities of other services, kept up to date with their Created/Updated/Deleted events
    /// ("stratum replica add"). Null when there are none.
    /// </summary>
    public IReadOnlyList<ReplicaDefinition>? Replicas { get; init; }

    /// <summary>Processes with several steps and time limits, usually between services ("stratum process set"). Null when there are none.</summary>
    public IReadOnlyList<ProcessDefinition>? Processes { get; init; }

    /// <summary>Enumerations entities can use as property types.</summary>
    public IReadOnlyList<EnumDefinition>? Enums { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyCollection<string> EnumNames => [.. (Enums ?? []).Select(e => e.Name)];

    /// <summary>
    /// Types of the items of a list property ("Items:OrderItem[]"): part of the entity that owns the list, stored in
    /// a table of their own and replaced with the list.
    /// </summary>
    public IReadOnlyList<ItemTypeDefinition>? Types { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyCollection<string> TypeNames => [.. (Types ?? []).Select(t => t.Name)];

    /// <summary>The value objects among <see cref="Types"/> ("stratum valueobject").</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ItemTypeDefinition> ValueObjects => [.. (Types ?? []).Where(t => t.IsValueObject)];

    /// <summary>
    /// Property renames not yet captured by a migration. Without them EF Core would drop the column and
    /// create a new one (losing data); Stratum turns them into <c>RenameColumn</c>. Null when there are none.
    /// </summary>
    public IReadOnlyList<PropertyRename>? PendingRenames { get; init; }
}

/// <summary>A property renamed in Stratum (Studio or "stratum entity update --rename").</summary>
public sealed record PropertyRename
{
    public required string Entity { get; init; }

    public required string From { get; init; }

    public required string To { get; init; }
}

/// <summary>A task run in the background every <see cref="Every"/> (its code is yours: Jobs/&lt;Name&gt;Job.cs).</summary>
public sealed record JobDefinition
{
    /// <summary>PascalCase, e.g. <c>SendDigest</c>: the class is <c>SendDigestJob</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Interval: "30s", "5m", "1h", "1d" or combined ("1h30m"); configurable at run time (Jobs:&lt;Name&gt;:Every).</summary>
    public required string Every { get; init; }
}

public static class ServiceKinds
{
    /// <summary>A service with the API of its entities (the default).</summary>
    public const string Api = "api";

    /// <summary>
    /// A service without a public API: it reacts to other services' events, keeps replicas and runs scheduled jobs.
    /// It keeps the health endpoints (and Stratum's diagnostics in Development) and its database (inbox, outbox, replicas).
    /// </summary>
    public const string Worker = "worker";

    public static IReadOnlyList<string> All { get; } = [Api, Worker];

    public static string Validate(string value) =>
        All.Contains(value)
            ? value
            : throw new StratumException($"Tipo de servicio '{value}' no soportado. Opciones: {string.Join(", ", All)}.");

    /// <summary>
    /// <paramref name="definition"/> as a worker: vertical slice, no API features (OpenAPI, MCP, auth) and a database
    /// from the start (durable inbox and outbox, replicas).
    /// </summary>
    public static ServiceDefinition AsWorker(ServiceDefinition definition, string? provider = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition with
        {
            Kind = Worker,
            Architecture = Architectures.VerticalSlice,
            Features = definition.Features with { OpenApi = false, Mcp = false, Auth = false },
            Persistence = definition.Persistence ?? PersistenceSettings.For(provider ?? PersistenceSettings.Postgres, definition.Service.Name),
        };
    }
}

public static class Architectures
{
    /// <summary>One project organized by feature; endpoints use EF Core directly.</summary>
    public const string VerticalSlice = "vertical-slice";

    /// <summary>Domain / Application / Infrastructure / Api, aggregates with domain events, use-case handlers.</summary>
    public const string CleanDdd = "clean-ddd";

    public static IReadOnlyList<string> All { get; } = [VerticalSlice, CleanDdd];

    public static string Validate(string value) =>
        All.Contains(value)
            ? value
            : throw new StratumException($"Arquitectura '{value}' no soportada. Opciones: {string.Join(", ", All)}.");
}

public sealed record ServiceInfo
{
    /// <summary>PascalCase service name, e.g. <c>Orders</c>. Used for namespaces and project names.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Who owns the service ("@alice", "@acme/payments", an email): its lines of .github/CODEOWNERS, so GitHub asks them
    /// to review the pull requests that touch it ("stratum owners set"). Null when it has none.
    /// </summary>
    public IReadOnlyList<string>? Owners { get; init; }
}

/// <summary>
/// Cross-cutting concerns. The non-negotiable baseline (project layout, health checks,
/// ProblemDetails, correlation id, structured logging, validated options) is always generated;
/// these flags only cover the parts a team may reasonably opt out of.
/// </summary>
public sealed record FeatureSet
{
    /// <summary>OpenTelemetry traces, metrics and logs with OTLP export.</summary>
    public bool Observability { get; init; } = true;

    /// <summary>OpenAPI document generated from the endpoints.</summary>
    public bool OpenApi { get; init; } = true;

    /// <summary>Standard resilience pipeline (retry, timeout, circuit breaker) for every HttpClient.</summary>
    public bool Resilience { get; init; } = true;

    /// <summary>JWT bearer authentication with an "authenticated by default" fallback policy.</summary>
    public bool Auth { get; init; }

    /// <summary>Integration tests with WebApplicationFactory.</summary>
    public bool Tests { get; init; } = true;

    /// <summary>Multi-stage Dockerfile running as non-root.</summary>
    public bool Docker { get; init; } = true;

    /// <summary>GitHub Actions pipeline.</summary>
    public bool Ci { get; init; } = true;

    /// <summary>MCP server at /mcp: the entities' CRUD and operations as tools for AI assistants.</summary>
    public bool Mcp { get; init; }

    /// <summary>
    /// Cache (HybridCache; with Aspire, Redis, Valkey or Garnet shared by the instances): the reads of the entities
    /// (GET by id and lists) are cached and forgotten when they change. Off is not written (older stratum.json files stay as they were).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Cache { get; init; }

    public static IReadOnlyList<string> Names { get; } =
        ["observability", "openApi", "resilience", "auth", "tests", "docker", "ci", "mcp", "cache"];

    public bool IsEnabled(string feature) => feature.ToUpperInvariant() switch
    {
        "OBSERVABILITY" => Observability,
        "OPENAPI" => OpenApi,
        "RESILIENCE" => Resilience,
        "AUTH" => Auth,
        "TESTS" => Tests,
        "DOCKER" => Docker,
        "CI" => Ci,
        "MCP" => Mcp,
        "CACHE" => Cache,
        _ => throw new StratumException($"Feature desconocida en plantilla: '{feature}'. Válidas: {string.Join(", ", Names)}."),
    };

    public FeatureSet With(string feature, bool enabled) => feature.ToUpperInvariant() switch
    {
        "OBSERVABILITY" => this with { Observability = enabled },
        "OPENAPI" => this with { OpenApi = enabled },
        "RESILIENCE" => this with { Resilience = enabled },
        "AUTH" => this with { Auth = enabled },
        "TESTS" => this with { Tests = enabled },
        "DOCKER" => this with { Docker = enabled },
        "CI" => this with { Ci = enabled },
        "MCP" => this with { Mcp = enabled },
        "CACHE" => this with { Cache = enabled },
        _ => throw new StratumException($"Feature desconocida: '{feature}'. Válidas: {string.Join(", ", Names)}."),
    };
}
