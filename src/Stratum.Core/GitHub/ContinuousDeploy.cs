using System.Text;
using System.Text.Json;
using Stratum.Core.Generation;

namespace Stratum.Core.GitHub;

/// <summary>A step to have the system deployed from GitHub, and whether it's done (null: it can't be known from here).</summary>
public sealed record DeployStep(string Key, bool? Done, string Text);

/// <summary>A deployment, as GitHub tells it.</summary>
public sealed record DeployRun(long Id, string State, string Title, string Commit, DateTimeOffset Started, string Url);

/// <summary>
/// The system deployed to a Linux server from GitHub (0.98, optional): .github/workflows/deploy.yml runs the tests, sends
/// the code over SSH and .github/deploy/server.sh runs "aspire deploy" there, checks that it works and goes back to the
/// version there was if it doesn't. It's the same deployment as by hand on the server (stratum deploy add docker).
/// Stratum never sees the key or the server's passwords: the key is a secret of the repository, put there by you.
/// </summary>
public static class ContinuousDeploy
{
    public const string WorkflowPath = ".github/workflows/deploy.yml";
    public const string ScriptPath = ".github/deploy/server.sh";

    /// <summary>With the backups on ("stratum deploy backups on"): looks at them every morning, so GitHub writes to you if they fail.</summary>
    public const string BackupsPath = ".github/workflows/backups.yml";

    private const string VersionTitle = "Versión ";

    public const string KeySecret = "DEPLOY_SSH_KEY";

    /// <summary>What the workflow reads from the repository's variables: none of it is secret.</summary>
    public static IReadOnlyList<string> Variables { get; } = ["DEPLOY_HOST", "DEPLOY_USER", "DEPLOY_KNOWN_HOSTS"];

    /// <summary>Whether it's on, and if it deploys by itself with each change of main (otherwise, only when asked).</summary>
    public static bool? Auto(string root) => WorkspaceFile.Load(Path.GetFullPath(root)).GitHub?.Deploy?.Auto;

    /// <summary>What can be known without asking GitHub.</summary>
    public static IReadOnlyList<DeployStep> Steps(string root)
    {
        var full = Path.GetFullPath(root);
        var name = AspireGenerator.DefaultSystemName(full);
        var docker = AspireGenerator.Deploy(full, name).Contains(AspireGenerator.DeployDocker);
        var url = AspireGenerator.PublicUrl(full, name);
        var settings = WorkspaceFile.Load(full).GitHub;
        return
        [
            new("target", docker, "El sistema se despliega con Docker (stratum deploy add docker)"),
            new("url", url is not null, url is null ? "Dirección pública del servidor (stratum deploy url https://…)" : $"Dirección pública: {url}"),
            new("github", settings is { Repository.Length: > 0 } && Problem(full, settings) is null, "El sistema entero está en un repositorio de GitHub (stratum github)"),
            Uploaded(full) is false
                ? new("upload", false, $"El workflow de despliegue está en tu equipo, pero no en la rama {GitHubManager.DefaultBranch(full)} de GitHub: súbelo (stratum github save)")
                : new("workflow", File.Exists(Path.Combine(full, WorkflowPath)), $"El workflow de despliegue ({WorkflowPath})"),
        ];
    }

    /// <summary>
    /// Whether the workflow is in GitHub's main branch, as this clone knows it (no connection): GitHub only runs what's there.
    /// Null if there's no workflow yet, or nothing of that branch is known here.
    /// </summary>
    public static bool? Uploaded(string root)
    {
        var full = Path.GetFullPath(root);
        var branch = "origin/" + GitHubManager.DefaultBranch(full);
        return !File.Exists(Path.Combine(full, WorkflowPath)) || !GitHubTools.Git(full, "rev-parse", "--verify", "--quiet", branch).Ok ? null
            : GitHubTools.Git(full, "cat-file", "-e", $"{branch}:./{WorkflowPath}").Ok;
    }

