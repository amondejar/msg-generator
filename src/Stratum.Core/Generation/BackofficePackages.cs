using System.Text.Json;
using Stratum.Core.GitHub;

namespace Stratum.Core.Generation;

public enum PackagesState
{
    Ok,

    /// <summary>No node_modules: Aspire installs them when the system runs.</summary>
    NotInstalled,

    /// <summary>Some are there and some aren't (an install cut halfway): Vite ends with "Cannot find module".</summary>
    Broken,
    NoNode,

    /// <summary>A Node.js that Vite doesn't run on.</summary>
    OldNode,
}

/// <param name="Folder">The backoffice's folder, relative to the system.</param>
/// <param name="Missing">The packages that aren't right, when it's <see cref="PackagesState.Broken"/>.</param>
/// <param name="Node">The version of Node.js there is ("22.12.0").</param>
public sealed record PackagesCheck(PackagesState State, string Folder, IReadOnlyList<string> Missing, string? Node);

/// <summary>
/// Whether the npm packages of the backoffice are really there (1.2). Aspire runs "npm install" before Vite, but npm can say
/// that everything is fine with a file missing inside a package (so can "npm ls"): here Vite is started and its plugin is
/// loaded, which takes less than half a second.
/// </summary>
public static class BackofficePackages
{
    /// <summary>What Vite asks for (its "engines").</summary>
    public const string MinimumNode = "22.12";

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(60);

    // The packages of package.json that are there but not whole, and the ones that can't be loaded (the types have nothing to
    // load). One that isn't there at all is just not installed yet (you added it): that's what npm install does well.
    private const string Script = """
        import { existsSync, readFileSync } from "node:fs";
        import { createRequire } from "node:module";
        import { join } from "node:path";
        import { pathToFileURL } from "node:url";
        const require = createRequire(join(process.cwd(), "package.json"));
        const project = JSON.parse(readFileSync("package.json", "utf8"));
        const names = Object.keys({ ...project.dependencies, ...project.devDependencies }).filter((name) => existsSync(join("node_modules", name)));
        const bad = new Set();
        for (const name of names) {
          try { JSON.parse(readFileSync(join("node_modules", name, "package.json"), "utf8")); } catch { bad.add(name); }
        }
        for (const name of ["vite", "@vitejs/plugin-react"]) {
          if (names.includes(name) && !bad.has(name)) {
            try { await import(pathToFileURL(require.resolve(name)).href); } catch { bad.add(name); }
          }
        }
        console.log("missing:" + [...bad].join(","));
        """;

