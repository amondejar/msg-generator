namespace Stratum.Core.GitHub;

/// <summary>
/// The git hooks of a system (0.83), versioned in its .githooks folder: git merges stratum.json and the generated code
/// line by line, and a merge or a rebase without conflicts can leave them not matching (it reached the CI before).
/// After a merge, a pull or a rebase they regenerate what doesn't match (stratum verify --fix); before a push they stop
/// it if the generated code isn't its models'. Without stratum installed they do nothing.
/// </summary>
public static class GitHooks
{
    public const string Folder = ".githooks";

    /// <summary>The line that marks a hook as Stratum's (it rewrites those, never one of yours).</summary>
    public const string Marker = "# stratum-hook";

    private const string Regenerate = """
        command -v stratum >/dev/null 2>&1 || exit 0
        out=$(stratum verify 2>&1)
        case $? in
          0|2) exit 0 ;;   # it matches, or it was generated with another Stratum version (the CI checks that one)
        esac
        if printf '%s' "$out" | grep -q "editado a mano"; then
          printf '%s\n' "$out"
          echo "Stratum: tras $WHAT, hay archivos generados editados a mano: llévalo a las clases partial y ejecuta stratum verify --fix."
          exit 0
        fi
        echo "Stratum: tras $WHAT, el código generado no corresponde al modelo fusionado. Lo regenero (stratum verify --fix):"
        stratum verify --fix
        echo "Stratum: revisa los cambios y haz commit (git add -A && git commit)."
        exit 0
        """;

    /// <summary>The hooks, by file name: what each one does after or before which git command.</summary>
    public static IReadOnlyDictionary<string, string> Scripts { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["post-merge"] = $"""
            #!/bin/sh
            {Marker}: after a merge or a pull, the generated code comes from the merged models (stratum github hooks).
            WHAT="la fusión"
            {Regenerate}

            """,
        ["post-rewrite"] = $"""
            #!/bin/sh
            {Marker}: after a rebase, the generated code comes from the models (stratum github hooks).
            [ "$1" = "rebase" ] || exit 0
            WHAT="el rebase"
            {Regenerate}

            """,
        ["pre-push"] = $"""
            #!/bin/sh
            {Marker}: before a push, the generated code is its models' (what the CI checks first; stratum github hooks).
            command -v stratum >/dev/null 2>&1 || exit 0
            out=$(stratum verify 2>&1)
            case $? in
              0|2) exit 0 ;;
            esac
            printf '%s\n' "$out"
            echo "Stratum: paro el push: el código generado no corresponde al modelo y el CI fallaría."
            echo "  Arréglalo con stratum verify --fix y haz commit. Para subir igualmente: git push --no-verify"
            exit 1

            """,
    };

    /// <summary>
    /// Writes the hooks in the repository's .githooks (staged, executable) and points git to them (core.hooksPath, a
    /// setting of this clone). It doesn't touch hooks of yours: another core.hooksPath, or a file of yours with that name.
    /// </summary>
    /// <returns>What was done, a line each.</returns>
    public static IReadOnlyList<string> Install(string path)
    {
        var top = GitHubTools.Git(Path.GetFullPath(path), "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            throw new StratumException($"'{Path.GetFullPath(path)}' no está en un repositorio de git.");
        }

        var repository = top.Output.Trim();
        var done = new List<string>();
        var current = GitHubTools.Git(repository, "config", "--get", "core.hooksPath");
        if (current.Ok && current.Output.Trim() is { Length: > 0 } other && other.TrimEnd('/') != Folder)
        {
            done.Add($"· Este repositorio ya usa sus propios hooks (core.hooksPath = {other}): no lo cambio. " +
                     $"Para tener los de Stratum, copia los de {Folder}/ a los tuyos.");
        }

        var folder = Path.Combine(repository, Folder);
        Directory.CreateDirectory(folder);
        foreach (var (name, script) in Scripts)
        {
            var file = Path.Combine(folder, name);
            if (File.Exists(file) && !File.ReadAllText(file).Contains(Marker, StringComparison.Ordinal))
            {
                done.Add($"· {Folder}/{name} es tuyo: no lo toco.");
                continue;
            }

            File.WriteAllText(file, script.Replace("\r\n", "\n", StringComparison.Ordinal));   // sh: LF, also on Windows
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            // Executable in git too, so a clone on Linux or macOS runs it (Windows doesn't keep the bit).
            GitHubTools.Git(repository, "add", "--chmod=+x", "--", $"{Folder}/{name}");
            done.Add($"✔ {Folder}/{name}");
        }

        if (!current.Ok || current.Output.Trim().TrimEnd('/') == Folder)
        {
            var set = GitHubTools.Git(repository, "config", "core.hooksPath", Folder);
            done.Add(set.Ok
                ? $"✔ git usa {Folder} (core.hooksPath): tras un merge, pull o rebase regenera lo que no corresponde; antes de un push, lo comprueba"
                : $"✕ No pude configurar core.hooksPath: {set.Problem}");
        }

        return done;
    }

    /// <summary>
    /// In a fresh clone of a repository that has Stratum's hooks: points git to them (core.hooksPath is a setting of each
    /// clone, it doesn't travel). Changes no file. Null when the repository has none, or uses other hooks.
    /// </summary>
    public static string? Activate(string path)
    {
        var top = GitHubTools.Git(Path.GetFullPath(path), "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            return null;
        }

        var repository = top.Output.Trim();
        var ours = Scripts.Keys.Any(name => Path.Combine(repository, Folder, name) is var file && File.Exists(file)
                                            && File.ReadAllText(file).Contains(Marker, StringComparison.Ordinal));
        if (!ours || GitHubTools.Git(repository, "config", "--get", "core.hooksPath").Ok)
        {
            return null;
        }

        return GitHubTools.Git(repository, "config", "core.hooksPath", Folder).Ok
            ? $"✔ git usa los hooks de Stratum ({Folder}): tras un merge, pull o rebase regenera lo que no corresponde al modelo"
            : null;
    }

    /// <summary>Stops using the hooks in this clone (the files stay, versioned).</summary>
    public static bool Uninstall(string path)
    {
        var top = GitHubTools.Git(Path.GetFullPath(path), "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            return false;
        }

        var current = GitHubTools.Git(top.Output.Trim(), "config", "--get", "core.hooksPath");
        return current.Ok && current.Output.Trim().TrimEnd('/') == Folder
               && GitHubTools.Git(top.Output.Trim(), "config", "--unset", "core.hooksPath").Ok;
    }
}
