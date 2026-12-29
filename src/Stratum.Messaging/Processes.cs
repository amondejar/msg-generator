using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stratum.Messaging;

/// <summary>Values of <see cref="ProcessInstance.Status"/>.</summary>
public static class ProcessStatus
{
    /// <summary>Waiting for something, maybe with a time limit.</summary>
    public const string Running = "running";

    public const string Completed = "completed";

    public const string Cancelled = "cancelled";

    /// <summary>It stopped making sense: its entity was deleted, or somebody had already settled it.</summary>
    public const string Ended = "ended";

    /// <summary>The time ran out and nothing says what to do, or doing it failed several times: somebody has to look.</summary>
    public const string Stuck = "stuck";

    public static IReadOnlyList<string> All { get; } = [Running, Completed, Cancelled, Ended, Stuck];
}

/// <summary>
/// One run of a process ("this booking is waiting for its payment"): a row of msg_processes, saved in the same transaction as the
/// entity it's about. Dates are UTC DateTime, as the other tables of messaging.
/// </summary>
public sealed class ProcessInstance
{
    private const int MostEntries = 60;

    public Guid Id { get; set; }

    /// <summary>The name of the process ("BookingPayment").</summary>
    public required string Process { get; set; }

    /// <summary>The entity it's about.</summary>
    public Guid EntityId { get; set; }

    public required string Step { get; set; }

    /// <summary>See <see cref="ProcessStatus"/>.</summary>
    public required string Status { get; set; }

    public DateTime StartedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>When its time runs out; null, it waits for as long as it takes.</summary>
    public DateTime? DueAt { get; set; }

    public DateTime? FinishedAt { get; set; }

    /// <summary>Failed attempts to do what comes when the time runs out.</summary>
    public int Attempts { get; set; }

    public string? LastError { get; set; }

    /// <summary>What has happened, a line each: date | step | what | where it went.</summary>
    public string History { get; set; } = string.Empty;

    /// <summary>Changes with every change: two instances of the service can't move the same process at once.</summary>
    public int Version { get; set; }

    /// <summary>The operation that has just moved it here: seeing its domain event afterwards doesn't move it again.</summary>
    internal string? MovedBy { get; private set; }

    /// <summary>Still open: also a stuck one, that what it was waiting for can set going again.</summary>
    public bool IsOpen => Status is ProcessStatus.Running or ProcessStatus.Stuck;

    internal static ProcessInstance Start(ProcessDefinition definition, Guid entityId, TimeSpan? limit, DateTime now)
    {
        var process = new ProcessInstance { Id = Guid.CreateVersion7(), Process = definition.Name, EntityId = entityId, Step = definition.Steps[0].Name, Status = ProcessStatus.Running };
        process.Restart(definition, limit, now);
        return process;
    }

    internal void Restart(ProcessDefinition definition, TimeSpan? limit, DateTime now)
    {
        (Step, Status, StartedAt, FinishedAt) = (definition.Steps[0].Name, ProcessStatus.Running, now, null);
        Wait(limit, now);
        Note("start", Step, now);
    }

    /// <summary>To another step, or to its end ("completed", "cancelled").</summary>
    internal void Move(string because, string goes, string? operation, TimeSpan? limit, DateTime now)
    {
        Note(because, goes, now);
        MovedBy = operation;
        if (goes is ProcessStatus.Completed or ProcessStatus.Cancelled)
        {
            Finish(goes, now);
            return;
        }

        (Step, Status) = (goes, ProcessStatus.Running);
        Wait(limit, now);
    }

    internal void End(string because, DateTime now)
    {
        Note(because, ProcessStatus.Ended, now);
        Finish(ProcessStatus.Ended, now);
    }

    internal void GetStuck(string because, string? error, DateTime now)
    {
        Note(because, ProcessStatus.Stuck, now);
        (Status, DueAt, LastError) = (ProcessStatus.Stuck, null, error);
    }

