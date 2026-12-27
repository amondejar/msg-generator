using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stratum.Core.Generation;
using Stratum.Core.Model;

namespace Stratum.Core.GitHub;

/// <summary>git and gh, and who is signed in to GitHub.</summary>
public sealed record GitHubCheck(string? Git, string? Gh, string? Account, string? Problem)
{
    public bool Ready => Git is not null && Gh is not null && Account is not null;
}

/// <summary>One of the system's repositories: the system's (RelativeDirectory "") or a service's own.</summary>
/// <param name="Repository">"owner/name"; null when not published.</param>
/// <param name="Services">The services it holds (resource names).</param>
public sealed record SystemRepository(string Directory, string RelativeDirectory, string? Repository, IReadOnlyList<AspireService> Services)
{
    public string Label => RelativeDirectory.Length == 0 ? "sistema" : RelativeDirectory;
}

public sealed record PullRequestInfo(int Number, string Title, string Branch, string Url);

public sealed record CiRun(string Workflow, string Status, string? Conclusion, string Branch, string Url)
{
    /// <summary>"ok", "error", "running" or the conclusion as GitHub gives it.</summary>
    public string State => Status != "completed" ? "running" : Conclusion switch { "success" => "ok", "failure" or "timed_out" or "startup_failure" => "error", _ => Conclusion ?? "?" };
}

public sealed record ServiceStatus(string Service, string RelativeDirectory, int Changed, CiRun? LastRun);

public sealed record RepositoryStatus(
    SystemRepository Repository, bool IsRepository, string? Branch, string DefaultBranch, int Changed, int Ahead, int Behind,
    bool HasUpstream, IReadOnlyList<PullRequestInfo> PullRequests, IReadOnlyList<ServiceStatus> Services, IReadOnlyList<string> Notes);

/// <summary>What "publish" will do: one target per repository.</summary>
public sealed record PublishPlan(string Root, GitHubSettings Settings, bool Private, IReadOnlyList<PublishTarget> Targets,
    IReadOnlyList<string> Workflows, IReadOnlyList<string> Problems);

/// <param name="Action">What publishing does with it: <see cref="PublishActions"/>.</param>
public sealed record PublishTarget(string Directory, string RelativeDirectory, string Repository, IReadOnlyList<string> Services, string? ExistingRemote, string Action = PublishActions.Create);

/// <summary>What publishing does with each repository: only what's missing.</summary>
public static class PublishActions
{
    /// <summary>It doesn't exist on GitHub: it's created (and main protected).</summary>
    public const string Create = "create";

    /// <summary>It exists on GitHub and is empty: the folder goes up there.</summary>
    public const string Fill = "fill";

    /// <summary>The folder already points to it (origin): its commits are pushed, nothing is created.</summary>
    public const string Use = "use";
}

/// <summary>
/// The system on GitHub: one repository for the whole system (default) or one per service, recorded in
/// stratum.workspace.json ("github"). Works with the repositories that already exist (Detect, Connect, Link: nothing is
/// created that's already there), publishes what's missing (git init, first commit, gh repo create, branch protection), shows
/// how each repository and service is (changes, commits to push or pull, CI, pull requests), saves changes as a branch
/// with a pull request (several, linked, when they touch several repositories) and updates the local copy.
/// With one repository, GitHub only runs the workflows of its root: each service gets one there
/// (.github/workflows/&lt;service&gt;.yml), run only when its folder changes.
/// </summary>
public static partial class GitHubManager
{
    /// <summary>The first line of the workflows Stratum writes: without it, a workflow is yours and isn't touched.</summary>
    public const string GeneratedMarker = "# Generado por Stratum (stratum github): se regenera al publicar y al subir cambios. Quita esta línea para que sea tuyo.";

    private const string IgnoreStart = "# stratum github: servicios con repositorio propio";
    private const string IgnoreEnd = "# stratum github: fin";

    public static GitHubCheck Check()
    {
        var git = GitHubTools.Git(Directory.GetCurrentDirectory(), "--version");
        if (!git.Ok)
        {
            return new GitHubCheck(null, null, null, "No se encuentra git. Instálalo (https://git-scm.com o winget install Git.Git).");
        }

        var gh = GitHubTools.Gh(Directory.GetCurrentDirectory(), "--version");
        if (!gh.Ok)
        {
            return new GitHubCheck(git.Output, null, null,
                "No se encuentra gh, la herramienta de GitHub. Instálala (https://cli.github.com o winget install GitHub.cli) y después: gh auth login");
        }

        var user = GitHubTools.GhQuick(Directory.GetCurrentDirectory(), "api", "user", "--jq", ".login");
        if (user.ExitCode == -1)
        {
            return new GitHubCheck(git.Output, FirstLine(gh.Output), null, $"GitHub no contesta ({user.Problem}) Comprueba la conexión y vuelve a intentarlo.");
        }

        return user.Ok && user.Output.Length > 0
            ? new GitHubCheck(git.Output, FirstLine(gh.Output), user.Output, null)
            : new GitHubCheck(git.Output, FirstLine(gh.Output), null, "gh no ha iniciado sesión en GitHub: gh auth login");
    }

    /// <summary>The system's name for its repository: its AppHost ("Shop.AppHost" → "shop") or its folder.</summary>
    public static string SystemName(string root)
    {
        var full = Path.GetFullPath(root);
        var appHost = Directory.Exists(full) ? Directory.EnumerateDirectories(full, "*.AppHost").Select(Path.GetFileName).FirstOrDefault() : null;
        var name = appHost is not null ? appHost[..^".AppHost".Length] : Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return RepositoryName(name);
    }

