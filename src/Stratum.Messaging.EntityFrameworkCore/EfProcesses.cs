using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Stratum.Ddd;

namespace Stratum.Messaging.EntityFrameworkCore;

/// <summary>The processes in the service's own database (msg_processes): saved with the entity they're about.</summary>
internal sealed class EfProcessStore<TContext>(TContext context) : IProcessStore
    where TContext : DbContext
{
    public async Task<ProcessInstance?> FindAsync(string process, Guid entityId, CancellationToken cancellationToken) =>
        context.Set<ProcessInstance>().Local.FirstOrDefault(p => p.Process == process && p.EntityId == entityId)
        ?? await context.Set<ProcessInstance>().FirstOrDefaultAsync(p => p.Process == process && p.EntityId == entityId, cancellationToken).ConfigureAwait(false);

    public async Task<ProcessInstance?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await context.Set<ProcessInstance>().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);

    public void Add(ProcessInstance process) => context.Set<ProcessInstance>().Add(process);

    public async Task<IReadOnlyList<Guid>> DueAsync(DateTime utcNow, int max, CancellationToken cancellationToken) =>
        [.. (await context.Set<ProcessInstance>().AsNoTracking()
            .Where(p => p.Status == ProcessStatus.Running && p.DueAt != null && p.DueAt <= utcNow)
            .OrderBy(p => p.DueAt)
            .Take(max)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .Select(p => p.Id)];

    public async Task<IReadOnlyList<ProcessInstance>> ListAsync(string? status, int max, CancellationToken cancellationToken)
    {
        var rows = context.Set<ProcessInstance>().AsNoTracking();
        return await (status is null ? rows : rows.Where(p => p.Status == status))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(max)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, int>> CountAsync(CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var status in ProcessStatus.All)
        {
            counts[status] = await context.Set<ProcessInstance>().CountAsync(p => p.Status == status, cancellationToken).ConfigureAwait(false);
        }

        return counts;
    }

    public async Task<bool> SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}

/// <summary>
/// Before saving, tells the processes what has just happened to their entities (their domain events): a new one starts its process
/// and an operation moves it, in the same transaction. That's why it doesn't matter who does it: an event, a person or the clock.
/// </summary>
public sealed class ProcessInterceptor(IEnumerable<ProcessDefinition> definitions, ProcessLimits limits, TimeProvider time) : SaveChangesInterceptor
{
    private readonly ProcessDefinition[] _definitions = [.. definitions];

    // Already told by this DbContext: the events may still be there in a second SaveChanges.
    private readonly HashSet<object> _told = new(ReferenceEqualityComparer.Instance);

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (_definitions.Length > 0 && eventData.Context is { } context)
        {
            var store = new EfProcessStore<DbContext>(context);
            var now = time.GetUtcNow().UtcDateTime;
            var events = context.ChangeTracker.Entries<IHasDomainEvents>().SelectMany(e => e.Entity.DomainEvents).Where(_told.Add).ToList();
            foreach (var domainEvent in events)
            {
                foreach (var definition in _definitions)
                {
                    if (definition.SignalOf(domainEvent) is { } signal)
                    {
                        await ProcessSignals.TellAsync(store, definition, signal, limits, now, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
    }
}