    /// <summary>The time ran out and doing what comes next failed: again later, and after several times, stuck.</summary>
    internal void Failed(string error, DateTime now)
    {
        Attempts++;
        LastError = error.Length > 2000 ? error[..2000] : error;
        TimeSpan[] waits = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];
        if (Attempts > waits.Length)
        {
            GetStuck("failed", LastError, now);
            return;
        }

        DueAt = now + waits[Attempts - 1];
        (UpdatedAt, Version) = (now, Version + 1);
    }

    /// <summary>Somebody asks to try again what comes when the time runs out.</summary>
    internal void Retry(DateTime now)
    {
        Note("retry", Step, now);
        (Status, DueAt, Attempts) = (ProcessStatus.Running, now, 0);
    }

    internal void Note(string what, string goes, DateTime now)
    {
        var lines = History.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(MostEntries - 1);
        var line = string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-ddTHH:mm:ssZ}|{Step}|{what.Replace('|', '/').ReplaceLineEndings(" ")}|{goes}");
        History = string.Join('\n', lines.Append(line));
        (UpdatedAt, Version) = (now, Version + 1);
    }

    private void Wait(TimeSpan? limit, DateTime now) => (DueAt, Attempts, LastError) = (limit is { } l ? now + l : null, 0, null);

    private void Finish(string status, DateTime now) => (Status, DueAt, FinishedAt, LastError) = (status, null, now, null);
}

/// <param name="Limit">How long it waits here; null, as long as it takes. Configurable: Processes:{Process}:{Step}.</param>
public sealed record ProcessStep(string Name, TimeSpan? Limit);

/// <summary>What a domain event says to a process.</summary>
/// <param name="Operation">The operation that was done; null, the entity is new or gone.</param>
public sealed record ProcessSignal(Guid EntityId, string? Operation, bool Starts = false, bool Gone = false);

/// <summary>How the operation of a step went.</summary>
public enum ProcessOutcome
{
    /// <summary>The operation was done.</summary>
    Done,

    /// <summary>The entity isn't in a state for it any more, or doesn't exist: there was nothing left to do.</summary>
    NotNeeded,

    /// <summary>The process doesn't say what to do: somebody has to look.</summary>
    NothingToDo,
}

/// <summary>
/// A process that takes several steps and several services ("book, pay, confirm; without a payment in 15 minutes, cancel").
/// Generated by Stratum from stratum.json. It belongs to an entity: it starts when the entity is created (or by one of its
/// operations), and each operation moves it to the next step or to its end, whoever does it: an event, a person or the clock.
/// </summary>
public abstract class ProcessDefinition
{
    public abstract string Name { get; }

    /// <summary>The entity it's about ("Booking").</summary>
    public abstract string Entity { get; }

    public abstract IReadOnlyList<ProcessStep> Steps { get; }

    /// <summary>What a domain event of the entity says to this process; null, nothing.</summary>
    public abstract ProcessSignal? SignalOf(object domainEvent);

    /// <summary>Where an operation leads from a step: another step, "completed", "cancelled" or "ended"; null, nowhere.</summary>
    public abstract string? GoesTo(string step, string operation);

    /// <summary>The operation for when the time of a step runs out; null, none.</summary>
    public abstract string? OnLimit(string step);

    /// <summary>Does it, on the entity (without saving).</summary>
    public abstract Task<ProcessOutcome> RunLimitAsync(IServiceProvider services, string step, Guid entityId, CancellationToken cancellationToken);
}

/// <summary>Entities that were already there when the process was added, and never started it (generated, one per process).</summary>
public interface IProcessBacklog
{
    string Process { get; }

    Task<IReadOnlyList<Guid>> WithoutProcessAsync(int max, CancellationToken cancellationToken);
}

