using System.Text.Json;
using System.Text.RegularExpressions;
using Stratum.Core.Generation;

namespace Stratum.Core.GitHub;

/// <summary>What a folder already has: a git repository (its top), its origin and the GitHub repository it points to.</summary>
/// <param name="TopLevel">The repository the folder is in (itself, or a parent folder); null when it isn't in one.</param>
/// <param name="GitHubRepository">"owner/name" when the origin is on GitHub.</param>
public sealed record FoundRepository(string Directory, string RelativeDirectory, string? TopLevel, string? Remote, string? GitHubRepository, string? Branch, bool HasCommits)
{
    /// <summary>The folder is a repository's own root (not a folder inside another one).</summary>
    public bool IsRepository => TopLevel is not null && GitHubManager.SamePath(TopLevel, Directory);

    /// <summary>The folder is inside a repository whose root is a parent folder.</summary>
    public bool InsideAnother => TopLevel is not null && !IsRepository;

    public string Label => RelativeDirectory.Length == 0 ? "sistema" : RelativeDirectory;
}

/// <summary>
/// What the system's folder already has on git and GitHub, before Stratum touches anything: the system's repository,
/// the services that are repositories of their own, and how Stratum would use them (<see cref="Proposal"/>).
/// </summary>
public sealed record GitHubDetection(FoundRepository System, IReadOnlyList<FoundRepository> Services, GitHubSettings? Settings, GitHubSettings? Proposal, IReadOnlyList<string> Problems)
{
    /// <summary>There are repositories on GitHub that Stratum isn't using yet: connecting them creates nothing.</summary>
    public bool CanConnect => Settings is null && Proposal is not null && Problems.Count == 0;
}

/// <summary>A repository of the GitHub account (or of one of its organizations).</summary>
public sealed record AccountRepository(string Repository, string? Description, bool Private, bool Empty, bool Fork, bool Archived, DateTimeOffset? Updated, string Url, string? DefaultBranch);

/// <summary>How a repository is on GitHub (gh repo view); null when it doesn't exist (or can't be seen).</summary>
public sealed record RemoteRepository(string Repository, bool Empty, bool Private, string Url, string? DefaultBranch);

public static partial class GitHubManager
{
    /// <summary>"owner/name" of a GitHub remote (https, ssh or git@), or null when it isn't one of github.com.</summary>
    public static string? ParseRemote(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var match = RemotePattern().Match(url.Trim());
        return match.Success ? $"{match.Groups[1].Value}/{match.Groups[2].Value}" : null;
    }

    /// <summary>What a folder has on git (nothing is changed).</summary>
    public static FoundRepository Inspect(string directory, string relativeDirectory)
    {
        var full = Path.GetFullPath(directory);
        if (!System.IO.Directory.Exists(full))
        {
            return new FoundRepository(full, relativeDirectory, null, null, null, null, false);
        }

        var top = GitHubTools.Git(full, "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            return new FoundRepository(full, relativeDirectory, null, null, null, null, false);
        }

        var topLevel = Path.GetFullPath(top.Output);
        var remote = GitHubTools.Git(full, "remote", "get-url", "origin");
        var branch = GitHubTools.Git(full, "branch", "--show-current");
        var commits = GitHubTools.Git(full, "rev-parse", "--verify", "--quiet", "HEAD");
        return new FoundRepository(full, relativeDirectory, topLevel, remote.Ok ? remote.Output : null,
            remote.Ok ? ParseRemote(remote.Output) : null, branch.Ok && branch.Output.Length > 0 ? branch.Output : null, commits.Ok);
    }

