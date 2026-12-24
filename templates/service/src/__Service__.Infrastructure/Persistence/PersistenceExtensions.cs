using {{Service}}.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace {{Service}}.Infrastructure.Persistence;

public static class PersistenceExtensions
{
    public const string ConnectionStringName = "Database";

    /// <summary>
    /// DbContext (also the <see cref="IUnitOfWork"/>), repositories, the interceptor that publishes
    /// domain events after saving, and a "database" readiness health check.
    /// </summary>
    public static WebApplicationBuilder AddPersistence(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var connectionString = builder.Configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // Fail at startup, not at the first query. In production set ConnectionStrings__Database.
            throw new InvalidOperationException(
                $"Missing connection string 'ConnectionStrings:{ConnectionStringName}'.");
        }

        builder.Services.AddScoped<IInterceptor, DomainEventsInterceptor>();
        builder.Services.AddDbContext<{{Service}}DbContext>((services, options) => options
            // @stratum:if postgres
            .UseNpgsql(connectionString)
            // @stratum:else
            // @stratum:if mongodb
            .UseMongoDB(connectionString)   // with the database in it: mongodb://server/orders
            .AddInterceptors(MongoSaveErrors.Instance)
            // @stratum:else
            .UseSqlServer(connectionString)
            // @stratum:end
            // @stratum:end
            .AddInterceptors(services.GetServices<IInterceptor>()));

        builder.Services.AddScoped<IUnitOfWork>(services => services.GetRequiredService<{{Service}}DbContext>());
        builder.Services.AddRepositories();
        builder.Services.AddHealthChecks().AddDbContextCheck<{{Service}}DbContext>("database");

        // @stratum:if mongodb
        // MongoDB has no migrations: the collections and their indexes (the unique ones too) are checked on every start.
        if (builder.Configuration.GetValue("Database:MigrateOnStartup", true))
        // @stratum:else
        if (builder.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
        // @stratum:end
        {
            builder.Services.AddHostedService<DatabaseMigrator>();
        }

        return builder;
    }
}
