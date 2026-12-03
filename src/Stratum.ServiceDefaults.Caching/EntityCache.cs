using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Hybrid;

namespace Stratum.ServiceDefaults;

/// <summary>How the service caches: its keys' prefix, the entities whose reads are cached and the expirations.</summary>
public sealed class EntityCacheOptions(string serviceName)
{
    private readonly HashSet<string> _entities = new(StringComparer.Ordinal);

    /// <summary>The start of every key and tag of this service ("orders"): services can share one cache server.</summary>
    public string Prefix { get; } = serviceName;

    /// <summary>False (Caching:Enabled): every read goes to the database.</summary>
    public bool Enabled { get; init; } = true;

    public TimeSpan Expiration { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan LocalExpiration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The full names of the entities whose reads are cached.</summary>
    public IReadOnlyCollection<string> Entities => _entities;

    public void Add(Type entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _entities.Add(Name(entity));
    }

    public bool Caches(Type entity) => entity is not null && _entities.Contains(Name(entity));

    public bool Caches(string entityName) => _entities.Contains(entityName);

    /// <summary>The tag of every cached read of an entity: forgetting it forgets them all.</summary>
    public string Tag(string entityName) => $"{Prefix}:{entityName}";

    internal static string Name(Type entity) => entity.FullName ?? entity.Name;
}

/// <summary>
/// Cached reads of the service's entities. Every read of an entity carries its tag; when EF Core saves a change to it
/// (see <see cref="StratumCachingBuilder.WithEntities{TContext}"/>) the tag is invalidated and the next read goes to
/// the database. Your endpoints can use it too:
/// <code>
/// var top = await cache.GetOrCreateAsync&lt;Product, IReadOnlyList&lt;ProductResponse&gt;&gt;("top", async ct =&gt; ..., cancellationToken);
/// </code>
/// </summary>
public sealed class EntityCache(HybridCache cache, EntityCacheOptions options)
{
    /// <summary>The cache under it, for your own entries (with keys of your own: they aren't invalidated by Stratum).</summary>
    public HybridCache Cache => cache;

    /// <summary>
    /// The value cached under <paramref name="key"/> for <typeparamref name="TEntity"/>, or what
    /// <paramref name="factory"/> reads (then cached). Without the cache (Caching:Enabled false, or an entity that isn't
    /// cached) it always calls <paramref name="factory"/>.
    /// </summary>
    public async ValueTask<T> GetOrCreateAsync<TEntity, T>(string key, Func<CancellationToken, ValueTask<T>> factory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);
        if (!options.Enabled || !options.Caches(typeof(TEntity)))
        {
            return await factory(cancellationToken).ConfigureAwait(false);
        }

        var name = EntityCacheOptions.Name(typeof(TEntity));
        return await cache.GetOrCreateAsync(
            $"{options.Prefix}:{typeof(TEntity).Name}:{key}",
            factory,
            tags: [options.Tag(name)],
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets every cached read of <typeparamref name="TEntity"/> (after ExecuteUpdate or SQL of your own).</summary>
    public ValueTask InvalidateAsync<TEntity>(CancellationToken cancellationToken = default) =>
        cache.RemoveByTagAsync(options.Tag(EntityCacheOptions.Name(typeof(TEntity))), cancellationToken);

    /// <summary>
    /// After deleting <typeparamref name="TEntity"/> rows without SaveChanges (ExecuteDelete): forgets its reads and those of
    /// the entities that point to it (the database deleted them or emptied their reference).
    /// </summary>
    public async ValueTask InvalidateDeletedAsync<TEntity>(DbContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Model.FindEntityType(typeof(TEntity)) is not { } entityType)
        {
            await InvalidateAsync<TEntity>(cancellationToken).ConfigureAwait(false);
            return;
        }

        var tags = new HashSet<string>(StringComparer.Ordinal);
        EntityCacheInvalidations.Collect(entityType, deleted: true, options, tags, new HashSet<IEntityType>());
        foreach (var tag in tags)
        {
            await cache.RemoveByTagAsync(tag, cancellationToken).ConfigureAwait(false);
        }
    }
}