    /// <summary>
    /// What the system already has on git and GitHub, and how Stratum would work with it without creating anything:
    /// the system's repository if its folder points to one, and the services that are repositories of their own.
    /// </summary>
    public static GitHubDetection Detect(string root)
    {
        var full = Path.GetFullPath(root);
        var settings = WorkspaceFile.Load(full).GitHub;
        var system = Inspect(full, string.Empty);
        var services = AspireGenerator.Discover(full, 3)
            .Select(s => Inspect(Path.Combine(full, s.RelativeDirectory), s.RelativeDirectory))
            .Where(f => f.IsRepository)
            .ToList();
        var problems = new List<string>();
        if (system.InsideAnother)
        {
            problems.Add($"La carpeta del sistema está dentro de otro repositorio de git ({system.TopLevel}): abre el Studio (o usa --path) en {system.TopLevel}, " +
                         "o saca el sistema de ahí.");
        }

        GitHubSettings? proposal = null;
        var onGitHub = services.Where(s => s.GitHubRepository is not null).ToList();
        if (system.GitHubRepository is not null || onGitHub.Count > 0)
        {
            var inside = AspireGenerator.Discover(full, 3).Where(s => WorkspaceFile.IsInside(full, Path.Combine(full, s.RelativeDirectory))).ToList();
            var allOwn = inside.Count > 0 && inside.All(s => onGitHub.Any(o => o.RelativeDirectory == s.RelativeDirectory));
            proposal = new GitHubSettings
            {
                Layout = allOwn ? GitHubLayouts.Service : GitHubLayouts.System,
                Repository = system.GitHubRepository ?? string.Empty,
                Workflows = false,
            };
            foreach (var service in onGitHub)
            {
                proposal.Services[service.RelativeDirectory] = service.GitHubRepository!;
            }
        }

        foreach (var service in services.Where(s => s.GitHubRepository is null))
        {
            problems.Add(service.Remote is null
                ? $"{service.RelativeDirectory} es un repositorio de git sin remoto: dale uno (git remote add origin …) o publícalo con un repositorio por servicio."
                : $"{service.RelativeDirectory} tiene un remoto que no es de GitHub ({service.Remote}).");
        }

        if (system.IsRepository && system.Remote is not null && system.GitHubRepository is null)
        {
            problems.Add($"El remoto del sistema no es de GitHub ({system.Remote}).");
        }

        return new GitHubDetection(system, services, settings, proposal, problems);
    }

    /// <summary>
    /// Works with the repositories the system already has (<see cref="Detect"/>): records them in
    /// stratum.workspace.json and nothing else (no commit, no push, no workflow, no repository created).
    /// </summary>
    public static GitHubSettings Connect(string root)
    {
        var detection = Detect(root);
        if (detection.Settings is not null)
        {
            throw new StratumException($"El sistema ya trabaja con {DescribeSettings(detection.Settings)}.");
        }

        if (detection.Problems.Count > 0)
        {
            throw new StratumException(string.Join("\n", detection.Problems));
        }

        var proposal = detection.Proposal ?? throw new StratumException(
            "El sistema no tiene ningún repositorio en GitHub todavía: crea uno (stratum github publish) o enlázalo con uno de tu cuenta (stratum github link <usuario/repo>).");
        WorkspaceFile.SaveGitHub(Path.GetFullPath(root), proposal);
        return proposal;
    }

    /// <summary>The account signed in to gh, and its organizations: where a repository can be created or looked for.</summary>
    public static IReadOnlyList<string> Owners()
    {
        var directory = System.IO.Directory.GetCurrentDirectory();
        var user = GitHubTools.Gh(directory, "api", "user", "--jq", ".login");
        if (!user.Ok || user.Output.Length == 0)
        {
            throw new StratumException("gh no ha iniciado sesión en GitHub: gh auth login");
        }

        var orgs = GitHubTools.Gh(directory, "api", "user/orgs", "--jq", ".[].login");
        return [user.Output, .. orgs.Ok ? orgs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : []];
    }