/// <summary>Where the processes are kept (scoped: the DbContext of the service).</summary>
public interface IProcessStore
{
    /// <summary>The one of an entity, to change it; also if it was added in this same unit of work.</summary>
    Task<ProcessInstance?> FindAsync(string process, Guid entityId, CancellationToken cancellationToken);

    Task<ProcessInstance?> GetAsync(Guid id, CancellationToken cancellationToken);

    void Add(ProcessInstance process);

    Task<IReadOnlyList<Guid>> DueAsync(DateTime utcNow, int max, CancellationToken cancellationToken);

    Task<IReadOnlyList<ProcessInstance>> ListAsync(string? status, int max, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, int>> CountAsync(CancellationToken cancellationToken);

    /// <returns>False when another instance of the service changed the same thing first.</returns>
    Task<bool> SaveAsync(CancellationToken cancellationToken);
}

/// <summary>What an event of another service does in a step of a process (generated).</summary>
/// <param name="Goes">Another step, "completed" or "cancelled".</param>
/// <param name="Operation">The operation it does; null, it only moves the process.</param>
/// <param name="Run">Does it, without saving; null when there's no operation.</param>
public sealed record ProcessEventMove(string Step, string Goes, string? Operation = null, Func<Task<ProcessOutcome>>? Run = null);

/// <summary>
/// For the generated handlers of the events a process waits for (scoped): does the operation and moves the process, in the same
/// transaction as the inbox. The event may come late (the process is over) or early (it's still in a step before).
/// </summary>
public sealed class ProcessEvents(IEnumerable<ProcessDefinition> definitions, IServiceProvider services, ProcessLimits limits, TimeProvider time)
{
    /// <exception cref="ProcessNotThereYetException">It's still in a step before: the event is tried again in a while.</exception>
    public async Task ArrivedAsync(string process, Guid entityId, string integrationEvent, IReadOnlyList<ProcessEventMove> moves, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(moves);
        var definition = definitions.First(d => d.Name == process);
        var instance = await services.GetRequiredService<IProcessStore>().FindAsync(process, entityId, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow().UtcDateTime;
        if (instance is null)
        {
            // Older than the process (or not here): what the event asks for is done all the same, when its state allows it.
            if (moves is [{ Run: { } only }, ..])
            {
                await only().ConfigureAwait(false);
            }

            return;
        }

        if (!instance.IsOpen || moves.FirstOrDefault(m => m.Step == instance.Step) is not { } move)
        {
            var steps = definition.Steps.Select(s => s.Name).ToList();
            if (instance.IsOpen && moves.All(m => steps.IndexOf(m.Step) > steps.IndexOf(instance.Step)))
            {
                throw new ProcessNotThereYetException($"{integrationEvent} is for {moves[0].Step} of {process}, and {entityId} is still in {instance.Step}.");
            }

            instance.Note($"late:{integrationEvent}", instance.IsOpen ? instance.Step : instance.Status, now);
            return;
        }

        if (move.Run is { } run && await run().ConfigureAwait(false) != ProcessOutcome.Done)
        {
            instance.End($"notNeeded:{integrationEvent}", now);
        }
        else
        {
            instance.Move($"event:{integrationEvent}", move.Goes, move.Operation, limits.Of(definition, move.Goes), now);
        }

        MessagingTelemetry.Process(process, instance.Status);
    }
}

/// <summary>What the domain events of an entity do to its processes.</summary>
internal static class ProcessSignals
{
    public static async Task TellAsync(IProcessStore store, ProcessDefinition definition, ProcessSignal signal, ProcessLimits limits, DateTime now, CancellationToken cancellationToken)
    {
        var first = limits.Of(definition, definition.Steps[0].Name);
        if (signal is { Starts: true, Operation: null })
        {
            store.Add(ProcessInstance.Start(definition, signal.EntityId, first, now));   // a new entity: it can't have one yet
            return;
        }

        var process = await store.FindAsync(definition.Name, signal.EntityId, cancellationToken).ConfigureAwait(false);
        if (signal.Gone)
        {
            if (process is { IsOpen: true })
            {
                process.End("deleted", now);
            }
        }
        else if (signal.Starts && process is null)
        {
            store.Add(ProcessInstance.Start(definition, signal.EntityId, first, now));
        }
        else if (signal.Starts && !process!.IsOpen)
        {
            process.Restart(definition, first, now);
        }
        else if (signal.Operation is { } operation && process is { IsOpen: true } && process.MovedBy != operation && definition.GoesTo(process.Step, operation) is { } goes)
        {
            if (goes == ProcessStatus.Ended)
            {
                process.End($"operation:{operation}", now);
            }
            else
            {
                process.Move($"operation:{operation}", goes, operation, limits.Of(definition, goes), now);
            }

            MessagingTelemetry.Process(definition.Name, process.Status);
        }
    }
}

/// <summary>An event arrived before the process was waiting for it: the inbox tries it again later.</summary>
public sealed class ProcessNotThereYetException(string message) : Exception(message);

/// <summary>
/// The time limits: the ones of stratum.json, or the ones of the configuration (Processes:BookingPayment:Payment = 20m).
/// </summary>
public sealed partial class ProcessLimits(IConfiguration configuration)
{
    public const string SectionName = "Processes";