    /// <summary>The system's name as part of a file name (padel86).</summary>
    internal static string RepositoryKey(string name) => RepositoryName(name);

    /// <summary>The repositories of the system as published (or as they would be with <paramref name="settings"/>).</summary>
    public static IReadOnlyList<SystemRepository> Repositories(string root, GitHubSettings? settings = null)
    {
        var full = Path.GetFullPath(root);
        settings ??= WorkspaceFile.Load(full).GitHub;
        var services = AspireGenerator.Discover(full, 3);
        var own = settings?.Services ?? [];
        var system = new SystemRepository(full, string.Empty, settings?.Repository is { Length: > 0 } r ? r : null,
            [.. services.Where(s => !HasOwnRepository(s, settings, full))]);
        return
        [
            system,
            .. services.Where(s => HasOwnRepository(s, settings, full)).Select(s => new SystemRepository(
                Path.GetFullPath(Path.Combine(full, s.RelativeDirectory)), s.RelativeDirectory,
                own.TryGetValue(s.RelativeDirectory, out var repository) ? repository : null, [s])),
        ];
    }

    private static bool HasOwnRepository(AspireService service, GitHubSettings? settings, string root) =>
        settings?.Layout == GitHubLayouts.Service
        || (settings?.Services.ContainsKey(service.RelativeDirectory) ?? false)
        || !WorkspaceFile.IsInside(root, Path.Combine(root, service.RelativeDirectory));   // outside the system's folder

    /// <summary>What publishing would do (nothing is written).</summary>
    /// <param name="withWorkflows">Whether Stratum keeps its CI workflows in the system's repository.</param>
    public static PublishPlan PlanPublish(string root, string layout, string owner, bool isPrivate = true, string? name = null, bool withWorkflows = true)
    {
        var full = Path.GetFullPath(root);
        var problems = new List<string>();
        if (layout is not (GitHubLayouts.System or GitHubLayouts.Service))
        {
            throw new StratumException($"Organización desconocida '{layout}': system (un repositorio para todo el sistema) o service (uno por servicio).");
        }

        if (!OwnerPattern().IsMatch(owner))
        {
            throw new StratumException($"'{owner}' no es un usuario u organización de GitHub válido.");
        }

        var existing = WorkspaceFile.Load(full).GitHub;
        if (existing is not null && existing.Layout != layout)
        {
            problems.Add($"El sistema ya está publicado con {(existing.Layout == GitHubLayouts.System ? "un repositorio para todo el sistema" : "un repositorio por servicio")} " +
                         $"({existing.Repository}). Cambiarlo no lo hace Stratum: crea los repositorios nuevos a mano y quita \"github\" de stratum.workspace.json.");
        }

        // What's already there is used as it is: the repository the folder points to, and the services that are already
        // repositories of their own on GitHub (in a repository for the whole system too: they stay out of it).
        var systemName = name is { Length: > 0 } ? RepositoryName(name) : SystemName(full);
        var found = Inspect(full, string.Empty);
        var settings = new GitHubSettings
        {
            Layout = layout,
            Repository = existing?.Repository is { Length: > 0 } known ? known : found.IsRepository && found.GitHubRepository is { } there ? there : $"{owner}/{systemName}",
            Workflows = existing is not null ? existing.Workflows : withWorkflows ? null : false,
        };
        foreach (var service in AspireGenerator.Discover(full, 3))
        {
            var folder = Path.Combine(full, service.RelativeDirectory);
            var own = Inspect(folder, service.RelativeDirectory);
            if (layout == GitHubLayouts.Service || !WorkspaceFile.IsInside(full, folder) || (own.IsRepository && own.GitHubRepository is not null))
            {
                settings.Services[service.RelativeDirectory] = existing?.Services.GetValueOrDefault(service.RelativeDirectory)
                                                               ?? (own.IsRepository ? own.GitHubRepository : null)
                                                               ?? $"{owner}/{systemName}-{service.ResourceName}";
            }
        }

        var repositories = Repositories(full, settings);
        var targets = new List<PublishTarget>();
        foreach (var repository in repositories)
        {
            var top = GitHubTools.Git(repository.Directory, "rev-parse", "--show-toplevel");
            if (top.Ok && !SamePath(top.Output, repository.Directory))
            {
                problems.Add($"{repository.Label} está dentro de otro repositorio de git ({top.Output}): publícalo desde allí o muévelo fuera.");
            }

            if (repository.RelativeDirectory.Length == 0 && layout == GitHubLayouts.System)
            {
                foreach (var service in repository.Services)
                {
                    if (Directory.Exists(Path.Combine(full, service.RelativeDirectory, ".git")))
                    {
                        problems.Add($"{service.RelativeDirectory} ya es un repositorio de git: en un repositorio para todo el sistema no puede serlo " +
                                     $"(borra su carpeta .git, o publica con un repositorio por servicio: --layout service).");
                    }
                }
            }

            var remote = top.Ok && SamePath(top.Output, repository.Directory) ? GitHubTools.Git(repository.Directory, "remote", "get-url", "origin") : null;
            var action = PublishActions.Use;
            if (remote is not { Ok: true })
            {
                // Only what doesn't exist is created: a repository of that name on GitHub is used if it's empty.
                var onGitHub = Remote(repository.Repository!);
                action = onGitHub is null ? PublishActions.Create : onGitHub.Empty ? PublishActions.Fill : action;
                if (onGitHub is { Empty: false })
                {
                    problems.Add($"{repository.Repository} ya existe en GitHub y tiene contenido: elige otro nombre (--name), o tráelo a otra carpeta (stratum github clone {repository.Repository}).");
                }
            }
            else if (ParseRemote(remote.Output) is { } pointed && !string.Equals(pointed, repository.Repository, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{repository.Label} ya apunta a {pointed}, no a {repository.Repository}: conéctalo como está (stratum github connect).");
            }

            targets.Add(new PublishTarget(repository.Directory, repository.RelativeDirectory, repository.Repository!,
                [.. repository.Services.Select(s => s.ResourceName)], remote is { Ok: true } ? remote.Output : null, action));
        }

        var workflows = layout == GitHubLayouts.System && settings.ManagesFiles ? Workflows(full, repositories[0]).Select(w => w.Path).ToList() : [];
        return new PublishPlan(full, settings, isPrivate, targets, workflows, problems);
    }

    /// <summary>Publishes the system as planned. Writes one line per step to <paramref name="progress"/>.</summary>
    public static bool Publish(PublishPlan plan, Action<string> progress)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(progress);
        if (plan.Problems.Count > 0)
        {
            throw new StratumException(string.Join("\n", plan.Problems));
        }

        WorkspaceFile.SaveGitHub(plan.Root, plan.Settings);
        var repositories = Repositories(plan.Root, plan.Settings);
        PrepareSystemFiles(plan.Root, plan.Settings, repositories);
        var ok = true;
        foreach (var target in plan.Targets)
        {
            var published = PublishOne(target, plan.Private, progress);
            ok &= published;
            if (published)
            {
                // The hooks that keep the generated code with its models after merges (0.83): staged for the next commit.
                foreach (var line in GitHooks.Install(target.Directory))
                {
                    progress($"  {line}");
                }
            }
        }

        return ok;
    }

