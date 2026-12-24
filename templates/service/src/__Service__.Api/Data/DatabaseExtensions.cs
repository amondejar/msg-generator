using Microsoft.EntityFrameworkCore;

namespace {{Service}}.Api.Data;

public static class DatabaseExtensions
{
    public const string ConnectionStringName = "Database";

    /// <summary>
    /// Registers the DbContext and a "database" health check. The check has no "live" tag,
    /// so a database outage makes the service not ready (out of the load balancer) instead of restarting it.
    /// </summary>
    public static WebApplicationBuilder AddDatabase(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var connectionString = builder.Configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // Fail at startup, not at the first query. In production set ConnectionStrings__Database.
            throw new InvalidOperationException(
                $"Missing connection string 'ConnectionStrings:{ConnectionStringName}'.");
        }

        builder.Services.AddDbContext<{{Service}}DbContext>(options =>
            // @stratum:if postgres
            options.UseNpgsql(connectionString));
            // @stratum:else
            // @stratum:if mongodb
            options.UseMongoDB(connectionString)   // with the database in it: mongodb://server/orders
                .AddInterceptors(MongoSaveErrors.Instance));
            // @stratum:else
            options.UseSqlServer(connectionString));
            // @stratum:end
            // @stratum:end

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