    /// <summary>Null when the system has no backoffice.</summary>
    public static PackagesCheck? Check(string root)
    {
        if (Folder(root) is not { } folder)
        {
            return null;
        }

        var relative = Path.GetFileName(folder);
        var node = GitHubTools.Run("node", folder, ["--version"], null, Quick);
        if (node.ExitCode != 0)
        {
            return new(PackagesState.NoNode, relative, [], null);
        }

        var version = node.Output.Trim().TrimStart('v');
        if (!Runs(version))
        {
            return new(PackagesState.OldNode, relative, [], version);
        }

        if (!Directory.Exists(Path.Combine(folder, "node_modules")))
        {
            return new(PackagesState.NotInstalled, relative, [], version);
        }

        var missing = new List<string>();
        var loaded = GitHubTools.Run("node", folder, ["--input-type=module", "-"], Script, Quick);
        if (loaded.ExitCode == 0 && loaded.Output.Split('\n').LastOrDefault(l => l.StartsWith("missing:", StringComparison.Ordinal)) is { } line)
        {
            missing.AddRange(line["missing:".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        // Its command is another file than the module: the one "npm run dev" starts.
        if (!missing.Contains("vite") && Uses(folder, "vite") && Directory.Exists(Path.Combine(folder, "node_modules", "vite")) && GitHubTools.Run("node", folder, [Path.Combine("node_modules", "vite", "bin", "vite.js"), "--version"], null, Quick).ExitCode != 0)
        {
            missing.Add("vite");
        }

        return new(missing.Count > 0 ? PackagesState.Broken : PackagesState.Ok, relative, missing, version);
    }

    /// <summary>
    /// Installs them again from nothing: "npm ci" (what package-lock.json says) or, without that file, "npm install" with
    /// node_modules deleted. Nothing else of the folder is touched. The system has to be stopped: on Windows its files are in use.
    /// </summary>
    public static PackagesCheck Repair(string root)
    {
        var folder = Folder(root) ?? throw new StratumException("El sistema no tiene backoffice (stratum backoffice on).");
        var locked = File.Exists(Path.Combine(folder, "package-lock.json"));
        var npm = Install(folder, locked);
        if (locked && npm.ExitCode != 0 && npm.Error.Contains("EUSAGE", StringComparison.Ordinal))
        {
            npm = Install(folder, false);   // package.json has something package-lock.json doesn't know yet
        }

        if (npm.ExitCode != 0)
        {
            var output = (npm.Output + "\n" + npm.Error).Trim();
            if (new[] { "EBUSY", "EPERM", "ENOTEMPTY" }.Any(code => output.Contains(code, StringComparison.Ordinal)))
            {
                throw new StratumException(InUse);
            }

            throw new StratumException($"npm ha fallado en {Path.GetFileName(folder)}:\n{string.Join('\n', output.Split('\n').TakeLast(12))}");
        }

        var check = Check(root)!;
        return check.State == PackagesState.Broken
            ? throw new StratumException($"npm ha terminado, pero {string.Join(", ", check.Missing)} sigue sin poder cargarse. Prueba a borrar la caché de npm (npm cache clean --force) y repite.")
            : check;
    }

    // "npm ci" deletes node_modules itself; for "npm install" it's deleted here.
    private static ToolResult Install(string folder, bool locked)
    {
        var modules = new DirectoryInfo(Path.Combine(folder, "node_modules"));
        if (!locked && modules.Exists)
        {
            try
            {
                modules.Delete(recursive: modules.LinkTarget is null);   // a link: only the link, not what it points to
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new StratumException(InUse);
            }
        }

        string[] arguments = [locked ? "ci" : "install", "--include=dev", "--no-audit", "--no-fund"];
        return OperatingSystem.IsWindows()
            ? GitHubTools.Run("cmd.exe", folder, ["/c", "npm", .. arguments], null, TimeSpan.FromMinutes(10))
            : GitHubTools.Run("npm", folder, arguments, null, TimeSpan.FromMinutes(10));
    }

    /// <summary>What happens, in one sentence, in Spanish and English.</summary>
    public static (string Es, string En) Say(PackagesCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        var names = string.Join(", ", check.Missing);
        return check.State switch
        {
            PackagesState.Ok => ("Los paquetes del backoffice están completos.", "The back office's packages are complete."),
            PackagesState.NotInstalled => ("Los paquetes del backoffice se instalan al ejecutar el sistema.", "The back office's packages are installed when the system runs."),
            PackagesState.Broken => ($"Los paquetes del backoffice ({check.Folder}) están a medias: {(check.Missing.Count == 1 ? "falla" : "fallan")} {names}. Así no arranca.",
                $"The back office's packages ({check.Folder}) are incomplete: {names} {(check.Missing.Count == 1 ? "fails" : "fail")}. It won't start like this."),
            PackagesState.NoNode => ($"No se encuentra Node.js y el backoffice lo necesita: instala la 22 LTS o posterior (https://nodejs.org). El resto del sistema funciona sin él.",
                "Node.js can't be found and the back office needs it: install 22 LTS or later (https://nodejs.org). The rest of the system works without it."),
            _ => ($"El backoffice necesita Node.js {MinimumNode} o posterior y tienes la {check.Node}: instala la 22 LTS (https://nodejs.org). El resto del sistema funciona sin él.",
                $"The back office needs Node.js {MinimumNode} or later and you have {check.Node}: install 22 LTS (https://nodejs.org). The rest of the system works without it."),
        };
    }

    private const string InUse = "No se pueden cambiar los paquetes del backoffice: algo los está usando. Detén el sistema, cierra el editor o la terminal que tenga abierta esa carpeta, y repite.";

    private static string? Folder(string root)
    {
        var full = Path.GetFullPath(root);
        var name = AspireGenerator.DefaultSystemName(full);
        var folder = Path.Combine(full, BackofficeGenerator.ProjectName(name));
        return BackofficeGenerator.Enabled(full, name) && File.Exists(Path.Combine(folder, "package.json")) ? folder : null;
    }

    // "^20.19.0 || >=22.12.0": the odd ones (21, 23) end soon and Vite doesn't try 21.
    private static bool Runs(string version) => !Version.TryParse(version.Split('-')[0], out var v)
        || (v.Major == 20 && v.Minor >= 19) || (v.Major == 22 && v.Minor >= 12) || v.Major > 22;

    private static bool Uses(string folder, string package)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "package.json")));
            return new[] { "dependencies", "devDependencies" }.Any(k => json.RootElement.TryGetProperty(k, out var list) && list.TryGetProperty(package, out _));
        }
        catch (JsonException)
        {
            return false;   // npm says it better
        }
    }
}
