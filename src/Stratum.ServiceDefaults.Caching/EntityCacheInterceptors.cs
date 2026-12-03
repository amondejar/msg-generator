using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;

namespace Stratum.ServiceDefaults;

/// <summary>
/// The cached reads to forget per DbContext: collected before SaveChanges, forgotten after it, and again after the commit
/// when the save was part of a transaction of yours (a read between the save and the commit would cache the old data).
/// </summary>
public sealed partial class EntityCacheInvalidations(HybridCache cache, EntityCacheOptions options, ILogger<EntityCacheInvalidations> logger)
{
    private readonly ConditionalWeakTable<DbContext, HashSet<string>> _pending = new();

    /// <summary>Before saving: the tags of what <paramref name="context"/> is about to add, change or delete.</summary>
    public void Collect(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (options.Entities.Count == 0)
        {
            return;
        }

        context.ChangeTracker.DetectChanges();   // SaveChanges detects them after this interceptor runs
        var tags = _pending.GetOrCreateValue(context);
        lock (tags)
        {
            var expanded = new HashSet<IEntityType>();
            foreach (var entry in context.ChangeTracker.Entries())
            {
                if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                {
                    Collect(entry.Metadata, entry.State == EntityState.Deleted, options, tags, expanded);
                }
            }
        }
    }

    /// <summary>After saving: forgets them (and keeps them for the commit when there is a transaction).</summary>
    public async ValueTask SavedAsync(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await InvalidateAsync(context, keep: context.Database.CurrentTransaction is not null).ConfigureAwait(false);
    }

    /// <summary>The save failed: nothing changed, unless earlier saves of the same transaction did.</summary>
    public void Failed(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Database.CurrentTransaction is null)
        {
            _pending.Remove(context);
        }
    }

    public ValueTask CommittedAsync(DbContext context) => InvalidateAsync(context, keep: false);

    public void RolledBack(DbContext context) => _pending.Remove(context);

    private async ValueTask InvalidateAsync(DbContext context, bool keep)
    {
        if (!_pending.TryGetValue(context, out var tags))
        {
            return;
        }

        string[] toForget;
        lock (tags)
        {
            toForget = [.. tags];
            if (!keep)
            {
                tags.Clear();
            }
        }

        if (!keep)
        {
            _pending.Remove(context);
        }

        foreach (var tag in toForget)
        {
            try
            {
                // Not the request's token: the data is already saved, so its old copies must go anyway.
                await cache.RemoveByTagAsync(tag, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogInvalidationFailed(logger, ex, tag);
            }
        }
    }

    /// <summary>
    /// The tags to forget when <paramref name="type"/> changes: its entity's (an item of a list is part of its entity) and,
    /// when deleted, those of the entities pointing to it, which the database deletes or unlinks with it.
    /// </summary>
    internal static void Collect(IEntityType type, bool deleted, EntityCacheOptions options, ISet<string> tags, ISet<IEntityType> expanded)
    {
        var root = type;
        while (root.FindOwnership() is { } ownership)
        {
            root = ownership.PrincipalEntityType;
        }

        if (options.Caches(root.Name))
        {
            tags.Add(options.Tag(root.Name));
        }

        if (deleted && expanded.Add(root))
        {
            foreach (var foreignKey in root.GetReferencingForeignKeys())
            {
                if (!foreignKey.IsOwnership)
                {
                    Collect(foreignKey.DeclaringEntityType, deleted: true, options, tags, expanded);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cached reads with tag {Tag} couldn't be forgotten: they may be served until they expire.")]
    private static partial void LogInvalidationFailed(ILogger logger, Exception exception, string tag);
}

/// <summary>Forgets the cached reads of what SaveChanges saved (see <see cref="EntityCacheInvalidations"/>).</summary>
public sealed class EntityCacheSaveInterceptor(EntityCacheInvalidations invalidations) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            invalidations.Collect(context);
        }

        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            invalidations.Collect(context);
        }

        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            invalidations.SavedAsync(context).AsTask().GetAwaiter().GetResult();
        }

        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            await invalidations.SavedAsync(context).ConfigureAwait(false);
        }

        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            invalidations.Failed(context);
        }
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }
}

/// <summary>Forgets the cached reads again when a transaction with saves in it commits (or drops them on rollback).</summary>
public sealed class EntityCacheTransactionInterceptor(EntityCacheInvalidations invalidations) : DbTransactionInterceptor
{
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            invalidations.CommittedAsync(context).AsTask().GetAwaiter().GetResult();
        }
    }

    public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            await invalidations.CommittedAsync(context).ConfigureAwait(false);
        }
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            invalidations.RolledBack(context);
        }
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }
}
