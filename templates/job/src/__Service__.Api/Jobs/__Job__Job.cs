using Stratum.ServiceDefaults;

namespace {{Service}}.Api.Jobs;

/// <summary>
/// {{Job}}: runs every {{JobEvery}} ("stratum job" or the Studio change it; at run time, Jobs:{{Job}}:Every and
/// Jobs:{{Job}}:Enabled in appsettings). This file is yours: Stratum created it once and never touches it again.
/// </summary>
/// <remarks>
/// Each run has its own scope: inject what you need (your DbContext, an HttpClient, IEventBus...).
/// If it throws, the error is logged and the next run comes at its time. Runs never overlap.
/// </remarks>
public sealed class {{Job}}Job(ILogger<{{Job}}Job> logger) : IScheduledJob
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        // TODO: what {{Job}} does.
        logger.LogInformation("{{Job}}: nothing to do yet");
        return Task.CompletedTask;
    }
}
