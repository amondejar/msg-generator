using Stratum.Core.GitHub;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>The migrations a service adds since the deployed release, and what each one breaks for that release.</summary>
/// <param name="Migrations">Each new migration (its name) with what stops the deployed version from working on it.</param>
public sealed record RollbackReport(string Service, string Folder, IReadOnlyList<(string Migration, IReadOnlyList<MigrationFinding> Risks)> Migrations)
{
    public bool Breaks => Migrations.Any(m => m.Risks.Any(r => r.Level == FindingLevel.Danger));
}

/// <summary>
/// Compatibility over time, against the deployed release (a branch or tag in git): the events already in the broker and
/// the deployed consumers (stratum events check --against), and the database the deployed code would find after a
/// rollback (stratum migration check --against). What a release must keep: expand first, contract in the next one.
/// </summary>
public static class ReleaseCompatibility
{
    /// <summary>The models of the system (or the service) at <paramref name="release"/>, read from git.</summary>
    public static IReadOnlyList<ServiceDefinition> Deployed(string path, string release)
    {
        var (repository, scope) = Repository(path, release);
        var listed = GitHubTools.Git(repository, "ls-tree", "-r", "--name-only", release, "--", scope);
        var result = new List<ServiceDefinition>();
        foreach (var file in listed.Ok ? listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [])
        {
            if (Path.GetFileName(file) != ServiceGenerator.DefinitionFileName || file.Contains("/bin/", StringComparison.Ordinal)
                || file.Contains("/obj/", StringComparison.Ordinal) || file.Contains("/node_modules/", StringComparison.Ordinal))
            {
                continue;
            }

            var shown = GitHubTools.Git(repository, "show", $"{release}:{file}");
            try
            {
                if (shown.Ok)
                {
                    result.Add(ServiceGenerator.Deserialize(shown.Output));
                }
            }
            catch (Exception ex) when (ex is StratumException or System.Text.Json.JsonException)
            {
                // a model that release couldn't read either: nothing to compare with
            }
        }

        return result;
    }

    /// <summary>The events between the deployed release and this one (see <see cref="ContractChanges.Across"/>).</summary>
    public static IReadOnlyList<ContractImpact> Events(string path, string release)
    {
        var full = Path.GetFullPath(path);
        var current = ServiceGenerator.FindDefinition(full) is not null
            ? System(full)   // a service: its consumers and publishers are in the system around it
            : AspireGenerator.Discover(full).Select(s => s.Definition).ToList();
        var root = ServiceGenerator.FindDefinition(full) is not null && Path.GetDirectoryName(full) is { } parent ? parent : full;
        return ContractChanges.Across(Deployed(root, release), current, release);

        static List<ServiceDefinition> System(string service) =>
            Path.GetDirectoryName(service) is { } up && AspireGenerator.Discover(up) is { Count: > 0 } around
                ? [.. around.Select(s => s.Definition)]
                : [ServicePlanner.Load(service)];
    }

    /// <summary>For each service (or the one in <paramref name="path"/>), the migrations added since the release and their risks.</summary>
    public static IReadOnlyList<RollbackReport> Migrations(string path, string release)
    {
        var full = Path.GetFullPath(path);
        var (repository, _) = Repository(full, release);
        var services = ServiceGenerator.FindDefinition(full) is not null
            ? [new AspireService(".", ServicePlanner.Load(full))]
            : AspireGenerator.Discover(full);
        var reports = new List<RollbackReport>();
        foreach (var service in services)
        {
            var directory = Path.GetFullPath(Path.Combine(full, service.RelativeDirectory));
            var folder = $"{MigrationReviewer.MigrationsProject(service.Definition)}/Migrations";
            var inRepository = Prefix(directory);
            var listed = GitHubTools.Git(repository, "ls-tree", "--name-only", release, "--", (inRepository == "." ? string.Empty : inRepository + "/") + folder + "/");
            var before = (listed.Ok ? listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [])
                .Select(f => Path.GetFileNameWithoutExtension(f.Replace('\\', '/')))
                .ToHashSet(StringComparer.Ordinal);
            var added = MigrationReviewer.List(directory, service.Definition).Where(m => !before.Contains(m)).ToList();
            if (added.Count == 0)
            {
                continue;
            }

            reports.Add(new RollbackReport(service.Definition.Service.Name, service.RelativeDirectory.Replace('\\', '/').TrimEnd('/'),
                [.. added.Select(m => (m, MigrationReviewer.RollbackRisks(File.ReadAllText(Path.Combine(directory, folder, m + ".cs")))))]));
        }

        return reports;
    }

    private static (string Repository, string Scope) Repository(string path, string release)
    {
        var full = Path.GetFullPath(path);
        var top = GitHubTools.Git(full, "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            throw new StratumException($"'{full}' no está en un repositorio de git: --against compara con una rama o una etiqueta.");
        }

        if (!GitHubTools.Git(full, "rev-parse", "--verify", "--quiet", release + "^{commit}").Ok)
        {
            throw new StratumException($"No encuentro '{release}' en git (una rama, como origin/main, o la etiqueta de lo desplegado; en el CI: checkout con fetch-depth: 0).");
        }

        return (top.Output.Trim(), Prefix(full));
    }

    private static string Prefix(string folder)
    {
        var prefix = GitHubTools.Git(folder, "rev-parse", "--show-prefix");
        var value = prefix.Ok ? prefix.Output.Trim().TrimEnd('/') : string.Empty;
        return value.Length == 0 ? "." : value;
    }
}
