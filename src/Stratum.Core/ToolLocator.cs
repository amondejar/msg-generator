namespace Stratum.Core;

/// <summary>
/// Finds the command-line tools Stratum runs (git, gh, docker, podman, copilot, lienzo) even when the PATH of this process
/// doesn't have them: a tool installed after the Studio, the MCP or its AI client started (winget changes the PATH
/// only for the processes that start later), or one whose folder never made it to the PATH.
/// </summary>
public static class ToolLocator
{
    /// <summary>
    /// The tool's full path: from the PATH of this process, else from the PATH Windows has now (user and machine),
    /// else from where its installer usually puts it. <paramref name="name"/> as it is when it's nowhere (the error
    /// then says that it's missing).
    /// </summary>
    public static string Find(string name)
    {
        if (name.Length == 0 || Path.IsPathRooted(name) || name.Contains(Path.DirectorySeparatorChar) || name.Contains('/'))
        {
            return name;
        }

        foreach (var folder in Folders(name))
        {
            foreach (var file in FileNames(name))
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(folder, file);
                }
                catch (ArgumentException)
                {
                    continue;   // a PATH entry with characters a path can't have
                }

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return name;
    }

    /// <summary>The folders to look in, in order, without repeats.</summary>
    internal static IEnumerable<string> Folders(string name)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var path = new List<string?> { Environment.GetEnvironmentVariable("PATH") };
        if (OperatingSystem.IsWindows())
        {
            path.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            path.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        }

        var folders = path.OfType<string>()
            .SelectMany(p => p.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(f => Environment.ExpandEnvironmentVariables(f.Trim('"')))
            .Concat(KnownFolders(name));
        foreach (var folder in folders)
        {
            if (folder.Length > 0 && seen.Add(folder.TrimEnd('\\', '/')))
            {
                yield return folder;
            }
        }
    }

    /// <summary>Where the installers put each tool (winget, the official installers, Homebrew).</summary>
    internal static IEnumerable<string> KnownFolders(string name)
    {
        if (name == "dotnet")
        {
            if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
            {
                yield return root;
            }

            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
            if (!OperatingSystem.IsWindows())
            {
                yield return "/usr/local/share/dotnet";
                yield return "/usr/share/dotnet";
                yield return "/usr/lib/dotnet";
            }
        }

        if (name == "lienzo")
        {
            // A global tool of .NET, like Stratum itself.
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools");
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            }.Where(f => f.Length > 0).ToList();
            var subfolders = name.ToLowerInvariant() switch
            {
                "git" => new[] { @"Git\cmd", @"Git\bin" },
                "gh" => new[] { "GitHub CLI" },
                "docker" => new[] { @"Docker\Docker\resources\bin" },
                "podman" => new[] { @"RedHat\Podman" },
                "dotnet" => new[] { "dotnet" },
                _ => [],
            };
            foreach (var root in programFiles)
            {
                foreach (var sub in subfolders)
                {
                    yield return Path.Combine(root, sub);
                }
            }

            // winget's per-user command aliases.
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Links");
            if (name == "copilot")
            {
                // npm install -g @github/copilot
                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
            }
        }
        else
        {
            yield return "/opt/homebrew/bin";
            yield return "/usr/local/bin";
            yield return "/usr/bin";
            if (name == "copilot")
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                yield return Path.Combine(home, ".local", "bin");
                yield return Path.Combine(home, ".npm-global", "bin");
            }

            if (name == "docker" && OperatingSystem.IsMacOS())
            {
                yield return "/Applications/Docker.app/Contents/Resources/bin";
            }
        }
    }

    private static IEnumerable<string> FileNames(string name)
    {
        if (!OperatingSystem.IsWindows() || Path.HasExtension(name))
        {
            return [name];
        }

        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        return extensions.Select(e => name + e.ToLowerInvariant());
    }
}
