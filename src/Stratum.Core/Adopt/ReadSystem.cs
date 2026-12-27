using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stratum.Core.Adopt;

/// <summary>How sure Stratum is of something it read in a system it didn't make (1.4).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Certainty>))]
public enum Certainty
{
    /// <summary>It's written there, in a way that can't mean anything else.</summary>
    Sure,

    /// <summary>It follows from what's written: an event that's created but whose way to the broker isn't seen.</summary>
    Deduced,

    /// <summary>The AI says so, about a line that exists; not accepted by anyone yet.</summary>
    Suggested,
}

/// <summary>Where something was read: the file, relative to the system, and the line (from 1).</summary>
public sealed record SourcePlace(string File, int Line)
{
    public override string ToString() => $"{File}:{Line}";
}

/// <summary>What a runnable project of the system is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReadKind>))]
public enum ReadKind
{
    /// <summary>It has an API, data or listens to events.</summary>
    Service,

    /// <summary>A door for others: YARP, Ocelot, or an API that only puts together what others answer (BFF).</summary>
    Gateway,

    /// <summary>Pages for people.</summary>
    Web,

    /// <summary>Who signs people in (IdentityServer, OpenIddict, ASP.NET Core Identity).</summary>
    Identity,
}

/// <summary>A system that wasn't made with Stratum, as it was read: nothing of it was compiled, run or changed.</summary>
public sealed record ReadSystem
{
    public required string Name { get; init; }

    /// <summary>The folder that was read.</summary>
    public required string Root { get; init; }

    public DateTimeOffset ReadAt { get; init; }

    /// <summary>Its commit, if it's in git.</summary>
    public string? Commit { get; init; }

    public string StratumVersion { get; init; } = StratumInfo.Version;

    public IReadOnlyList<ReadService> Services { get; init; } = [];

    /// <summary>Projects that were left out, and why (tests, tools, mobile apps…).</summary>
    public IReadOnlyList<LeftOut> LeftOut { get; init; } = [];

    /// <summary>Code of the system that wasn't there to be read (a submodule not downloaded…).</summary>
    public IReadOnlyList<MissingCode> Missing { get; init; } = [];

    /// <summary>Services that are already of Stratum (their stratum.json): this isn't the way to work with them.</summary>
    public int FromStratum { get; init; }

    /// <summary>What an AI said of what wasn't understood, each with its line: checked, and accepted or not by somebody.</summary>
    public IReadOnlyList<AdoptSuggestion> Suggestions { get; init; } = [];

    /// <summary>Files read, lines of C# in them.</summary>
    public int Files { get; init; }

    public int Lines { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json) + "\n";

    public static ReadSystem FromJson(string json) =>
        JsonSerializer.Deserialize<ReadSystem>(json, Json) ?? throw new StratumException("El archivo no es la lectura de un sistema.");
}

/// <summary>A project left out of the reading.</summary>
public sealed record LeftOut(string Project, string Es, string En);

/// <summary>A service (or a gateway, a web) of a system that was read; or a module of a modular monolith.</summary>
public sealed record ReadService
{
    public required string Name { get; init; }

    public required ReadKind Kind { get; init; }

    /// <summary>Its runnable project, relative to the system.</summary>
    public required string Project { get; init; }

    /// <summary>For a module: the project that hosts it (Name of the monolith).</summary>
    public string? Host { get; init; }

    /// <summary>Every project it is made of (its own; the ones it shares with others are not here).</summary>
    public IReadOnlyList<string> Projects { get; init; } = [];

    /// <summary>net10.0, net472…</summary>
    public string? Framework { get; init; }

    /// <summary>PostgreSQL, SQL Server, MongoDB, Redis…</summary>
    public IReadOnlyList<string> Stores { get; init; } = [];

    /// <summary>The names of its databases, when they're written (never how to connect to them).</summary>
    public IReadOnlyList<string> Databases { get; init; } = [];

    /// <summary>How it talks to the others: MassTransit, RabbitMQ, Azure Service Bus, Kafka, its own bus…</summary>
    public IReadOnlyList<string> Messaging { get; init; } = [];

    public IReadOnlyList<ReadEndpoint> Endpoints { get; init; } = [];

    public IReadOnlyList<ReadEntity> Entities { get; init; } = [];

    /// <summary>The lists of values its entities use.</summary>
    public IReadOnlyList<ReadEnum> Enums { get; init; } = [];

    public IReadOnlyList<ReadMessage> Publishes { get; init; } = [];

