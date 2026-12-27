using System.Collections.Concurrent;
using System.Text;
using Stratum.Core;
using Stratum.Core.Generation;

using static Stratum.Studio.Localization.I18n;

namespace Stratum.Studio.State;

/// <summary>What building the services of a change says (0.98.1), while it runs and after.</summary>
public sealed class ChangeBuildState
{
    public required IReadOnlyList<BuildTarget> Targets { get; init; }

    public required bool Tests { get; init; }

    public required DateTime StartedUtc { get; init; }

    public IReadOnlyList<ServiceBuild> Builds { get; internal set; } = [];

    /// <summary>The service being built now.</summary>
    public string? Building { get; internal set; }

    public bool Running { get; internal set; } = true;

    /// <summary>It was stopped before the end: nothing is known about the rest.</summary>
    public bool Stopped { get; internal set; }

    public bool Ok => !Running && !Stopped && Builds.All(b => b.Outcome == BuildOutcome.Ok);
}

/// <summary>
/// Builds what a change touches, and who listens to its events, in the background after applying it. One service after
/// another; closing the Studio stops it, like everything it started.
/// </summary>
public sealed class ChangeBuilds(ProcessRunner runner)
{
    private const string Setting = "build-after-apply";

    private readonly ConcurrentDictionary<string, ChangeBuildState> states = new(StringComparer.Ordinal);

    public event Action? Changed;

    /// <summary>Whether applying a change builds it (it does, unless the user says otherwise; the tests of the Studio say so with a variable).</summary>
    public static bool AfterApply
    {
        get => Environment.GetEnvironmentVariable("STRATUM_BUILD_AFTER_APPLY") != "no" && StudioSettings.Get(Setting) != "no";
        set => StudioSettings.Set(Setting, value ? "yes" : "no");
    }

    public ChangeBuildState? Get(SpecChange change) => states.GetValueOrDefault(Key(change));

    public void Forget(SpecChange change) => states.TryRemove(Key(change), out _);

    public void Start(SpecChange change, bool tests)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Get(change) is { Running: true })
        {
            return;
        }

        var state = new ChangeBuildState { Targets = ChangeBuild.Targets(change), Tests = tests, StartedUtc = DateTime.UtcNow };
        states[Key(change)] = state;
        _ = Task.Run(() => RunAsync(change, state));
    }

    public void Stop(SpecChange change)
    {
        if (Get(change) is { Running: true } state)
        {
            state.Stopped = true;
            foreach (var target in state.Targets)
            {
                runner.Stop(Job(change, target));
            }
        }
    }

    private async Task RunAsync(SpecChange change, ChangeBuildState state)
    {
        try
        {
            foreach (var target in state.Targets)
            {
                if (state.Stopped)
                {
                    break;
                }

                state.Building = target.Directory;
                Changed?.Invoke();
                var output = new StringBuilder();
                var reports = state.Tests ? TestReports.NewFolder() : null;
                var job = runner.Start(Job(change, target), L($"Comprobar {target.Service} · {change.Id}", $"Check {target.Service} · {change.Id}"), Path.Combine(change.Root, target.Directory),
                    "dotnet", ChangeBuild.Arguments(state.Tests, reports), environment: ChangeBuild.Environment, onLine: line =>
                    {
                        lock (output)
                        {
                            output.Append(line).Append('\n');
                        }
                    });
                await job.Completion.ConfigureAwait(false);
                var failed = reports is null ? null : TestReports.Collect(reports);
                if (state.Stopped || job.Status == JobStatus.Stopped)
                {
                    state.Stopped = true;
                    break;
                }

                string text;
                lock (output)
                {
                    text = output.Length > 0 ? output.ToString() : string.Join('\n', job.Output);
                }

                state.Builds = [.. state.Builds, ChangeBuild.Read(change, target, job.ExitCode ?? -1, text, failed)];
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or StratumException)
        {
            state.Builds = [.. state.Builds, new ServiceBuild(state.Targets.First(t => t.Directory == state.Building), BuildOutcome.Failed, [], [], ex.Message)];
        }
        finally
        {
            state.Building = null;
            state.Running = false;
            Changed?.Invoke();
        }
    }

    private static string Job(SpecChange change, BuildTarget target) => $"change-build:{Path.GetFullPath(Path.Combine(change.Root, target.Directory))}";

    private static string Key(SpecChange change) => $"{Path.GetFullPath(change.Root)}|{change.Id}";
}