    private static bool PublishOne(PublishTarget target, bool isPrivate, Action<string> progress)
    {
        var label = target.RelativeDirectory.Length == 0 ? "sistema" : target.RelativeDirectory;
        if (!Directory.Exists(Path.Combine(target.Directory, ".git")))
        {
            if (Step(progress, label, "git init", GitHubTools.Git(target.Directory, "init", "-b", "main")) is false)
            {
                return false;
            }
        }

        EnsureGitIgnore(target.Directory);
        GitHubTools.Git(target.Directory, "add", "-A");
        if (!GitHubTools.Git(target.Directory, "diff", "--cached", "--quiet").Ok)
        {
            var commit = GitHubTools.Git(target.Directory, "commit", "-m", "Publicado con Stratum");
            if (Step(progress, label, "primer commit", commit) is false)
            {
                if (commit.Problem.Contains("user.email", StringComparison.OrdinalIgnoreCase) || commit.Problem.Contains("identity", StringComparison.OrdinalIgnoreCase))
                {
                    progress("    git no sabe quién eres: git config --global user.name \"Tu nombre\" y git config --global user.email tu@correo");
                }

                return false;
            }
        }

        if (target.Action == PublishActions.Fill && !GitHubTools.Git(target.Directory, "remote", "get-url", "origin").Ok)
        {
            var url = $"https://github.com/{target.Repository}.git";
            if (Step(progress, label, $"origin → {url} (ya existía, vacío)", GitHubTools.Git(target.Directory, "remote", "add", "origin", url)) is false)
            {
                return false;
            }
        }

        if (target.Action == PublishActions.Create && !GitHubTools.Git(target.Directory, "remote", "get-url", "origin").Ok)
        {
            var created = GitHubTools.Gh(target.Directory, "repo", "create", target.Repository, isPrivate ? "--private" : "--public",
                "--source", ".", "--remote", "origin", "--push", "--description", $"Generado con Stratum ({label})");
            if (Step(progress, label, $"repositorio {target.Repository} creado y subido", created) is false)
            {
                return false;
            }
        }
        else
        {
            var branch = GitHubTools.Git(target.Directory, "branch", "--show-current").Output;
            if (Step(progress, label, $"subido a {target.ExistingRemote ?? target.Repository}", GitHubTools.Git(target.Directory, "push", "-u", "origin", branch)) is false)
            {
                return false;
            }
        }

        if (target.Action != PublishActions.Create)
        {
            return true;   // a repository that already existed keeps its own rules
        }

        // main only through pull requests (the owner can still push: enforce_admins false). Free plans don't have it for private repositories.
        var protection = GitHubTools.GhWithInput(target.Directory,
            """{"required_status_checks":null,"enforce_admins":false,"required_pull_request_reviews":{"required_approving_review_count":0},"restrictions":null}""",
            "api", "--method", "PUT", $"repos/{target.Repository}/branches/main/protection", "--input", "-");
        progress(protection.Ok
            ? $"  ✔ {label}: main protegida (los cambios entran por pull request; tú, como administrador, puedes saltártelo)"
            : $"  · {label}: main sin proteger ({(protection.Problem.Contains("Upgrade", StringComparison.OrdinalIgnoreCase) || protection.Problem.Contains("403", StringComparison.Ordinal) ? "tu plan de GitHub no lo permite en repositorios privados" : protection.Problem)})");
        return true;
    }