    /// <summary>If the workflow doesn't seem to be there, asks GitHub: a pull request merged on its page isn't known here until then.</summary>
    public static void Update(string root)
    {
        if (Uploaded(root) == false)
        {
            GitHubTools.Run(GitHubTools.GitExecutable, Path.GetFullPath(root), ["fetch", "--quiet", "origin", GitHubManager.DefaultBranch(root)], null, TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>Turns it on (or changes when it deploys): writes the workflow and the server's script. They go up with the next save.</summary>
    public static IReadOnlyList<string> Enable(string root, bool auto)
    {
        var full = Path.GetFullPath(root);
        var settings = WorkspaceFile.Load(full).GitHub;
        if (Problem(full, settings) is { } problem)
        {
            throw new StratumException(problem);
        }

        if (!AspireGenerator.Deploy(full, AspireGenerator.DefaultSystemName(full)).Contains(AspireGenerator.DeployDocker))
        {
            throw new StratumException("El sistema no se despliega con Docker todavía: stratum deploy add docker --public-url https://<nombre> (en el Studio, Ejecutar › Despliegue).");
        }

        settings!.Deploy = new DeploySettings { Auto = auto };
        WorkspaceFile.SaveGitHub(full, settings);
        return Refresh(full, settings);
    }

    /// <summary>Writes its files if they aren't as they should be: yours (without Stratum's mark) stay.</summary>
    internal static IReadOnlyList<string> Refresh(string full, GitHubSettings settings)
    {
        var written = new List<string>();
        var files = Files(full, settings);
        if (files.Count > 0 && !files.Any(f => f.Path == BackupsPath) && Path.Combine(full, BackupsPath) is var watch && File.Exists(watch) && IsStratums(File.ReadAllText(watch)))
        {
            File.Delete(watch);   // no backups any more
            written.Add(BackupsPath);
        }

        foreach (var (path, content) in files)
        {
            var file = Path.Combine(full, path);
            var current = File.Exists(file) ? File.ReadAllText(file) : null;
            if (current is not null && !IsStratums(current))
            {
                continue;   // yours
            }

            if (current != content)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, content);
                written.Add(path);
            }
        }

        return written;
    }

    /// <summary>Turns it off: takes its files away (if they're still Stratum's). The server stays as it is.</summary>
    public static IReadOnlyList<string> Disable(string root)
    {
        var full = Path.GetFullPath(root);
        if (WorkspaceFile.Load(full).GitHub is { } settings)
        {
            settings.Deploy = null;
            WorkspaceFile.SaveGitHub(full, settings);
        }

        var removed = new List<string>();
        foreach (var path in new[] { WorkflowPath, ScriptPath, BackupsPath })
        {
            var file = Path.Combine(full, path);
            if (File.Exists(file) && IsStratums(File.ReadAllText(file)))
            {
                File.Delete(file);
                removed.Add(path);
            }
        }

        return removed;
    }

    /// <summary>Its files, or none if it's off.</summary>
    internal static IReadOnlyList<(string Path, string Content)> Files(string root, GitHubSettings? settings)
    {
        if (settings?.Deploy is not { } deploy || Problem(root, settings) is not null
            || Directory.EnumerateDirectories(root, "*.AppHost").Select(Path.GetFileName).FirstOrDefault() is not { } appHost)
        {
            return [];
        }

        var system = appHost[..^".AppHost".Length];
        var tests = AspireGenerator.Discover(root, 3).Where(s => s.Definition.Features.Tests).Select(s => s.RelativeDirectory.TrimEnd('/')).ToList();
        return
        [
            (WorkflowPath, Workflow(system, appHost, AspireGenerator.PublicUrl(root, system), tests, deploy.Auto, GitHubManager.DefaultBranch(root))),
            (ScriptPath, Script()),
            .. ServerBackups.Of(root, system) is null ? Array.Empty<(string, string)>() : [(BackupsPath, BackupsWorkflow())],
        ];
    }

    /// <summary>The names of the secrets and variables the repository has (never their values), or null if GitHub can't be asked.</summary>
    public static IReadOnlySet<string>? Configured(string root)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kind in new[] { "secret", "variable" })
        {
            var list = GitHubTools.GhQuick(root, kind, "list", "--json", "name", "--jq", ".[].name");
            if (!list.Ok)
            {
                return null;
            }

            names.UnionWith(list.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return names;
    }

    /// <summary>The last deployments, or null if GitHub can't be asked (or it doesn't have the workflow yet).</summary>
    public static IReadOnlyList<DeployRun>? Runs(string root)
    {
        var list = GitHubTools.GhQuick(root, "run", "list", "--workflow", "deploy.yml", "--limit", "10", "--json", "databaseId,status,conclusion,displayTitle,headSha,createdAt,url");
        if (!list.Ok)
        {
            return null;
        }

        using var json = JsonDocument.Parse(list.Output.Length == 0 ? "[]" : list.Output);
        string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
        // Asked for a version, GitHub's commit is the one of main: the version is in the title.
        string Version(JsonElement e) => Text(e, "displayTitle") is var title && title.StartsWith(VersionTitle, StringComparison.Ordinal) ? title[VersionTitle.Length..] : Text(e, "headSha");
        return
        [
            .. json.RootElement.EnumerateArray().Select(r => new DeployRun(
                r.GetProperty("databaseId").GetInt64(), new CiRun("deploy", Text(r, "status"), Text(r, "conclusion"), string.Empty, string.Empty).State,
                Text(r, "displayTitle"), Version(r), r.GetProperty("createdAt").GetDateTimeOffset(), Text(r, "url"))),
        ];
    }

    /// <summary>Asks GitHub to deploy: main as it is there, or a version (a commit or a tag).</summary>
    public static void Launch(string root, string? version = null)
    {
        var run = version is { Length: > 0 }
            ? GitHubTools.Gh(root, "workflow", "run", "deploy.yml", "-f", $"version={version}")
            : GitHubTools.Gh(root, "workflow", "run", "deploy.yml");
        if (!run.Ok)
        {
            throw new StratumException($"GitHub no ha aceptado el despliegue: {run.Problem} ¿Está ya {WorkflowPath} en la rama principal?");
        }
    }

    /// <summary>What to do once, on the server and here, with the commands ready to copy (PowerShell). Nothing secret goes through Stratum.</summary>
    public static IReadOnlyList<(string Title, string Note, string Commands)> Guide(string root)
    {
        var full = Path.GetFullPath(root);
        var system = AspireGenerator.DefaultSystemName(full);
        var key = GitHubManager.RepositoryKey(system) + "-deploy";
        var node = Directory.EnumerateDirectories(full, "*.Backoffice").Any()
            ? "\ncurl -fsSL https://deb.nodesource.com/setup_22.x | sudo -E bash - && sudo apt -y install nodejs" : string.Empty;
        return
        [
            ("En el servidor: prepáralo",
             "En el servidor (Ubuntu o Debian), con tu usuario de siempre. Pega las líneas de una en una y sáltate las de lo que ya tengas. Los puertos 80 y 443 tienen que estar libres: los usa Caddy, así que si ya hay otra web en ese servidor, no sigas: chocarían. La última línea pone la contraseña del usuario nuevo. Quien puede usar Docker puede administrar el servidor: por eso el usuario es solo para esto.",
             """
             sudo ss -ltnp '( sport = :80 or sport = :443 )'
             sudo apt update && sudo apt -y install curl libicu-dev
             curl -fsSL https://get.docker.com | sudo sh
             sudo ufw allow 80/tcp && sudo ufw allow 443/tcp
             sudo useradd -m -s /bin/bash -G docker stratum
             sudo -iu stratum bash -c 'curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0'
             sudo -iu stratum bash -c 'curl -sSL https://aspire.dev/install.sh | bash'
             """ + node + "\nsudo passwd stratum"),
            ("En tu equipo: crea la llave con la que entrará GitHub",
             "En tu equipo, en PowerShell. Es una llave nueva, solo para desplegar. Cuando pregunte la passphrase, pulsa Intro dos veces: GitHub no podría escribirla. Cambia SERVIDOR por su IP o su nombre. La última línea tiene que enseñar la tabla de contenedores (vacía, si no hay ninguno) sin pedir contraseña.",
             $$"""
             $servidor = "SERVIDOR"
             ssh-keygen -t ed25519 -f "$HOME\.ssh\{{key}}" -C "{{key}}"
             Get-Content "$HOME\.ssh\{{key}}.pub" | ssh "stratum@$servidor" "umask 077; mkdir -p ~/.ssh; tr -d '\r' >> ~/.ssh/authorized_keys"
             ssh -i "$HOME\.ssh\{{key}}" -o IdentitiesOnly=yes "stratum@$servidor" "docker ps"
             """),
            ("En tu equipo: guarda la llave en GitHub",
             "En la misma ventana de PowerShell. La llave va directa de tu equipo a los secretos del repositorio: Stratum no la ve. No la pegues en ningún chat. La última línea le dice a GitHub cómo reconocer tu servidor (la identidad que ya conoce tu equipo), para que no entre en otro que se haga pasar por él. Si tu SSH no usa el puerto 22, guarda también DEPLOY_PORT.",
             $$"""
             cd "{{full}}"
             Get-Content -Raw "$HOME\.ssh\{{key}}" | gh secret set {{KeySecret}}
             gh variable set DEPLOY_HOST --body $servidor
             gh variable set DEPLOY_USER --body "stratum"
             gh variable set DEPLOY_KNOWN_HOSTS --body ((ssh-keygen -F $servidor) -join "`n")
             """),
        ];
    }

    private static bool IsStratums(string text) =>
        text.StartsWith(GitHubManager.GeneratedMarker, StringComparison.Ordinal) || text.Contains("# Generated by Stratum (stratum deploy github on)", StringComparison.Ordinal);

    // Why the whole system can't be deployed from one repository.
    private static string? Problem(string root, GitHubSettings? settings) =>
        settings is not { Repository.Length: > 0 } ? "El sistema no está en GitHub todavía: publícalo antes (stratum github publish, o la pantalla GitHub del Studio)."
        : settings.Layout != GitHubLayouts.System || GitHubManager.Repositories(root, settings).Count > 1
            ? "Para desplegar desde GitHub, el sistema entero tiene que estar en un solo repositorio, y este tiene servicios en el suyo propio. Despliega a mano en el servidor (stratum deploy)."
        : null;

    private static string Script()
    {
        using var stream = typeof(ContinuousDeploy).Assembly.GetManifestResourceStream("github/deploy-server.sh")
            ?? throw new InvalidOperationException("github/deploy-server.sh is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);   // bash doesn't take \r
    }

    // The key and the server's identity, for "ssh server". Its variables: HOST, SSH_USER and PORT.
    private const string Connection =
        "      - name: Preparar la conexión\n        env:\n          KEY: ${{ secrets.DEPLOY_SSH_KEY }}\n          KNOWN: ${{ vars.DEPLOY_KNOWN_HOSTS }}\n        run: |\n"
        + "          for name in HOST SSH_USER KEY KNOWN; do\n"
        + "            [[ -n \"${!name}\" ]] || { echo \"::error::Falta configurar el servidor en GitHub ($name): sigue los pasos de «stratum deploy github».\"; exit 1; }\n"
        + "          done\n"
        + "          umask 077; mkdir -p ~/.ssh\n"
        + "          printf '%s\\n' \"$KEY\" | tr -d '\\r' > ~/.ssh/deploy\n"
        + "          printf '%s\\n' \"$KNOWN\" | tr -d '\\r' > ~/.ssh/known_hosts\n"
        + "          printf 'Host server\\n  HostName %s\\n  User %s\\n  Port %s\\n  IdentityFile ~/.ssh/deploy\\n  IdentitiesOnly yes\\n  StrictHostKeyChecking yes\\n  ServerAliveInterval 30\\n' \"$HOST\" \"$SSH_USER\" \"$PORT\" > ~/.ssh/config\n\n";

    // Every morning, after the night's backup: if it's missing or failed, the run fails and GitHub writes to you.
    private static string BackupsWorkflow() =>
        $"{GitHubManager.GeneratedMarker}\n"
        + "name: backups\n\n"
        + "# The night's backup (03:00 UTC), looked at every morning: if it isn't there or it failed, this fails and GitHub writes to you.\n"
        + "on:\n  schedule:\n    - cron: '23 6 * * *'\n  workflow_dispatch:\n\n"
        + "permissions:\n  contents: read\n\n"
        + "jobs:\n  backups:\n    runs-on: ubuntu-latest\n    timeout-minutes: 10\n    env:\n"
        + "      HOST: ${{ vars.DEPLOY_HOST }}\n      SSH_USER: ${{ vars.DEPLOY_USER }}\n      PORT: ${{ vars.DEPLOY_PORT || '22' }}\n    steps:\n"
        + Connection
        + "      - name: Mirar las copias de seguridad\n        run: |\n          set -o pipefail\n"
        + "          ssh server 'bash -s' <<'SERVER' | tee -a \"$GITHUB_STEP_SUMMARY\"\n"
        + "          found=\"$(docker ps -aq --filter label=com.docker.compose.service=backups | head -n 1)\"\n"
        + "          if [[ -z \"$found\" ]]; then echo 'Las copias de seguridad todavía no están en el servidor: llegan con el próximo despliegue.'; exit 0; fi\n"
        + "          docker exec \"$found\" backup status\n"
        + "          SERVER\n\n"
        + "      - name: Borrar la llave\n        if: always()\n        run: rm -rf ~/.ssh\n";

    private static string Workflow(string system, string appHost, string? url, IReadOnlyList<string> tests, bool auto, string main)
    {
        var text = new StringBuilder()
            .Append(GitHubManager.GeneratedMarker).Append('\n')
            .Append("name: deploy\n")
            .Append($"run-name: ${{{{ inputs.version && format('{VersionTitle}{{0}}', inputs.version) || '' }}}}   # empty: the commit's message\n\n")
            .Append(auto ? $"# Each change of {main}, and when asked (Actions, or «Desplegar ahora» in the Studio).\n" : "# Only when asked (Actions, or «Desplegar ahora» in the Studio).\n")
            .Append("on:\n");
        if (auto)
        {
            text.Append($"  push:\n    branches: [{main}]\n    paths-ignore: ['docs/**', '**.md']\n");
        }

        text.Append("  workflow_dispatch:\n    inputs:\n      version:\n        description: Commit o etiqueta que se despliega (vacío, lo último)\n        required: false\n        default: ''\n\n")
            .Append("permissions:\n  contents: read\n\n")
            .Append("# One at a time, and never cut halfway.\nconcurrency:\n  group: deploy\n  cancel-in-progress: false\n\n")
            .Append("jobs:\n  test:\n    runs-on: ubuntu-latest\n    timeout-minutes: 30\n    steps:\n")
            .Append("      - uses: actions/checkout@v4\n        with:\n          ref: ${{ inputs.version || github.sha }}\n")
            .Append("      - uses: actions/setup-dotnet@v4\n        with:\n          dotnet-version: '10.0.x'\n");
        foreach (var folder in tests)
        {
            text.Append($"      - name: Tests de {folder}\n        run: if [[ -d '{folder}' ]]; then cd '{folder}' && dotnet test -c Release; fi   # an old version may not have it\n");
        }

        text.Append($"      - name: Compilar el AppHost\n        run: dotnet build {appHost} -c Release\n\n")
            .Append("  deploy:\n    needs: test\n    runs-on: ubuntu-latest\n    timeout-minutes: 90\n    env:\n")
            .Append($"      SYSTEM: {system}\n      APPHOST: {appHost}\n      PUBLIC_URL: '{url}'\n")
            .Append("      HOST: ${{ vars.DEPLOY_HOST }}\n      SSH_USER: ${{ vars.DEPLOY_USER }}\n      PORT: ${{ vars.DEPLOY_PORT || '22' }}\n    steps:\n")
            .Append("      # The version, and apart the script of now: an old version may not have it.\n")
            .Append("      - uses: actions/checkout@v4\n        with:\n          ref: ${{ inputs.version || github.sha }}\n          path: version\n")
            .Append("      - uses: actions/checkout@v4\n        with:\n          path: tools\n          sparse-checkout: .github/deploy\n\n")
            .Append(Connection)
            .Append("      - name: Enviar el código\n        working-directory: version\n        run: |\n")
            .Append("          version=\"$(git rev-parse --short=12 HEAD)\"\n          echo \"VERSION=$version\" >> \"$GITHUB_ENV\"\n")
            .Append("          git archive --format=tar.gz HEAD | ssh server \"mkdir -p ~/stratum/$SYSTEM/versions && cat > ~/stratum/$SYSTEM/versions/$version.tar.gz\"\n\n")
            .Append("      - name: Desplegar, comprobar y, si falla, volver atrás\n")
            .Append("        run: tr -d '\\r' < tools/.github/deploy/server.sh | ssh server \"bash -s -- '$SYSTEM' '$APPHOST' '$VERSION' '$PUBLIC_URL'\"\n\n")
            .Append("      - name: Borrar la llave\n        if: always()\n        run: rm -rf ~/.ssh\n");
        return text.ToString();
    }
}
