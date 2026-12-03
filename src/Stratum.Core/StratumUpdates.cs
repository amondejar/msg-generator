using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Stratum.Core;

/// <summary>How this Stratum was installed: what decides how it updates.</summary>
public enum StratumInstallKind
{
    /// <summary>dotnet tool install -g StratumKit.Cli.</summary>
    GlobalTool,

    /// <summary>dotnet tool install --tool-path &lt;folder&gt; StratumKit.Cli.</summary>
    ToolPath,

    /// <summary>A local tool (.config/dotnet-tools.json).</summary>
    LocalTool,

    /// <summary>Built from its code (dotnet run, or the bin folder of the repository): it updates with git pull.</summary>
    Source,
}

public sealed record StratumInstall(StratumInstallKind Kind, string Location, string? ToolPath)
{
    /// <summary>Whether Stratum can update itself (otherwise: git pull and build).</summary>
    public bool CanUpdate => Kind is StratumInstallKind.GlobalTool or StratumInstallKind.ToolPath or StratumInstallKind.LocalTool;
}

/// <summary>
/// New versions of Stratum on nuget.org (StratumKit.Cli), and its update: checked at most every 12 hours (the answer is
/// kept in ~/.stratum/update-check.json), never blocking anything (no network: no notice). STRATUM_NO_UPDATE_CHECK=1
/// turns it off. The update runs in a process of its own once this one exits (a running Stratum locks its own files).
/// </summary>
public static class StratumUpdates
{
    public const string PackageId = "StratumKit.Cli";

    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(12);