    /// <summary>How each repository and service is. Fetches first (<paramref name="fetch"/>), and asks GitHub for CI and pull requests.</summary>
    public static IReadOnlyList<RepositoryStatus> Status(string root, bool fetch = true)
    {
        var full = Path.GetFullPath(root);
        var settings = WorkspaceFile.Load(full).GitHub;
        var statuses = new List<RepositoryStatus>();
        foreach (var repository in Repositories(full, settings))
        {
            var notes = new List<string>();
            if (!Directory.Exists(Path.Combine(repository.Directory, ".git")))
            {
                statuses.Add(new RepositoryStatus(repository, false, null, "main", 0, 0, 0, false, [],
                    [.. repository.Services.Select(s => new ServiceStatus(s.Definition.Service.Name, s.RelativeDirectory, 0, null))],
                    [repository.Repository is null ? "sin repositorio: stratum github publish" : $"no está en esta carpeta: stratum github clone {repository.Repository}"]));
                continue;
            }

            if (fetch && GitHubTools.Git(repository.Directory, "fetch", "--quiet", "--prune") is not { Ok: true })
            {
                notes.Add("no se pudo consultar GitHub (git fetch): los números de subir y bajar pueden no estar al día");
            }

            var branch = GitHubTools.Git(repository.Directory, "branch", "--show-current").Output;
            var defaultBranch = DefaultBranch(repository.Directory);
            var changes = ChangedPaths(repository.Directory);
            var counts = GitHubTools.Git(repository.Directory, "rev-list", "--left-right", "--count", "@{u}...HEAD");
            var (behind, ahead) = counts.Ok && counts.Output.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries) is [var b, var a]
                ? (int.Parse(b, System.Globalization.CultureInfo.InvariantCulture), int.Parse(a, System.Globalization.CultureInfo.InvariantCulture))
                : (0, 0);
            var pulls = PullRequests(repository.Directory, notes);
            var runs = Runs(repository.Directory, notes);
            var services = repository.Services.Select(s =>
            {
                var prefix = repository.RelativeDirectory.Length == 0 ? s.RelativeDirectory.TrimEnd('/') + "/" : string.Empty;
                var changed = prefix.Length == 0 ? changes.Count : changes.Count(p => p.StartsWith(prefix, StringComparison.Ordinal));
                var workflow = settings?.Layout == GitHubLayouts.System && repository.RelativeDirectory.Length == 0 ? s.ResourceName : "ci";
                var run = runs.Where(r => r.Workflow == workflow && (r.Branch == branch || r.Branch == defaultBranch))
                    .OrderByDescending(r => r.Branch == branch).FirstOrDefault();
                return new ServiceStatus(s.Definition.Service.Name, s.RelativeDirectory, changed, run);
            }).ToList();
            statuses.Add(new RepositoryStatus(repository, true, branch, defaultBranch, changes.Count, ahead, behind, counts.Ok, pulls, services, notes));
        }