    /// <summary>The repositories of the account (or of <paramref name="owner"/>), the most recently updated first.</summary>
    public static IReadOnlyList<AccountRepository> AccountRepositories(string? owner = null, int limit = 200)
    {
        if (owner is not null && !OwnerPattern().IsMatch(owner))
        {
            throw new StratumException($"'{owner}' no es un usuario u organización de GitHub válido.");
        }

        var list = GitHubTools.Gh(System.IO.Directory.GetCurrentDirectory(),
            [
                "repo", "list", .. owner is null ? Array.Empty<string>() : [owner], "--limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--json", "nameWithOwner,description,isPrivate,isEmpty,isFork,isArchived,updatedAt,url,defaultBranchRef",
            ]);
        if (!list.Ok)
        {
            throw new StratumException("No se pudieron leer los repositorios de GitHub: " + list.Problem);
        }

        using var json = JsonDocument.Parse(list.Output.Length == 0 ? "[]" : list.Output);
        return [.. json.RootElement.EnumerateArray().Select(r => new AccountRepository(
                r.GetProperty("nameWithOwner").GetString() ?? string.Empty,
                Text(r, "description"),
                Flag(r, "isPrivate"),
                Flag(r, "isEmpty"),
                Flag(r, "isFork"),
                Flag(r, "isArchived"),
                Text(r, "updatedAt") is { } updated && DateTimeOffset.TryParse(updated, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var when) ? when : null,
                Text(r, "url") ?? string.Empty,
                r.TryGetProperty("defaultBranchRef", out var branch) && branch.ValueKind == JsonValueKind.Object ? Text(branch, "name") : null))
            .OrderByDescending(r => r.Updated)];
    }

    /// <summary>How <paramref name="repository"/> is on GitHub; null when it doesn't exist or gh can't see it.</summary>
    public static RemoteRepository? Remote(string repository)
    {
        if (!RepositoryPattern().IsMatch(repository))
        {
            throw new StratumException($"'{repository}' no es un repositorio (usuario/nombre).");
        }

        var view = GitHubTools.Gh(System.IO.Directory.GetCurrentDirectory(), "repo", "view", repository, "--json", "nameWithOwner,isEmpty,isPrivate,url,defaultBranchRef");
        if (!view.Ok || !view.Output.StartsWith('{'))
        {
            return null;
        }

        using var json = JsonDocument.Parse(view.Output);
        var r = json.RootElement;
        return new RemoteRepository(Text(r, "nameWithOwner") ?? repository, Flag(r, "isEmpty"), Flag(r, "isPrivate"), Text(r, "url") ?? $"https://github.com/{repository}",
            r.TryGetProperty("defaultBranchRef", out var branch) && branch.ValueKind == JsonValueKind.Object ? Text(branch, "name") : null);
    }