    public IReadOnlyList<ReadMessage> Listens { get; init; } = [];

    /// <summary>What it asks other services for, by HTTP or gRPC.</summary>
    public IReadOnlyList<ReadCall> Calls { get; init; } = [];

    /// <summary>What Stratum saw and doesn't understand: said, not guessed.</summary>
    public IReadOnlyList<Doubt> Doubts { get; init; } = [];

    /// <summary>Lines of C# of its own projects.</summary>
    public int Lines { get; init; }
}

/// <param name="Method">GET, POST…; or gRPC.</param>
/// <param name="Route">/api/orders/{id}, whole.</param>
/// <param name="Handler">The method that answers.</param>
public sealed record ReadEndpoint(string Method, string Route, string Handler, SourcePlace At, Certainty Certainty)
{
    /// <summary>The type of its body, if it takes one.</summary>
    public string? Request { get; init; }

    /// <summary>The data of its body, when its class is in the code.</summary>
    public IReadOnlyList<ReadField>? Body { get; init; }

    /// <summary>Where the code that answers is, when it isn't where the route is.</summary>
    public SourcePlace? Code { get; init; }

    /// <summary>What it returns, if it says so.</summary>
    public string? Response { get; init; }
}

public sealed record ReadEntity(string Name, IReadOnlyList<ReadField> Fields, SourcePlace At, Certainty Certainty)
{
    /// <summary>Its set in the context (Orders) or its table, if it says so.</summary>
    public string? Table { get; init; }

    /// <summary>Entity Framework, MongoDB, Marten…</summary>
    public required string Store { get; init; }

    /// <summary>It is part of another one (an owned type, a value object).</summary>
    public string? PartOf { get; init; }

    /// <summary>It has methods that change it: rules of its own.</summary>
    public IReadOnlyList<string> Behavior { get; init; } = [];
}

/// <param name="Type">As it's written in C#, without its "?".</param>
/// <param name="Target">The entity or list of values it points to.</param>
public sealed record ReadField(string Name, string Type, bool Nullable = false, bool List = false, string? Target = null)
{
    /// <summary>The class of the system that has the value inside (CustomerId with its Guid).</summary>
    public string? Wrapper { get; init; }

    /// <summary>The code doesn't say whether it may be missing (from before nullable reference types).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unsaid { get; init; }

    /// <summary>[Required], IsRequired().</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Required { get; init; }

    /// <summary>[MaxLength(50)], [StringLength(50)], HasMaxLength(50).</summary>
    public int? MaxLength { get; init; }

    /// <summary>[Range(1, 10)].</summary>
    public decimal? Min { get; init; }

    public decimal? Max { get; init; }

    /// <summary>A unique index over it alone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unique { get; init; }
}

public sealed record ReadEnum(string Name, IReadOnlyList<string> Values, SourcePlace At);

/// <summary>A message between services: an event, or a question that waits for its answer.</summary>
public sealed record ReadMessage(string Name, SourcePlace At, Certainty Certainty)
{
    /// <summary>With its namespace: some libraries (MassTransit) tell the messages apart by it.</summary>
    public string? FullName { get; init; }

    /// <summary>What it carries; null when its class isn't in the code that was read (a package).</summary>
    public IReadOnlyList<ReadField>? Fields { get; init; }

    /// <summary>Who handles it, or who publishes it (the class).</summary>
    public string? Class { get; init; }

    /// <summary>It waits for an answer (IRequestClient, RespondAsync).</summary>
    public bool Question { get; init; }

    /// <summary>The name in the broker, when it's written.</summary>
    public string? Topic { get; init; }
}

/// <param name="Protocol">HTTP or gRPC.</param>
/// <param name="What">GET /catalog/products/{id}, or the gRPC service.</param>
/// <param name="Target">The service it reaches, when it's known.</param>
public sealed record ReadCall(string Protocol, string What, string? Target, SourcePlace At, Certainty Certainty)
{
    /// <summary>Several have that route, and the code doesn't say which.</summary>
    public IReadOnlyList<string>? OneOf { get; init; }
}

/// <summary>Something that was seen and not understood.</summary>
/// <param name="Topic">api, data, events or calls.</param>
/// <param name="Es">In words.</param>
/// <param name="Code">The line, as it's written.</param>
public sealed record Doubt(string Topic, string Es, string En, string Code, SourcePlace At);

/// <summary>Code of the system that wasn't there.</summary>
public sealed record MissingCode(string Path, string Es, string En);
