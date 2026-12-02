using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Stratum.ServiceDefaults;

/// <summary>A task run in the background every interval ("stratum job add"). Its code goes in Jobs/&lt;Name&gt;Job.cs.</summary>
public interface IScheduledJob
{
    /// <summary>One run, in its own dependency injection scope. If it throws, it's logged and the next run comes at its time.</summary>
    Task RunAsync(CancellationToken cancellationToken);
}

/// <summary>Scheduled jobs: <see cref="IScheduledJob"/> every interval, never two runs of one job at once.</summary>
public static class ScheduledJobExtensions
{
    /// <summary>Traces of each run ("job &lt;Name&gt;"), next to the rest of the service's in the Aspire dashboard.</summary>
    public const string ActivitySourceName = "Stratum.Jobs";

    /// <summary>
    /// Runs <typeparamref name="TJob"/> every <paramref name="every"/> (the first run, one interval after the start).
    /// At run time, Jobs:&lt;name&gt;:Every ("00:05:00") changes the interval and Jobs:&lt;name&gt;:Enabled = false turns it off.
    /// </summary>
    public static IServiceCollection AddScheduledJob<TJob>(this IServiceCollection services, string name, TimeSpan every)
        where TJob : class, IScheduledJob
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(every, TimeSpan.FromSeconds(1));

        services.AddScoped<TJob>();
        services.AddSingleton<IHostedService>(provider => new ScheduledJobRunner<TJob>(
            name,
            every,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<ILogger<TJob>>()));
        return services;
    }
}

internal sealed partial class ScheduledJobRunner<TJob>(
    string name,
    TimeSpan every,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger logger) : BackgroundService
    where TJob : class, IScheduledJob
{
    private static readonly ActivitySource Source = new(ScheduledJobExtensions.ActivitySourceName);

    /// <summary>The interval in effect: Jobs:&lt;name&gt;:Every when it's set (and at least a second), else the generated one.</summary>
    internal TimeSpan Interval =>
        configuration.GetSection($"Jobs:{name}").GetValue<TimeSpan?>("Every") is { } configured && configured >= TimeSpan.FromSeconds(1)
            ? configured
            : every;

    internal bool Enabled => configuration.GetSection($"Jobs:{name}").GetValue("Enabled", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            LogDisabled(logger, name);
            return;
        }

        var interval = Interval;
        LogScheduled(logger, name, interval);
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
    }

    /// <summary>One run in its own scope; an exception is logged (and marks the trace), never thrown.</summary>
    internal async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        using var activity = Source.StartActivity($"job {name}");
        activity?.SetTag("stratum.job", name);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                await scope.ServiceProvider.GetRequiredService<TJob>().RunAsync(stoppingToken).ConfigureAwait(false);
            }

            LogRan(logger, name, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // one failed run never stops the service: the next one comes at its time
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            LogFailed(logger, ex, name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} is turned off (Jobs:{Job}:Enabled = false)")]
    private static partial void LogDisabled(ILogger logger, string job);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} runs every {Interval}")]
    private static partial void LogScheduled(ILogger logger, string job, TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Job {Job} ran in {Milliseconds} ms")]
    private static partial void LogRan(ILogger logger, string job, long milliseconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, string job);
}
