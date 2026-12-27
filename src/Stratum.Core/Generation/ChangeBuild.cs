using System.Text.RegularExpressions;
using Stratum.Core.GitHub;

namespace Stratum.Core.Generation;

/// <summary>A service a change can break: one it touches, or one that listens to its events.</summary>
/// <param name="Directory">Relative to the system.</param>
/// <param name="ListensTo">The service whose events it listens to, if that's why it's here.</param>
public sealed record BuildTarget(string Service, string Directory, string? ListensTo);

/// <summary>An error of the compiler.</summary>
/// <param name="File">Relative to the system.</param>
/// <param name="Text">In words, when Stratum knows what happened; otherwise, what the compiler says.</param>
/// <param name="Fix">The edit Stratum offers, if there is one.</param>
public sealed record BuildProblem(string File, int Line, int Column, string Code, string Text, string English, CallFix? Fix = null)
{
    public bool IsTest => File.Contains("/tests/", StringComparison.Ordinal);
}

public enum BuildOutcome
{
    Ok,
    Errors,
    TestsFailed,

    /// <summary>Its files are in use: the system is running.</summary>
    Locked,

    /// <summary>Its packages were restored with another version of .NET.</summary>
    MixedSdk,

    /// <summary>It didn't get to compile (no network, no SDK…).</summary>
    Failed,
}

/// <summary>What building a service (with its tests) gave.</summary>
/// <param name="Failures">The tests that fail, if they were run.</param>
public sealed record ServiceBuild(BuildTarget Target, BuildOutcome Outcome, IReadOnlyList<BuildProblem> Problems, IReadOnlyList<string> Failures, string Output)
{
    /// <summary>Why each of <see cref="Failures"/> fails, by its name (empty if the tests left no report).</summary>
    public IReadOnlyDictionary<string, string> Reasons { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Whether the system still builds after applying a change (0.98.1): the services it touches and the ones that listen to
/// their events, with their tests. A new field in an event breaks the code of yours that creates it, often in the tests
/// of another service: here it's said at once, in words, with the edit when it's just a null.
/// </summary>
public static partial class ChangeBuild
{
    /// <summary>English, so its output can be read whatever the language of the machine is.</summary>
    public static IReadOnlyDictionary<string, string> Environment { get; } = new Dictionary<string, string>
    {
        ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        ["DOTNET_NOLOGO"] = "1",
    };

    /// <param name="reports">Where the tests leave their reports (<see cref="TestReports"/>).</param>
    public static IReadOnlyList<string> Arguments(bool tests, string? reports = null) => tests
        ? ["test", "--nologo", "--logger", "console;verbosity=normal", .. reports is null ? [] : TestReports.Arguments(reports), "-nodeReuse:false"]
        : ["build", "--nologo", "-clp:NoSummary", "-nodeReuse:false"];

    /// <summary>What has to be built: what the change touches first, then who listens to it.</summary>
    public static IReadOnlyList<BuildTarget> Targets(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var system = SpecChanges.Services(change.Root);
        var touched = change.Services.Concat(change.Model.Select(g => g.Service).OfType<string>())
            .Select(s => SpecChanges.ResolveService(system, s)).OfType<AspireService>()
            .DistinctBy(s => s.RelativeDirectory).ToList();
        var names = touched.Select(s => s.Definition.Service.Name).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. touched.Select(s => new BuildTarget(s.Definition.Service.Name, Folder(s), null)),
            .. system.Where(s => !touched.Any(t => t.RelativeDirectory == s.RelativeDirectory))
                .Select(s => (Service: s, From: (s.Definition.Subscriptions ?? []).FirstOrDefault(x => names.Contains(x.Service))?.Service))
                .Where(x => x.From is not null)
                .Select(x => new BuildTarget(x.Service.Definition.Service.Name, Folder(x.Service), x.From)),
        ];

        static string Folder(AspireService service) => service.RelativeDirectory.Replace('\\', '/').TrimEnd('/');
    }

    /// <summary>Builds (or tests) a service here, waiting for it.</summary>
    public static ServiceBuild Run(SpecChange change, BuildTarget target, bool tests)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Run(change.Root, target, tests, change);
    }

    /// <summary>Without a change (stratum check): the edits it offers are the ones that are clear without knowing what changed.</summary>
    public static ServiceBuild Run(string root, BuildTarget target, bool tests, SpecChange? change = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var reports = tests ? TestReports.NewFolder() : null;
        var run = GitHubTools.Run("dotnet", Path.Combine(root, target.Directory), Arguments(tests, reports), null, TimeSpan.FromMinutes(20), Environment);
        return Read(root, change, target, run.ExitCode, run.Output + "\n" + run.Error, reports is null ? null : TestReports.Collect(reports));
    }