    /// <summary>
    /// Links the system's folder with a repository that already exists on GitHub: if it's empty, the system goes up
    /// there (git init and a first commit only when they're missing); if it has content and the folder is empty, it's
    /// cloned into the folder. A repository with content and a folder with a system don't mix: that's a clone into another
    /// folder (<see cref="Clone"/>).
    /// </summary>
    public static GitHubSettings Link(string root, string repository, bool workflows, Action<string> progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var full = Path.GetFullPath(root);
        var existing = WorkspaceFile.Load(full).GitHub;
        if (existing is not null)
        {
            throw new StratumException($"El sistema ya trabaja con {DescribeSettings(existing)}.");
        }

        var remote = Remote(repository) ?? throw new StratumException($"No existe {repository} en GitHub (o tu sesión de gh no lo ve).");
        var local = Inspect(full, string.Empty);
        if (local.InsideAnother)
        {
            throw new StratumException($"La carpeta del sistema está dentro de otro repositorio de git ({local.TopLevel}).");
        }

        var pointsThere = string.Equals(local.GitHubRepository, remote.Repository, StringComparison.OrdinalIgnoreCase);
        if (local.GitHubRepository is { } current && !pointsThere)
        {
            throw new StratumException($"La carpeta ya apunta a {current}: para usar ese, conéctalo (stratum github connect).");
        }

        var settings = new GitHubSettings { Layout = GitHubLayouts.System, Repository = remote.Repository, Workflows = workflows ? null : false };
        if (!remote.Empty && !pointsThere)
        {
            if (local.IsRepository || (System.IO.Directory.Exists(full) && System.IO.Directory.EnumerateFileSystemEntries(full).Any()))
            {
                throw new StratumException($"{remote.Repository} ya tiene contenido y esta carpeta también: tráelo a otra carpeta (stratum github clone {remote.Repository} <carpeta>) " +
                                           "o elige un repositorio vacío.");
            }

            var cloned = GitHubTools.Gh(Path.GetDirectoryName(full) ?? full, "repo", "clone", remote.Repository, full);
            if (Step(progress, "sistema", $"{remote.Repository} traído a {full}", cloned) is false)
            {
                throw new StratumException($"No se pudo clonar {remote.Repository}: {cloned.Problem}");
            }

            // A system that was published with Stratum brings its own settings (and its services' repositories).
            if (WorkspaceFile.Load(full).GitHub is { } brought)
            {
                foreach (var (relative, service) in brought.Services)
                {
                    var folder = Path.GetFullPath(Path.Combine(full, relative));
                    if (!System.IO.Directory.Exists(folder))
                    {
                        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(folder) ?? full);
                        Step(progress, relative, $"{service} en {folder}", GitHubTools.Gh(full, "repo", "clone", service, folder));
                    }
                }

                return brought;
            }
        }
        else if (remote.Empty)
        {
            // Empty on GitHub: the system goes up there, with only what it lacks to be pushed (a repository, a first commit, origin).
            System.IO.Directory.CreateDirectory(full);
            if (!local.IsRepository && Step(progress, "sistema", "git init", GitHubTools.Git(full, "init", "-b", "main")) is false)
            {
                throw new StratumException("No se pudo crear el repositorio local.");
            }

            WorkspaceFile.SaveGitHub(full, settings);   // goes up with the system
            PrepareSystemFiles(full, settings, Repositories(full, settings));
            EnsureGitIgnore(full);
            GitHubTools.Git(full, "add", "-A");
            if (!GitHubTools.Git(full, "diff", "--cached", "--quiet").Ok || !local.HasCommits)
            {
                var commit = GitHubTools.Git(full, "commit", "-m", "Publicado con Stratum");
                if (Step(progress, "sistema", "primer commit", commit) is false)
                {
                    throw new StratumException(commit.Problem.Contains("user.email", StringComparison.OrdinalIgnoreCase) || commit.Problem.Contains("identity", StringComparison.OrdinalIgnoreCase)
                        ? "git no sabe quién eres: git config --global user.name \"Tu nombre\" y git config --global user.email tu@correo"
                        : "No se pudo hacer el primer commit: " + commit.Problem);
                }
            }

            if (!pointsThere && Step(progress, "sistema", $"origin → {remote.Url}", GitHubTools.Git(full, "remote", "add", "origin", remote.Url + ".git")) is false)
            {
                throw new StratumException("No se pudo añadir el remoto (¿ya hay un origin?).");
            }

            var branch = GitHubTools.Git(full, "branch", "--show-current").Output;
            if (Step(progress, "sistema", $"subido a {remote.Repository}", GitHubTools.Git(full, "push", "-u", "origin", branch.Length > 0 ? branch : "main")) is false)
            {
                throw new StratumException($"No se pudo subir a {remote.Repository}.");
            }
        }

        WorkspaceFile.SaveGitHub(full, settings);
        progress($"  ✔ sistema: trabaja con {remote.Repository}");
        return settings;
    }

    /// <summary>Stops working with GitHub: forgets the repositories in stratum.workspace.json (git and GitHub stay as they are).</summary>
    public static void Disconnect(string root) => WorkspaceFile.SaveGitHub(Path.GetFullPath(root), null);

    /// <summary>Whether Stratum keeps its CI workflows in the system's repository (they're written with the next save).</summary>
    public static GitHubSettings SetWorkflows(string root, bool on)
    {
        var full = Path.GetFullPath(root);
        var settings = WorkspaceFile.Load(full).GitHub ?? throw new StratumException("El sistema no trabaja con GitHub todavía.");
        settings.Workflows = on ? null : false;
        WorkspaceFile.SaveGitHub(full, settings);
        return settings;
    }

    private static string DescribeSettings(GitHubSettings settings) =>
        settings.Repository is { Length: > 0 } repository
            ? repository + (settings.Services.Count > 0 ? $" (y {settings.Services.Count} de sus servicios)" : string.Empty)
            : $"{settings.Services.Count} repositorio(s) de sus servicios";

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    internal static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [GeneratedRegex(@"^(?:https?://(?:[^@/]+@)?github\.com/|git@github\.com:|ssh://git@github\.com/)([A-Za-z0-9-]{1,39})/([A-Za-z0-9._-]{1,100}?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex RemotePattern();
}