    public TimeSpan? Of(ProcessDefinition definition, string step)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Steps.FirstOrDefault(s => s.Name == step) is not { } found)
        {
            return null;   // the end
        }

        return Parse(configuration[$"{SectionName}:{definition.Name}:{step}"]) ?? found.Limit;
    }

    public bool IncludesExisting(string process) => bool.TryParse(configuration[$"{SectionName}:{process}:IncludeExisting"], out var yes) && yes;

    /// <summary>"15m", "2h", "1d", "1h30m", or a TimeSpan ("00:15:00").</summary>
    internal static TimeSpan? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = Interval().Match(text.Trim());
        if (match is { Success: true, Length: > 0 })
        {
            int Part(string group) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
            return new TimeSpan(Part("d"), Part("h"), Part("m"), Part("s"));
        }

        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) ? span
            : throw new InvalidOperationException($"Processes: '{text}' isn't a time limit. Use 30s, 15m, 2h, 1d or 1h30m.");
    }

    [GeneratedRegex(@"^(?:(?<d>\d+)d)?(?:(?<h>\d+)h)?(?:(?<m>\d+)m)?(?:(?<s>\d+)s)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Interval();
}

/// <summary>
/// Looks for the processes whose time has run out and does what they say (every <see cref="MessagingOptions.ProcessPollInterval"/>).
/// With several instances of the service, only one does each: the others lose when saving and leave it.
/// </summary>
public sealed partial class ProcessClock(
    IServiceScopeFactory scopes,
    IEnumerable<ProcessDefinition> definitions,
    ProcessLimits limits,
    IOptions<MessagingOptions> options,
    TimeProvider time,
    IHostApplicationLifetime application,
    ILogger<ProcessClock> logger) : BackgroundService
{
    private const int Batch = 100;

    private readonly ProcessDefinition[] _definitions = [.. definitions];

    /// <summary>One round. Public so tests can say what time it is, instead of waiting.</summary>
    /// <returns>How many moved.</returns>
    public async Task<int> RunDueAsync(DateTimeOffset? now = null, CancellationToken cancellationToken = default)
    {
        var utcNow = (now ?? time.GetUtcNow()).UtcDateTime;
        IReadOnlyList<Guid> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<IProcessStore>().DueAsync(utcNow, Batch, cancellationToken).ConfigureAwait(false);
        }

        var moved = 0;
        foreach (var id in due)
        {
            try
            {
                moved += await RunAsync(id, utcNow, cancellationToken).ConfigureAwait(false) ? 1 : 0;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                await FailedAsync(id, ex, utcNow, cancellationToken).ConfigureAwait(false);
            }
        }

        return moved;
    }

    private async Task<bool> RunAsync(Guid id, DateTime utcNow, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IProcessStore>();
        var process = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (process is not { Status: ProcessStatus.Running, DueAt: { } dueAt } || dueAt > utcNow || _definitions.FirstOrDefault(d => d.Name == process.Process) is not { } definition)
        {
            return false;
        }

        var step = process.Step;
        var outcome = await definition.RunLimitAsync(scope.ServiceProvider, step, process.EntityId, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case ProcessOutcome.Done:
                var operation = definition.OnLimit(step)!;
                var goes = definition.GoesTo(step, operation) ?? ProcessStatus.Cancelled;
                process.Move("limit", goes, operation, limits.Of(definition, goes), utcNow);
                break;
            case ProcessOutcome.NotNeeded:
                process.End("notNeeded", utcNow);
                break;
            default:
                process.GetStuck("limit", null, utcNow);
                break;
        }

        if (!await store.SaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;   // another instance, or what it was waiting for, got there first
        }

        LogLimit(logger, process.Process, process.EntityId, step, process.Status == ProcessStatus.Running ? process.Step : process.Status);
        MessagingTelemetry.Process(process.Process, process.Status);
        return true;
    }

    private async Task FailedAsync(Guid id, Exception exception, DateTime utcNow, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IProcessStore>();
        if (await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { Status: ProcessStatus.Running } process)
        {
            return;
        }

        process.Failed($"{exception.GetType().Name}: {exception.Message}", utcNow);
        if (await store.SaveAsync(cancellationToken).ConfigureAwait(false))
        {
            LogFailed(logger, exception, process.Process, process.EntityId, process.Step, process.Attempts);
            if (process.Status == ProcessStatus.Stuck)
            {
                MessagingTelemetry.Process(process.Process, process.Status);
            }
        }
    }

    /// <summary>Starts the process of the entities that were there before it, for the ones configured so. Their time counts from now.</summary>
    public async Task<int> StartExistingAsync(CancellationToken cancellationToken = default)
    {
        var started = 0;
        foreach (var definition in _definitions.Where(d => limits.IncludesExisting(d.Name)))
        {
            while (true)
            {
                await using var scope = scopes.CreateAsyncScope();
                if (scope.ServiceProvider.GetServices<IProcessBacklog>().FirstOrDefault(b => b.Process == definition.Name) is not { } backlog)
                {
                    LogNoBacklog(logger, definition.Name);
                    break;
                }

                var ids = await backlog.WithoutProcessAsync(Batch, cancellationToken).ConfigureAwait(false);
                var store = scope.ServiceProvider.GetRequiredService<IProcessStore>();
                foreach (var id in ids)
                {
                    store.Add(ProcessInstance.Start(definition, id, limits.Of(definition, definition.Steps[0].Name), time.GetUtcNow().UtcDateTime));
                }

                if (ids.Count == 0 || !await store.SaveAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                started += ids.Count;
                LogExisting(logger, definition.Name, ids.Count);
            }
        }

        return started;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ProcessClockEnabled || _definitions.Length == 0)
        {
            return;
        }

        // Once everything has started: the database is migrated by then.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = application.ApplicationStarted.Register(() => started.TrySetResult()).ConfigureAwait(false);
        try
        {
            await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var existing = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!existing)
                {
                    await StartExistingAsync(stoppingToken).ConfigureAwait(false);
                    existing = true;
                }

                while (await RunDueAsync(null, stoppingToken).ConfigureAwait(false) == Batch)
                {
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogRoundFailed(logger, ex);   // e.g. the database isn't ready, or msg_processes has no migration yet
            }

            try
            {
                await Task.Delay(options.Value.ProcessPollInterval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Process} {EntityId}: the time of {Step} ran out, it goes to {Goes}")]
    private static partial void LogLimit(ILogger logger, string process, Guid entityId, string step, string goes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Process} {EntityId}: the time of {Step} ran out and what comes next failed (attempt {Attempts})")]
    private static partial void LogFailed(ILogger logger, Exception exception, string process, Guid entityId, string step, int attempts);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Process}: started for {Count} that were there before it")]
    private static partial void LogExisting(ILogger logger, string process, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Processes:{Process}:IncludeExisting is on, but this process can't tell which ones were waiting (its entity needs a lifecycle, and a relational database)")]
    private static partial void LogNoBacklog(ILogger logger, string process);

    [LoggerMessage(Level = LogLevel.Error, Message = "The processes couldn't be checked; trying again in the next round (is the migration of msg_processes applied?)")]
    private static partial void LogRoundFailed(ILogger logger, Exception exception);
}

/// <summary>What the processes of a service are doing: the data behind Stratum Studio's page.</summary>
public sealed record ProcessesSnapshot(string Service, DateTime GeneratedAt, IReadOnlyList<ProcessShape> Processes, IReadOnlyDictionary<string, int> Counts, IReadOnlyList<ProcessInstance> Instances, string? Problem);

public sealed record ProcessShape(string Name, string Entity, IReadOnlyList<ProcessStepShape> Steps);

public sealed record ProcessStepShape(string Name, double? LimitSeconds, string? OnLimit);

/// <summary>Reads the processes and tries a stuck one again (singleton).</summary>
public sealed class ProcessDiagnostics(IServiceScopeFactory scopes, IEnumerable<ProcessDefinition> definitions, ProcessLimits limits, IOptions<MessagingOptions> options, TimeProvider time)
{
    public async Task<ProcessesSnapshot> SnapshotAsync(string? status, int max, CancellationToken cancellationToken)
    {
        var shapes = definitions.Select(d => new ProcessShape(d.Name, d.Entity, [.. d.Steps.Select(s => new ProcessStepShape(s.Name, limits.Of(d, s.Name)?.TotalSeconds, d.OnLimit(s.Name)))])).ToList();
        var now = time.GetUtcNow().UtcDateTime;
        await using var scope = scopes.CreateAsyncScope();
        if (shapes.Count == 0 || scope.ServiceProvider.GetService<IProcessStore>() is not { } store)
        {
            return new ProcessesSnapshot(options.Value.ServiceName, now, shapes, new Dictionary<string, int>(), [], null);
        }

        try
        {
            var instances = await store.ListAsync(status, max, cancellationToken).ConfigureAwait(false);
            foreach (var instance in instances)
            {
                (instance.StartedAt, instance.UpdatedAt, instance.DueAt, instance.FinishedAt) = (Utc(instance.StartedAt)!.Value, Utc(instance.UpdatedAt)!.Value, Utc(instance.DueAt), Utc(instance.FinishedAt));
            }

            return new ProcessesSnapshot(options.Value.ServiceName, now, shapes, await store.CountAsync(cancellationToken).ConfigureAwait(false), instances, null);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProcessesSnapshot(options.Value.ServiceName, now, shapes, new Dictionary<string, int>(), [], $"msg_processes: {ex.GetBaseException().Message}");
        }
    }

    public async Task<ActionOutcome> RetryAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IProcessStore>();
        if (await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { } process)
        {
            return ActionOutcome.Fail($"{options.Value.ServiceName} has no process {id}.");
        }

        if (!process.IsOpen)
        {
            return ActionOutcome.Fail($"{process.Process} {process.EntityId} is finished ({process.Status}).");
        }

        process.Retry(time.GetUtcNow().UtcDateTime);
        return await store.SaveAsync(cancellationToken).ConfigureAwait(false)
            ? ActionOutcome.Done($"{process.Process} {process.EntityId}: its time has run out now; the service does what comes next in a moment.", id.ToString())
            : ActionOutcome.Fail("It has just moved by itself: look at it again.");
    }

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