    /// <summary>What the output of a build says, with the edits Stratum offers.</summary>
    public static ServiceBuild Read(SpecChange change, BuildTarget target, int exitCode, string output, IReadOnlyList<TestFailure>? failed = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Read(change.Root, change, target, exitCode, output, failed);
    }

    private static ServiceBuild Read(string root, SpecChange? change, BuildTarget target, int exitCode, string output, IReadOnlyList<TestFailure>? failed)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(output);
        if (exitCode == 0)
        {
            return new(target, BuildOutcome.Ok, [], [], string.Empty);
        }

        if (BuildDiagnostics.IsMixedSdk(output))
        {
            return new(target, BuildOutcome.MixedSdk, [], [], output);
        }

        var problems = new List<BuildProblem>();
        foreach (Match m in Error().Matches(output))
        {
            var file = Path.GetRelativePath(root, m.Groups["file"].Value.Trim()).Replace('\\', '/');
            var (line, column) = (int.Parse(m.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture), int.Parse(m.Groups["col"].Value, System.Globalization.CultureInfo.InvariantCulture));
            var (code, message) = (m.Groups["code"].Value, m.Groups["message"].Value.Trim());
            if (!problems.Any(p => p.File == file && p.Line == line && p.Column == column && p.Code == code))
            {
                problems.Add(Explain(root, change, target, file, line, column, code, message));
            }
        }

        if (problems.Count > 0)
        {
            return new(target, BuildOutcome.Errors, [.. problems.OrderBy(p => p.File, StringComparer.Ordinal).ThenBy(p => p.Line)], [], output);
        }

        if (failed is { Count: > 0 })
        {
            var reasons = failed.GroupBy(f => f.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.Ordinal);
            return new(target, BuildOutcome.TestsFailed, [], [.. reasons.Keys], output) { Reasons = reasons };
        }