        return statuses;
    }

    /// <summary>
    /// Saves the changes: in each repository with changes (only <paramref name="services"/> when given), a branch with a
    /// commit and a pull request (or, <paramref name="direct"/>, a commit pushed to the current branch). Several pull
    /// requests are linked to each other.
    /// </summary>
    public static IReadOnlyList<string> Save(string root, string message, bool direct, IReadOnlyCollection<string>? services, Action<string> progress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentNullException.ThrowIfNull(progress);
        var full = Path.GetFullPath(root);
        var settings = WorkspaceFile.Load(full).GitHub ?? throw new StratumException("El sistema no está publicado: stratum github publish");
        var repositories = Repositories(full, settings);
        PrepareSystemFiles(full, settings, repositories);
        var wanted = services is { Count: > 0 } ? services.Select(s => s.ToLowerInvariant()).ToHashSet() : null;
        if (wanted is not null)
        {
            var known = repositories.SelectMany(r => r.Services).SelectMany(s => new[] { s.ResourceName, s.Definition.Service.Name.ToLowerInvariant() }).ToHashSet();
            if (wanted.FirstOrDefault(w => !known.Contains(w)) is { } unknown)
            {
                throw new StratumException($"No hay ningún servicio '{unknown}' en el sistema.");
            }
        }

        var created = new List<(string Directory, string Url, string Label)>();
        var branchName = "stratum/" + Slug(message);
        foreach (var repository in repositories)
        {
            if (!Directory.Exists(Path.Combine(repository.Directory, ".git")))
            {
                continue;
            }

            var label = repository.Label;
            var scope = wanted is null ? null
                : repository.Services.Where(s => wanted.Contains(s.ResourceName) || wanted.Contains(s.Definition.Service.Name.ToLowerInvariant()))
                    .Select(s => repository.RelativeDirectory.Length == 0 ? s.RelativeDirectory : ".").ToList();
            if (scope is { Count: 0 })
            {
                continue;
            }

            var paths = scope ?? ["."];
            var changed = ChangedPaths(repository.Directory).Where(p => paths.Contains(".") || paths.Any(d => p.StartsWith(d.TrimEnd('/') + "/", StringComparison.Ordinal))).ToList();
            var branch = GitHubTools.Git(repository.Directory, "branch", "--show-current").Output;
            var defaultBranch = DefaultBranch(repository.Directory);
            var unpushed = GitHubTools.Git(repository.Directory, "rev-list", "--count", "@{u}..HEAD") is { Ok: true } c && c.Output != "0";
            if (changed.Count == 0 && !unpushed)
            {
                continue;
            }

            if (!direct && branch == defaultBranch)
            {
                var name = branchName;
                for (var i = 2; GitHubTools.Git(repository.Directory, "rev-parse", "--verify", "--quiet", name).Ok; i++)
                {
                    name = $"{branchName}-{i}";
                }

                if (Step(progress, label, $"rama {name}", GitHubTools.Git(repository.Directory, "switch", "-c", name)) is false)
                {
                    continue;
                }

                branch = name;
            }

            if (changed.Count > 0)
            {
                GitHubTools.Git(repository.Directory, ["add", "-A", "--", .. paths]);
                if (Step(progress, label, $"commit ({changed.Count} archivo(s))", GitHubTools.Git(repository.Directory, "commit", "-m", message)) is false)
                {
                    continue;
                }
            }

            if (Step(progress, label, $"subido a {branch}", GitHubTools.Git(repository.Directory, "push", "-u", "origin", branch)) is false || direct)
            {
                continue;
            }

            var existing = GitHubTools.Gh(repository.Directory, "pr", "view", branch, "--json", "url,state", "--jq", "select(.state == \"OPEN\") | .url");
            if (existing.Ok && existing.Output.StartsWith("http", StringComparison.Ordinal))
            {
                progress($"  ✔ {label}: pull request actualizado {existing.Output}");
                created.Add((repository.Directory, existing.Output, label));
                continue;
            }

            var touched = repository.RelativeDirectory.Length == 0
                ? repository.Services.Where(s => changed.Any(p => p.StartsWith(s.RelativeDirectory.TrimEnd('/') + "/", StringComparison.Ordinal))).ToList()
                : [.. repository.Services];
            var body = $"{message}\n\n{(touched.Count > 0 ? $"Servicios: {string.Join(", ", touched.Select(s => s.Definition.Service.Name))}" : "Sistema (AppHost, gateway, configuración)")}" +
                       "\n\n_Creado con Stratum (stratum github save)._";
            var pr = GitHubTools.Gh(repository.Directory, "pr", "create", "--base", defaultBranch, "--head", branch, "--title", message, "--body", body);
            if (Step(progress, label, "pull request " + LastLine(pr.Output), pr) is not false)
            {
                created.Add((repository.Directory, LastLine(pr.Output), label));
            }
        }

        if (created.Count > 1)
        {
            // Each pull request lists the others: they go together (merge them together).
            foreach (var (directory, url, _) in created)
            {
                var others = string.Join("\n", created.Where(o => o.Url != url).Select(o => $"- {o.Label}: {o.Url}"));
                GitHubTools.Gh(directory, "pr", "edit", url, "--body",
                    $"{message}\n\nVa junto con (fusiónalos a la vez):\n{others}\n\n_Creado con Stratum (stratum github save)._");
            }

            progress($"  ✔ {created.Count} pull requests enlazados entre sí");
        }

        if (created.Count == 0 && !direct)
        {
            progress("  · No había cambios que subir.");
        }

        return [.. created.Select(c => c.Url)];
    }

    /// <summary>
    /// Brings each repository up to date: back to its main branch (when there's nothing unsaved), git pull, and the
    /// local branches of merged pull requests removed.
    /// </summary>
    public static void Update(string root, Action<string> progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        foreach (var repository in Repositories(root))
        {
            if (!Directory.Exists(Path.Combine(repository.Directory, ".git")))
            {
                continue;
            }

            var label = repository.Label;
            if (ChangedPaths(repository.Directory).Count > 0)
            {
                progress($"  · {label}: tiene cambios sin subir; no se toca (stratum github save)");
                continue;
            }

            var defaultBranch = DefaultBranch(repository.Directory);
            GitHubTools.Git(repository.Directory, "fetch", "--quiet", "--prune");
            if (GitHubTools.Git(repository.Directory, "branch", "--show-current").Output != defaultBranch
                && Step(progress, label, $"de vuelta a {defaultBranch}", GitHubTools.Git(repository.Directory, "switch", defaultBranch)) is false)
            {
                continue;
            }

            if (Step(progress, label, "al día", GitHubTools.Git(repository.Directory, "pull", "--ff-only")) is false)
            {
                continue;
            }

            var merged = GitHubTools.Git(repository.Directory, "branch", "--merged", defaultBranch, "--format", "%(refname:short)");
            var gone = GitHubTools.Git(repository.Directory, "branch", "--format", "%(refname:short) %(upstream:track)");
            var stale = merged.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Concat(gone.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.EndsWith("[gone]", StringComparison.Ordinal)).Select(l => l.Split(' ')[0]))
                .Where(b => b.StartsWith("stratum/", StringComparison.Ordinal)).Distinct().ToList();
            foreach (var branch in stale)
            {
                GitHubTools.Git(repository.Directory, "branch", "-D", branch);
            }

            if (stale.Count > 0)
            {
                progress($"  ✔ {label}: {stale.Count} rama(s) ya fusionada(s) borrada(s)");
            }
        }
    }

    /// <summary>Clones a published system: its repository and those of its services, each in its folder.</summary>
    public static string Clone(string repository, string? destination, Action<string> progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!RepositoryPattern().IsMatch(repository))
        {
            throw new StratumException($"'{repository}' no es un repositorio (usuario/nombre).");
        }

        var target = Path.GetFullPath(destination ?? repository.Split('/')[1]);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new StratumException($"{target} ya existe y no está vacía.");
        }

        var parent = Path.GetDirectoryName(target) ?? ".";
        Directory.CreateDirectory(parent);
        var cloned = GitHubTools.Gh(parent, "repo", "clone", repository, target);
        if (Step(progress, "sistema", $"{repository} en {target}", cloned) is false)
        {
            throw new StratumException($"No se pudo clonar {repository}: {cloned.Problem}");
        }

        if (GitHooks.Activate(target) is { } activated)
        {
            progress($"  {activated}");
        }

        foreach (var (relative, service) in WorkspaceFile.Load(target).GitHub?.Services ?? [])
        {
            var folder = Path.GetFullPath(Path.Combine(target, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(folder) ?? target);
            if (Step(progress, relative, $"{service} en {folder}", GitHubTools.Gh(target, "repo", "clone", service, folder)) is not false
                && GitHooks.Activate(folder) is { } inService)
            {
                progress($"  {inService}");
            }
        }

        return target;
    }

    /// <summary>
    /// The workflows of a repository for the whole system: one per service, run only when its folder changes (GitHub
    /// doesn't read the services' own .github folders), and one for the AppHost.
    /// </summary>
    public static IReadOnlyList<(string Path, string Content)> Workflows(string root, SystemRepository system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var workflows = new List<(string, string)>();
        var main = DefaultBranch(root);
        foreach (var service in system.Services.Where(s => s.Definition.Features.Ci))
        {
            var folder = service.RelativeDirectory.TrimEnd('/');
            var file = $".github/workflows/{service.ResourceName}.yml";
            var features = service.Definition.Features;
            var text = new StringBuilder()
                .AppendLine(GeneratedMarker)
                .AppendLine($"name: {service.ResourceName}")
                .AppendLine()
                .AppendLine("on:")
                .AppendLine("  push:")
                .AppendLine($"    branches: [{main}]")
                .AppendLine($"    paths: ['{folder}/**', '{file}']")
                .AppendLine("  pull_request:")
                .AppendLine($"    paths: ['{folder}/**', '{file}']")
                .AppendLine()
                .AppendLine("defaults:")
                .AppendLine("  run:")
                .AppendLine($"    working-directory: {folder}")
                .AppendLine()
                .AppendLine("jobs:")
                .AppendLine("  build:")
                .AppendLine("    runs-on: ubuntu-latest")
                .AppendLine("    steps:")
                .AppendLine("      - uses: actions/checkout@v4")
                .AppendLine()
                .AppendLine("      - uses: actions/setup-dotnet@v4")
                .AppendLine("        with:")
                .AppendLine($"          global-json-file: {folder}/global.json")
                .AppendLine()
                .AppendLine("      # The generated code is what the model (stratum.json) generates, with the Stratum version that generated it.")
                .AppendLine("      - name: Generated code (stratum verify)")
                .AppendLine("        run: |")
                .AppendLine("          dotnet tool install StratumKit.Cli --tool-path \"$RUNNER_TEMP/stratum\" --version \"$(jq -r .stratumVersion stratum.json)\"")
                .AppendLine("          \"$RUNNER_TEMP/stratum/stratum\" verify")
                .AppendLine()
                .AppendLine("      - name: Restore")
                .AppendLine("        run: dotnet restore")
                .AppendLine()
                .AppendLine("      - name: Build")
                .AppendLine("        run: dotnet build --no-restore -c Release");
            if (features.Tests)
            {
                text.AppendLine()
                    .AppendLine("      - name: Test")
                    .AppendLine("        run: dotnet test --no-build -c Release --collect:\"XPlat Code Coverage\"");
            }

            if (features.Docker)
            {
                text.AppendLine()
                    .AppendLine("      - name: Docker image")
                    .AppendLine($"        run: docker build -t {service.ResourceName}:${{{{ github.sha }}}} .");
            }

            workflows.Add((file, text.ToString()));
        }

        var appHost = Directory.Exists(root) ? Directory.EnumerateDirectories(root, "*.AppHost").Select(Path.GetFileName).FirstOrDefault() : null;
        if (appHost is not null && system.Services.Count > 0)
        {
            const string file = ".github/workflows/system.yml";
            workflows.Add((file, new StringBuilder()
                .AppendLine(GeneratedMarker)
                .AppendLine("name: system")
                .AppendLine()
                .AppendLine("# The AppHost (and the gateway) with every service: it builds when any of them changes.")
                .AppendLine("on:")
                .AppendLine("  push:")
                .AppendLine($"    branches: [{main}]")
                .AppendLine("  pull_request:")
                .AppendLine()
                .AppendLine("jobs:")
                .AppendLine("  build:")
                .AppendLine("    runs-on: ubuntu-latest")
                .AppendLine("    steps:")
                .AppendLine("      - uses: actions/checkout@v4")
                .AppendLine("        with:")
                .AppendLine("          fetch-depth: 0   # the base branch, to compare with what is deployed")
                .AppendLine()
                .AppendLine("      - uses: actions/setup-dotnet@v4")
                .AppendLine("        with:")
                .AppendLine("          dotnet-version: '10.0.x'")
                .AppendLine()
                .AppendLine("      # No change breaks the events another service listens to (each service's copy of the contract).")
                .AppendLine("      - name: Event contracts (stratum events check)")
                .AppendLine("        run: |")
                .AppendLine($"          version=$(jq -r .stratumVersion {string.Join(' ', system.Services.Select(s => s.RelativeDirectory.TrimEnd('/') + "/stratum.json"))} | sort -V | tail -1)")
                .AppendLine("          dotnet tool install StratumKit.Cli --tool-path \"$RUNNER_TEMP/stratum\" --version \"$version\"")
                .AppendLine("          \"$RUNNER_TEMP/stratum/stratum\" events check")
                .AppendLine()
                .AppendLine("      # The generated code, the rules of the architecture (stratum.rules.json), the contracts and each requirement with")
                .AppendLine("      # its test. The tests themselves run in each service's workflow. Stratum has it since 0.99.")
                .AppendLine("      - name: Verdict (stratum check)")
                .AppendLine("        run: |")
                .AppendLine("          if \"$RUNNER_TEMP/stratum/stratum\" check --help > /dev/null 2>&1; then \"$RUNNER_TEMP/stratum/stratum\" check; else echo \"This system was generated before 0.99: stratum upgrade\"; fi")
                .AppendLine()
                .AppendLine("      # On a pull request, against its base (what is deployed): the events still in the broker, the services of that")
                .AppendLine("      # version while the deploy rolls, and whether it still works on the migrated database (a rollback). It warns:")
                .AppendLine("      # removing in two releases (expand, then contract) is a decision, not an error.")
                .AppendLine("      - name: Compatibility with the base (stratum events check / migration check --against)")
                .AppendLine("        if: github.event_name == 'pull_request'")
                .AppendLine("        continue-on-error: true")
                .AppendLine("        env:")
                .AppendLine("          BASE: origin/${{ github.base_ref }}")
                .AppendLine("        run: |")
                .AppendLine("          status=0")
                .AppendLine("          \"$RUNNER_TEMP/stratum/stratum\" events check --against \"$BASE\" || status=1")
                .AppendLine("          \"$RUNNER_TEMP/stratum/stratum\" migration check --against \"$BASE\" || status=1")
                .AppendLine("          exit $status")
                .AppendLine()
                .AppendLine("      - name: Build the AppHost")
                .AppendLine($"        run: dotnet build {appHost} -c Release")
                .AppendLine()
                .Append(PlanJob($"$(jq -r .stratumVersion {string.Join(' ', system.Services.Select(s => s.RelativeDirectory.TrimEnd('/') + "/stratum.json"))} | sort -V | tail -1)"))
                .ToString()));
        }

        return workflows;
    }

    /// <summary>
    /// The job that comments the plan of the change on each pull request (stratum diff against its base): what changes
    /// in the models, what breaks, the missing migrations and who reviews. One comment, edited on each push.
    /// </summary>
    /// <param name="version">Shell expression with the Stratum version to install.</param>
    public static string PlanJob(string version) => new StringBuilder()
        .AppendLine("  # The plan of the change on the pull request: what it changes in the models, what breaks, who reviews.")
        .AppendLine("  plan:")
        .AppendLine("    if: github.event_name == 'pull_request'")
        .AppendLine("    runs-on: ubuntu-latest")
        .AppendLine("    permissions:")
        .AppendLine("      contents: read")
        .AppendLine("      pull-requests: write")
        .AppendLine("    steps:")
        .AppendLine("      - uses: actions/checkout@v4")
        .AppendLine("        with:")
        .AppendLine("          fetch-depth: 0")
        .AppendLine()
        .AppendLine("      - uses: actions/setup-dotnet@v4")
        .AppendLine("        with:")
        .AppendLine("          dotnet-version: '10.0.x'")
        .AppendLine()
        .AppendLine("      - name: Plan of the change (stratum diff)")
        .AppendLine("        continue-on-error: true   # a fork's pull request can't comment")
        .AppendLine("        env:")
        .AppendLine("          GH_TOKEN: ${{ github.token }}")
        .AppendLine("          PR: ${{ github.event.pull_request.number }}")
        .AppendLine("          BASE: origin/${{ github.base_ref }}")
        .AppendLine("        run: |")
        .AppendLine($"          dotnet tool install StratumKit.Cli --tool-path \"$RUNNER_TEMP/stratum\" --version \"{version}\"")
        .AppendLine("          \"$RUNNER_TEMP/stratum/stratum\" diff --base \"$BASE\" --markdown > \"$RUNNER_TEMP/plan.md\"")
        .AppendLine("          { \"$RUNNER_TEMP/stratum/stratum\" check --help > /dev/null 2>&1 && \"$RUNNER_TEMP/stratum/stratum\" check --markdown > \"$RUNNER_TEMP/check.md\"; } || true   # its code says if it's ready; here it's only told")
        .AppendLine("          if [ -s \"$RUNNER_TEMP/check.md\" ]; then { echo; cat \"$RUNNER_TEMP/check.md\"; } >> \"$RUNNER_TEMP/plan.md\"; fi")
        .AppendLine("          cat \"$RUNNER_TEMP/plan.md\" >> \"$GITHUB_STEP_SUMMARY\"")
        .AppendLine("          gh pr comment \"$PR\" --edit-last --body-file \"$RUNNER_TEMP/plan.md\" 2>/dev/null || gh pr comment \"$PR\" --body-file \"$RUNNER_TEMP/plan.md\"")
        .ToString();

    /// <summary>
    /// The files of the system's repository that depend on the layout: the workflows (one repository) or the
    /// .gitignore block that leaves out the services with their own repository.
    /// </summary>
    private static void PrepareSystemFiles(string root, GitHubSettings settings, IReadOnlyList<SystemRepository> repositories)
    {
        if (!settings.ManagesFiles)
        {
            ContinuousDeploy.Refresh(root, settings);   // only the deployment, if you turned it on
            return;   // a repository that already existed: Stratum only uses it
        }

        var system = repositories[0];
        var folder = Path.Combine(root, ".github", "workflows");
        var wanted = settings.Layout == GitHubLayouts.System ? Workflows(root, system).Concat(ContinuousDeploy.Files(root, settings)).ToList() : [];
        foreach (var (path, content) in wanted)
        {
            var file = Path.Combine(root, path);
            if (File.Exists(file) && !File.ReadAllText(file).StartsWith(GeneratedMarker, StringComparison.Ordinal) && !(path == ContinuousDeploy.ScriptPath && File.ReadAllText(file).Contains("# Generated by Stratum", StringComparison.Ordinal)))
            {
                continue;   // yours
            }

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (!File.Exists(file) || File.ReadAllText(file) != content)
            {
                File.WriteAllText(file, content);
            }
        }

        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.yml"))
            {
                var relative = ".github/workflows/" + Path.GetFileName(file);
                if (!wanted.Any(w => w.Path == relative) && File.ReadAllText(file).StartsWith(GeneratedMarker, StringComparison.Ordinal))
                {
                    File.Delete(file);   // a service that's gone (or got its own repository)
                }
            }
        }

        // The services with their own repository stay out of the system's.
        var own = repositories.Skip(1).Where(r => WorkspaceFile.IsInside(root, r.Directory)).Select(r => "/" + r.RelativeDirectory.TrimEnd('/') + "/").ToList();
        var ignore = Path.Combine(root, ".gitignore");
        var text = File.Exists(ignore) ? File.ReadAllText(ignore) : string.Empty;
        var start = text.IndexOf(IgnoreStart, StringComparison.Ordinal);
        if (start >= 0)
        {
            var end = text.IndexOf(IgnoreEnd, start, StringComparison.Ordinal);
            text = text[..start] + (end >= 0 ? text[(end + IgnoreEnd.Length)..].TrimStart('\r', '\n') : string.Empty);
        }

        if (own.Count > 0)
        {
            text = text.TrimEnd() + (text.Length > 0 ? "\n\n" : string.Empty) + IgnoreStart + "\n" + string.Join("\n", own) + "\n" + IgnoreEnd + "\n";
        }

        if (text.Length > 0 && (!File.Exists(ignore) || File.ReadAllText(ignore) != text))
        {
            File.WriteAllText(ignore, text);
        }
    }

    /// <summary>A .gitignore for a repository that has none (the system's root): what .NET and the IDEs leave behind.</summary>
    private static void EnsureGitIgnore(string directory)
    {
        var path = Path.Combine(directory, ".gitignore");
        var text = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        var missing = new[] { "bin/", "obj/", ".vs/", ".idea/", "*.user", "TestResults/", "artifacts/", "appsettings.Local.json" }
            .Where(line => !text.Split('\n').Any(l => l.Trim() == line)).ToList();
        if (missing.Count > 0 && !text.Contains("bin/", StringComparison.Ordinal))
        {
            File.WriteAllText(path, string.Join("\n", missing) + "\n" + (text.Length > 0 ? "\n" + text : string.Empty));
        }
    }

    /// <summary>
    /// The main branch of a repository: GitHub's, if this clone knows it; otherwise main or master, whichever there is (a
    /// repository that started with "git init" and "git push" doesn't know it).
    /// </summary>
    public static string DefaultBranch(string directory)
    {
        var head = GitHubTools.Git(directory, "symbolic-ref", "--short", "refs/remotes/origin/HEAD");
        if (head.Ok && head.Output.StartsWith("origin/", StringComparison.Ordinal))
        {
            return head.Output["origin/".Length..];
        }

        foreach (var reference in new[] { "refs/remotes/origin/main", "refs/remotes/origin/master", "refs/heads/main", "refs/heads/master" })
        {
            if (GitHubTools.Git(directory, "show-ref", "--verify", "--quiet", reference).Ok)
            {
                return reference[(reference.LastIndexOf('/') + 1)..];
            }
        }

        return "main";
    }

    /// <summary>The paths with changes (staged or not, new files included), relative to the repository.</summary>
    private static List<string> ChangedPaths(string directory)
    {
        var status = GitHubTools.Git(directory, "status", "--porcelain=v1", "-uall");
        return !status.Ok ? [] : [.. status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Length > 3).Select(l => l[3..].Split(" -> ")[^1].Trim('"'))];
    }

    private static List<PullRequestInfo> PullRequests(string directory, List<string> notes)
    {
        var list = GitHubTools.Gh(directory, "pr", "list", "--state", "open", "--json", "number,title,headRefName,url");
        if (!list.Ok)
        {
            notes.Add("no se pudieron leer sus pull requests: " + list.Problem);
            return [];
        }

        using var json = JsonDocument.Parse(list.Output.Length == 0 ? "[]" : list.Output);
        return [.. json.RootElement.EnumerateArray().Select(p => new PullRequestInfo(
            p.GetProperty("number").GetInt32(), p.GetProperty("title").GetString() ?? string.Empty,
            p.GetProperty("headRefName").GetString() ?? string.Empty, p.GetProperty("url").GetString() ?? string.Empty))];
    }

    private static List<CiRun> Runs(string directory, List<string> notes)
    {
        var list = GitHubTools.Gh(directory, "run", "list", "--limit", "30", "--json", "workflowName,status,conclusion,headBranch,url");
        if (!list.Ok)
        {
            notes.Add("no se pudo leer su CI: " + list.Problem);
            return [];
        }

        using var json = JsonDocument.Parse(list.Output.Length == 0 ? "[]" : list.Output);
        return [.. json.RootElement.EnumerateArray().Select(r => new CiRun(
            r.GetProperty("workflowName").GetString() ?? string.Empty, r.GetProperty("status").GetString() ?? string.Empty,
            r.TryGetProperty("conclusion", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } s ? s : null,
            r.GetProperty("headBranch").GetString() ?? string.Empty, r.GetProperty("url").GetString() ?? string.Empty))];
    }

    /// <summary>Writes the step's outcome; false when it failed.</summary>
    private static bool Step(Action<string> progress, string label, string done, ToolResult result)
    {
        progress(result.Ok ? $"  ✔ {label}: {done}" : $"  ✕ {label}: {result.Problem}");
        return result.Ok;
    }

    private static string RepositoryName(string name) =>
        Regex.Replace(ServiceName.ToKebab(name), "[^a-z0-9._-]", "-").Trim('-') is { Length: > 0 } r ? r : "sistema";

    private static string Slug(string message)
    {
        var slug = Regex.Replace(message.ToLowerInvariant().Normalize(NormalizationForm.FormD), @"\p{Mn}", string.Empty);
        slug = Regex.Replace(slug, "[^a-z0-9]+", "-").Trim('-');
        return (slug.Length > 40 ? slug[..40].TrimEnd('-') : slug) is { Length: > 0 } s ? s : "cambios";
    }

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    private static string LastLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? string.Empty;

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$")]
    private static partial Regex OwnerPattern();

    [GeneratedRegex("^[A-Za-z0-9-]{1,39}/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepositoryPattern();
}