    /// <summary>The latest stable version on nuget.org, or null (offline, turned off).</summary>
    public static async Task<string?> LatestAsync(bool useCache = true, CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable("STRATUM_NO_UPDATE_CHECK") is "1" or "true")
        {
            return null;
        }

        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".stratum", "update-check.json");
        if (useCache && ReadCache(cache) is { } cached)
        {
            return cached;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Stratum/{StratumInfo.Version}");
            var json = await http.GetStringAsync(new Uri($"https://api.nuget.org/v3-flatcontainer/{PackageId.ToLowerInvariant()}/index.json"), cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var latest = document.RootElement.GetProperty("versions").EnumerateArray()
                .Select(v => v.GetString() ?? string.Empty)
                .Where(v => v.Length > 0 && !v.Contains('-', StringComparison.Ordinal))   // stable ones only
                .OrderBy(v => Parse(v)).LastOrDefault();
            if (latest is not null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                    await File.WriteAllTextAsync(cache, JsonSerializer.Serialize(new { checkedAt = DateTimeOffset.UtcNow, latest }), cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            return latest;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="latest"/> is newer than <paramref name="current"/> (0.57.0 &gt; 0.56.2).</summary>
    public static bool IsNewer(string? latest, string current) =>
        latest is not null && Parse(latest) > Parse(current);

    /// <summary>How this Stratum was installed, from where its files are.</summary>
    public static StratumInstall Install()
    {
        var location = AppContext.BaseDirectory.Replace('\\', '/');
        var store = location.IndexOf("/.store/stratumkit.cli/", StringComparison.OrdinalIgnoreCase);
        if (store >= 0)
        {
            var toolPath = location[..store];
            var global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools").Replace('\\', '/');
            return string.Equals(toolPath.TrimEnd('/'), global.TrimEnd('/'), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? new StratumInstall(StratumInstallKind.GlobalTool, location, null)
                : new StratumInstall(StratumInstallKind.ToolPath, location, toolPath);
        }

        return location.Contains("/.nuget/packages/stratumkit.cli/", StringComparison.OrdinalIgnoreCase)
            ? new StratumInstall(StratumInstallKind.LocalTool, location, null)
            : new StratumInstall(StratumInstallKind.Source, location, null);
    }

    /// <summary>The command that updates it, as the user would type it.</summary>
    public static string UpdateCommand(StratumInstall install, string version) => install.Kind switch
    {
        StratumInstallKind.GlobalTool => $"dotnet tool update -g {PackageId} --version {version}",
        StratumInstallKind.ToolPath => $"dotnet tool update --tool-path \"{install.ToolPath}\" {PackageId} --version {version}",
        StratumInstallKind.LocalTool => $"dotnet tool update {PackageId} --version {version}",
        _ => "git pull, y compila Stratum de nuevo",
    };

    /// <summary>
    /// Starts the update in a process of its own that waits for this one (<paramref name="waitFor"/>) to exit, runs
    /// "dotnet tool update" and, with <paramref name="restartStudio"/>, opens the Studio again on the same folder and
    /// port. On Windows it runs in a window of its own; elsewhere, in the background (its log: <c>stratum-update.log</c>
    /// in the temp folder).
    /// </summary>
    public static (bool Started, string Message) StartUpdate(string version, StratumInstall install, int waitFor, string workingDirectory,
        (string Workspace, int Port)? restartStudio)
    {
        ArgumentNullException.ThrowIfNull(install);
        if (!install.CanUpdate)
        {
            return (false, "Este Stratum está compilado desde su código: se actualiza con git pull y compilándolo.");
        }

        var log = Path.Combine(Path.GetTempPath(), "stratum-update.log");
        var stratum = install.Kind switch
        {
            StratumInstallKind.GlobalTool => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools", OperatingSystem.IsWindows() ? "stratum.exe" : "stratum"),
            StratumInstallKind.ToolPath => Path.Combine(install.ToolPath!, OperatingSystem.IsWindows() ? "stratum.exe" : "stratum"),
            _ => null,   // local tool: dotnet tool run stratum
        };
        List<string> update = install.Kind switch
        {
            StratumInstallKind.GlobalTool => ["tool", "update", "-g", PackageId, "--version", version],
            StratumInstallKind.ToolPath => ["tool", "update", "--tool-path", install.ToolPath!, PackageId, "--version", version],
            _ => ["tool", "update", PackageId, "--version", version],
        };
        List<string>? studio = restartStudio is { } r
            ? [.. stratum is null ? new[] { "dotnet", "tool", "run", "stratum", "--" } : [stratum], "studio", "--path", r.Workspace, "--port", r.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--no-browser"]
            : null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var script = Path.Combine(Path.GetTempPath(), $"stratum-update-{Guid.NewGuid():N}.ps1");
                var text = new StringBuilder()
                    .AppendLine("$Host.UI.RawUI.WindowTitle = 'Stratum: actualizando'")
                    .AppendLine($"Set-Location -LiteralPath {Quote(workingDirectory)}")
                    .AppendLine($"Write-Host 'Actualizando Stratum a {version}: esperando a que se cierre el que está en marcha...'")
                    .AppendLine($"Wait-Process -Id {waitFor} -Timeout 60 -ErrorAction SilentlyContinue")
                    .AppendLine("Start-Sleep -Seconds 1")
                    .AppendLine($"& dotnet {string.Join(' ', update.Select(Quote))} 2>&1 | Tee-Object -FilePath {Quote(log)}")
                    .AppendLine("if ($LASTEXITCODE -ne 0) {")
                    .AppendLine("    Write-Host ''")
                    .AppendLine("    Write-Host 'No se pudo actualizar. Si hay otro Stratum en marcha (el servidor MCP de un asistente, otra terminal), ciérralo y repite:' -ForegroundColor Yellow")
                    .AppendLine($"    Write-Host {Quote("  " + UpdateCommand(install, version))}")
                    .AppendLine("}");
                if (studio is not null)
                {
                    text.AppendLine("Write-Host ''")
                        .AppendLine($"& {string.Join(' ', studio.Select(Quote))}");
                }
                else
                {
                    text.AppendLine("Read-Host 'Pulsa Intro para cerrar'");
                }

                File.WriteAllText(script, text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));   // PowerShell 5.1 reads UTF-8 only with a BOM
                Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"")
                {
                    UseShellExecute = true,   // a window of its own: it outlives this process and shows what happens
                    WorkingDirectory = workingDirectory,
                });
                return (true, "La actualización sigue en una ventana nueva.");
            }

            var shell = Path.Combine(Path.GetTempPath(), $"stratum-update-{Guid.NewGuid():N}.sh");
            var sh = new StringBuilder()
                .AppendLine("#!/bin/sh")
                .AppendLine($"cd {ShQuote(workingDirectory)}")
                .AppendLine($"while kill -0 {waitFor} 2>/dev/null; do sleep 1; done")
                .AppendLine($"dotnet {string.Join(' ', update.Select(ShQuote))} > {ShQuote(log)} 2>&1");
            if (studio is not null)
            {
                sh.AppendLine($"exec {string.Join(' ', studio.Select(ShQuote))} >> {ShQuote(log)} 2>&1");
            }

            File.WriteAllText(shell, sh.ToString());
            var info = new ProcessStartInfo("nohup") { UseShellExecute = false, WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("sh");
            info.ArgumentList.Add(shell);
            Process.Start(info);
            return (true, $"La actualización sigue en segundo plano (registro: {log}).");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return (false, $"No se pudo empezar la actualización ({ex.Message}). Hazla a mano: {UpdateCommand(install, version)}");
        }
    }

    private static Version Parse(string version)
    {
        var core = version.Split('-', '+')[0];
        return System.Version.TryParse(core.Count(c => c == '.') == 0 ? core + ".0" : core, out var parsed) ? parsed : new Version(0, 0);
    }

    private static string? ReadCache(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var checkedAt = document.RootElement.GetProperty("checkedAt").GetDateTimeOffset();
            return DateTimeOffset.UtcNow - checkedAt < CacheFor ? document.RootElement.GetProperty("latest").GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string ShQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