        var failures = FailedTest().Matches(output).Select(m => m.Groups["name"].Value).Distinct().ToList();
        return failures.Count > 0 ? new(target, BuildOutcome.TestsFailed, [], failures, output)
            : new(target, BuildDiagnostics.IsLocked(output) ? BuildOutcome.Locked : BuildOutcome.Failed, [], [], output);
    }

    private static BuildProblem Explain(string root, SpecChange? change, BuildTarget target, string file, int line, int column, string code, string message)
    {
        // There is no argument given that corresponds to the required parameter 'Reason' of 'BookingCancelled.BookingCancelled(Guid, …)'
        if (code != "CS7036" || Missing().Match(message) is not { Success: true } missing)
        {
            return new(file, line, column, code, message, message);
        }

        var type = missing.Groups["type"].Value;
        var parameter = missing.Groups["parameter"].Value;
        try
        {
            var folder = Path.Combine(root, target.Directory);
            var contract = Directory.EnumerateFiles(folder, "*.g.cs", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(folder, f).Split('/', '\\').Any(p => p is "bin" or "obj"))
                .Select(f => (Path: f, Parameters: CallFixer.Parameters(File.ReadAllText(f), type)))
                .FirstOrDefault(f => f.Parameters is not null);
            if (contract.Parameters is { } now)
            {
                var old = change is not null && ChangeUndo.Previous(change, Path.GetRelativePath(root, contract.Path).Replace('\\', '/')) is { } text ? CallFixer.Parameters(text, type) : null;
                var added = old is null ? [] : now.Where(p => !old.Any(o => o.Name == p.Name)).ToList();
                var fix = CallFixer.Suggest(file, File.ReadAllText(Path.Combine(root, file)), line, column, type, now, old);
                var names = fix?.Added ?? (added.Count > 0 ? [.. added.Select(p => p.Name)] : [parameter]);
                var list = string.Join(", ", names);
                return new(file, line, column, code,
                    names.Count == 1 ? $"a {type} le falta el dato {list}" : $"a {type} le faltan los datos {list}",
                    $"{type} is missing {list}", fix);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Said without the edit.
        }

        return new(file, line, column, code, $"a {type} le falta el dato {parameter}", $"{type} is missing {parameter}");
    }

    /// <summary>Writes the edits the builds offer (all of them, or the ones of a file). Returns how many.</summary>
    public static int Fix(string root, IEnumerable<ServiceBuild> builds, string? file = null)
    {
        ArgumentNullException.ThrowIfNull(builds);
        var fixes = builds.SelectMany(b => b.Problems).Select(p => p.Fix).OfType<CallFix>().Where(f => file is null || f.File == file).ToList();

        // Every file first: if one has changed, none is written.
        var written = fixes.GroupBy(f => f.File).Select(g =>
        {
            var path = Path.Combine(root, g.Key);
            var bytes = File.ReadAllBytes(path);
            var mark = bytes is [0xEF, 0xBB, 0xBF, ..];
            return (Path: path, Text: CallFixer.Apply(File.ReadAllText(path), g), Mark: mark);
        }).ToList();
        foreach (var (path, text, mark) in written)
        {
            File.WriteAllText(path, text, new System.Text.UTF8Encoding(mark));
        }

        return fixes.Count;
    }

    /// <summary>Whether some code changed after the builds started: what they said may no longer be true.</summary>
    public static bool IsStale(string root, IEnumerable<ServiceBuild> builds, DateTime startedUtc)
    {
        ArgumentNullException.ThrowIfNull(builds);
        try
        {
            return builds.Select(b => Path.Combine(root, b.Target.Directory)).Where(Directory.Exists).Any(folder =>
                new DirectoryInfo(folder).EnumerateFiles("*.cs", SearchOption.AllDirectories)
                    .Any(f => f.LastWriteTimeUtc > startedUtc && !Path.GetRelativePath(folder, f.FullName).Split('/', '\\').Any(p => p is "bin" or "obj")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>The next thing to do when something doesn't build; null when it all does.</summary>
    public static ChangeNext? Next(IReadOnlyList<ServiceBuild> builds)
    {
        ArgumentNullException.ThrowIfNull(builds);
        if (builds.FirstOrDefault(b => b.Outcome != BuildOutcome.Ok) is not { } build)
        {
            return null;
        }

        var name = build.Target.Directory;
        var (es, en) = Say(build);
        return new(ChangeNextKind.Build, "build", $"{name}: {es}", $"{name}: {en}", build.Problems.FirstOrDefault(p => p.Fix is null)?.File);
    }

    /// <summary>A build in one sentence, in Spanish and English.</summary>
    public static (string Es, string En) Say(ServiceBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        var count = build.Problems.Count;
        return build.Outcome switch
        {
            BuildOutcome.Ok => ("compila.", "it builds."),
            BuildOutcome.Errors => (
                $"{(count == 1 ? "un error" : $"{count} errores")} de compilación{(build.Problems.All(p => p.IsTest) ? " en sus tests" : string.Empty)}. {char.ToUpperInvariant(build.Problems[0].Text[0])}{build.Problems[0].Text[1..].TrimEnd('.')}.",
                $"{count} build error(s){(build.Problems.All(p => p.IsTest) ? " in its tests" : string.Empty)}. {build.Problems[0].English.TrimEnd('.')}."),
            BuildOutcome.TestsFailed => (build.Failures.Count == 1 ? $"falla el test {Short(build.Failures[0])}{Because(build)}." : $"fallan {build.Failures.Count} tests; el primero, {Short(build.Failures[0])}{Because(build)}.",
                $"{build.Failures.Count} test(s) fail; the first one, {Short(build.Failures[0])}{Because(build)}."),
            BuildOutcome.Locked => ("no se puede compilar con el sistema en marcha: detenlo en Ejecutar y comprueba otra vez.", "it can't be built while the system is running: stop it in Run and check again."),
            BuildOutcome.MixedSdk => (BuildDiagnostics.MixedSdkEs, BuildDiagnostics.MixedSdkEn),
            _ => ($"la compilación no ha terminado: {LastLine(build.Output)}", $"the build didn't finish: {LastLine(build.Output)}"),
        };

        static string Because(ServiceBuild build) => build.Reasons.TryGetValue(build.Failures[0], out var reason) && reason.Length > 0 ? $" ({reason.TrimEnd('.')})" : string.Empty;

        static string Short(string test) => string.Join('.', test.Split('(')[0].Split('.').TakeLast(2));

        static string LastLine(string output)
        {
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return BuildDiagnostics.Errors(output, 1).FirstOrDefault() ?? (lines.Length == 0 ? "sin salida" : lines[^1]);
        }
    }

    [GeneratedRegex(@"^\s*(?<file>[^\s(][^(\r\n]*?\.cs)\((?<line>\d+),(?<col>\d+)\)\s*:\s*error\s+(?<code>[A-Z]+\d+)\s*:\s*(?<message>.*?)(?:\s+\[[^\]\r\n]+\])?\r?$", RegexOptions.Multiline)]
    private static partial Regex Error();

    [GeneratedRegex(@"^\s*Failed\s+(?<name>[\w.]+(?:\(.*\))?)\s+\[[^\]\r\n]*\]\s*$", RegexOptions.Multiline)]
    private static partial Regex FailedTest();

    [GeneratedRegex(@"'(?<parameter>\w+)' of '(?:[\w.]+\.)?(?<type>\w+)\.\k<type>\(")]
    private static partial Regex Missing();
}
