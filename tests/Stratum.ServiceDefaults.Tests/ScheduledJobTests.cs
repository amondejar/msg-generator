using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Stratum.ServiceDefaults.Tests;

public sealed class ScheduledJobTests
{
    [Fact]
    public async Task AFailedRunIsLoggedAndTheNextOneRuns()
    {
        using var provider = new ServiceCollection().AddScoped<FlakyJob>().AddSingleton<RunLog>().BuildServiceProvider();
        var runner = Runner<FlakyJob>(provider, new Dictionary<string, string?>());

        await runner.RunOnceAsync(CancellationToken.None);   // throws inside: logged, not rethrown
        await runner.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, provider.GetRequiredService<RunLog>().Runs);
    }

    [Fact]
    public async Task EachRunHasItsOwnScope()
    {
        using var provider = new ServiceCollection().AddScoped<ScopedJob>().AddScoped<Scoped>().AddSingleton<RunLog>().BuildServiceProvider();
        var runner = Runner<ScopedJob>(provider, new Dictionary<string, string?>());

        await runner.RunOnceAsync(CancellationToken.None);
        await runner.RunOnceAsync(CancellationToken.None);

        var scopes = provider.GetRequiredService<RunLog>().Scopes;
        Assert.Equal(2, scopes.Count);
        Assert.True(scopes[0] != scopes[1], "each run resolves the job in a new scope");
    }

    [Fact]
    public void ConfigurationChangesTheIntervalAndTurnsTheJobOff()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        var configured = Runner<FlakyJob>(provider, new Dictionary<string, string?> { ["Jobs:Digest:Every"] = "00:00:30", ["Jobs:Digest:Enabled"] = "false" });
        var defaults = Runner<FlakyJob>(provider, new Dictionary<string, string?>());
        var tooShort = Runner<FlakyJob>(provider, new Dictionary<string, string?> { ["Jobs:Digest:Every"] = "00:00:00" });

        Assert.Equal(TimeSpan.FromSeconds(30), configured.Interval);
        Assert.True(!configured.Enabled, "Jobs:Digest:Enabled = false turns it off");
        Assert.Equal(TimeSpan.FromHours(1), defaults.Interval);
        Assert.True(defaults.Enabled, "on by default");
        Assert.Equal(TimeSpan.FromHours(1), tooShort.Interval);
    }

    [Fact]
    public void AddScheduledJobRegistersTheJobAndItsRunner()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<RunLog>();

        services.AddScheduledJob<FlakyJob>("Digest", TimeSpan.FromHours(1));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<ScheduledJobRunner<FlakyJob>>(Assert.Single(provider.GetServices<IHostedService>()));
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetService<FlakyJob>());
    }

    private static ScheduledJobRunner<TJob> Runner<TJob>(ServiceProvider provider, Dictionary<string, string?> settings)
        where TJob : class, IScheduledJob =>
        new("Digest", TimeSpan.FromHours(1), provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), NullLogger.Instance);

    private sealed class RunLog
    {
        public int Runs { get; set; }

        public List<Scoped> Scopes { get; } = [];
    }

    private sealed class Scoped;

    private sealed class FlakyJob(RunLog log) : IScheduledJob
    {
        public Task RunAsync(CancellationToken cancellationToken)
        {
            log.Runs++;
            return log.Runs == 1 ? throw new InvalidOperationException("first run fails") : Task.CompletedTask;
        }
    }

    private sealed class ScopedJob(RunLog log, Scoped scoped) : IScheduledJob
    {
        public Task RunAsync(CancellationToken cancellationToken)
        {
            log.Scopes.Add(scoped);
            return Task.CompletedTask;
        }
    }
}
