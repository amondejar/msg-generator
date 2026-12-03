using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Stratum.ServiceDefaults;

public static class StratumCachingExtensions
{
    /// <summary>The connection string of the shared cache (Redis, Valkey or Garnet) that the Aspire AppHost passes.</summary>
    public const string DefaultConnectionName = "cache";

    /// <summary>
    /// <see cref="HybridCache"/> for the service: in memory, and also in Redis / Valkey / Garnet when
    /// <c>ConnectionStrings:cache</c> exists (Aspire sets it), shared by every instance of the service. Its keys start
    /// with <paramref name="serviceName"/>, so services can share one cache server.
    /// <para>
    /// Configuration (section <c>Caching</c>): <c>Enabled</c> (true; false reads always from the database),
    /// <c>Expiration</c> (00:05:00) and <c>LocalExpiration</c> (00:00:30: how long an instance keeps a value in its own
    /// memory; another instance's change reaches it, at the latest, after that).
    /// </para>
    /// </summary>
    public static StratumCachingBuilder AddStratumCaching<TBuilder>(this TBuilder builder, string serviceName, string connectionName = DefaultConnectionName)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        var section = builder.Configuration.GetSection("Caching");
        var expiration = section.GetValue<TimeSpan?>("Expiration") is { } configured && configured > TimeSpan.Zero ? configured : TimeSpan.FromMinutes(5);
        var local = section.GetValue<TimeSpan?>("LocalExpiration") is { } localConfigured && localConfigured > TimeSpan.Zero ? localConfigured : TimeSpan.FromSeconds(30);
        var options = new EntityCacheOptions(serviceName)
        {
            Enabled = section.GetValue("Enabled", true),
            Expiration = expiration,
            LocalExpiration = local < expiration ? local : expiration,
        };

        builder.Services.TryAddSingleton(options);
        builder.Services.TryAddSingleton<EntityCache>();
        builder.Services.AddHybridCache(hybrid => hybrid.DefaultEntryOptions = new HybridCacheEntryOptions
        {
            Expiration = options.Expiration,
            LocalCacheExpiration = options.LocalExpiration,
        });

        // The shared cache (second level): every instance sees what another one cached. Without it, each instance
        // caches in its own memory only. A cache outage doesn't stop the service (reads go to the database).
        if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(connectionName)))
        {
            builder.AddRedisDistributedCache(
                connectionName,
                settings => settings.DisableHealthChecks = true,
                redis => redis.AbortOnConnectFail = false);
        }

        return new StratumCachingBuilder(builder.Services, options);
    }
}

/// <summary>What <see cref="StratumCachingExtensions.AddStratumCaching"/> set up: add the entities whose reads are cached.</summary>
public sealed class StratumCachingBuilder(IServiceCollection services, EntityCacheOptions options)
{
    public IServiceCollection Services { get; } = services;

    public EntityCacheOptions Options { get; } = options;

    /// <summary>
    /// Caches the reads of <paramref name="entities"/> (with <see cref="EntityCache"/>) and forgets them when
    /// <typeparamref name="TContext"/> saves a change to them: added, changed or deleted, also through their item lists
    /// or when deleting a row they point to (on delete: cascade or set null). ExecuteUpdate/ExecuteDelete and SQL of your
    /// own don't go through SaveChanges: call <see cref="EntityCache.InvalidateAsync{TEntity}"/> after them.
    /// </summary>
    /// <param name="addInterceptors">
    /// True when <typeparamref name="TContext"/>'s registration doesn't add the <see cref="IInterceptor"/> services
    /// (Stratum's vertical slice services): the interceptors are added to it here.
    /// </param>
    public StratumCachingBuilder WithEntities<TContext>(bool addInterceptors, params Type[] entities)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(entities);
        foreach (var entity in entities)
        {
            Options.Add(entity);
        }

        if (!Services.Any(d => d.ServiceType == typeof(EntityCacheInvalidations)))
        {
            Services.AddSingleton<EntityCacheInvalidations>();
            Services.AddSingleton<EntityCacheSaveInterceptor>();
            Services.AddSingleton<EntityCacheTransactionInterceptor>();

            // Picked up by DbContexts that add the IInterceptor services (clean + DDD services, the generated tests).
            Services.AddSingleton<IInterceptor>(provider => provider.GetRequiredService<EntityCacheSaveInterceptor>());
            Services.AddSingleton<IInterceptor>(provider => provider.GetRequiredService<EntityCacheTransactionInterceptor>());
        }

        if (addInterceptors)
        {
            Services.ConfigureDbContext<TContext>(
                (provider, context) => context.AddInterceptors(
                    provider.GetRequiredService<EntityCacheSaveInterceptor>(),
                    provider.GetRequiredService<EntityCacheTransactionInterceptor>()),
                ServiceLifetime.Scoped);
        }

        return this;
    }
}
