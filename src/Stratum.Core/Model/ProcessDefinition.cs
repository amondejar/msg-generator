namespace Stratum.Core.Model;

/// <summary>
/// A process that takes several steps, and usually several services ("book, pay, confirm; without a payment in 15 minutes,
/// cancel"): "stratum process set". It belongs to an entity (clean-ddd), whose service coordinates it: it starts when the entity
/// is created (or with one of its operations), each operation moves it on, and in the others it's their own events that do things.
/// </summary>
public sealed record ProcessDefinition
{
    public const string OnCreated = "Created";

    /// <summary>In PascalCase: "BookingPayment".</summary>
    public required string Name { get; init; }

    public required string Entity { get; init; }

    /// <summary><see cref="OnCreated"/> (null), or the operation that starts it.</summary>
    public string? Starts { get; init; }

    public IReadOnlyList<ProcessStepDefinition> Steps { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public string StartsWith => Starts ?? OnCreated;
}

/// <summary>Something the process waits for ("Payment"), maybe for a limited time.</summary>
public sealed record ProcessStepDefinition
{
    public required string Name { get; init; }

    /// <summary>"15m", "2h", "1d". Null: as long as it takes.</summary>
    public string? Limit { get; init; }

    /// <summary>What it does when the time runs out. Null with a <see cref="Limit"/>: it's only marked as stuck.</summary>
    public ProcessMove? OnLimit { get; init; }

    /// <summary>What it waits for, and where each thing takes it.</summary>
    public IReadOnlyList<ProcessMove> Moves { get; init; } = [];
}

/// <summary>A way out of a step: an operation of the entity, an event of another service, or the event that does the operation.</summary>
public sealed record ProcessMove
{
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";

    /// <summary>The operation of the entity (Confirm): whoever does it (the API, a handler of yours, the event), the process moves.</summary>
    public string? Operation { get; init; }

    /// <summary>The event that does it ("Payments.PaymentCaptured"): Stratum writes its handler. Null: nobody does it for you.</summary>
    public string? When { get; init; }

    /// <summary>The data of the event with the id of the entity (BookingId).</summary>
    public string? By { get; init; }

    /// <summary>The parameters of the operation, as in the handlers' form: "event:Reason", "value:3", "text:Pago fallido: {Reason}".</summary>
    public IReadOnlyDictionary<string, string>? With { get; init; }

    /// <summary>Another step, <see cref="Completed"/> or <see cref="Cancelled"/>.</summary>
    public required string Goes { get; init; }
}
