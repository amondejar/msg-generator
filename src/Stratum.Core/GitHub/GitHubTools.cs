using System.Diagnostics;
using System.Text;

namespace Stratum.Core.GitHub;

/// <summary>The result of running git or gh.</summary>
public sealed record ToolResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;

    /// <summary>What went wrong, in one or two lines (the error, or the output when there's none).</summary>
    public string Problem
    {
        get
        {
            var text = string.IsNullOrWhiteSpace(Error) ? Output : Error;
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? $"código {ExitCode}" : string.Join(" ", lines.TakeLast(3));
        }
    }
}

/// <summary>
/// git and the GitHub CLI (gh), run as processes: Stratum keeps no token. gh signs in once ("gh auth login") and git
/// uses its credentials. Neither may ask anything on the terminal (GIT_TERMINAL_PROMPT=0, GH_PROMPT_DISABLED=1).
/// </summary>
public static class GitHubTools
{
    private static string? gitExecutable;
    private static string? ghExecutable;

    /// <summary>
    /// git: overridable (tests); by default the one on the PATH or, when the PATH doesn't have it (installed after the
    /// Studio started, a folder left out), where Git for Windows installs it (<see cref="ToolLocator"/>).
    /// </summary>
    public static string GitExecutable
    {
        get => gitExecutable ?? ToolLocator.Find("git");
        set => gitExecutable = value;
    }

    /// <summary>gh, like <see cref="GitExecutable"/>.</summary>
    public static string GhExecutable
    {
        get => ghExecutable ?? ToolLocator.Find("gh");
        set => ghExecutable = value;
    }

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    public static ToolResult Git(string directory, params string[] arguments) => Run(GitExecutable, directory, arguments, null, DefaultTimeout);

    public static ToolResult Gh(string directory, params string[] arguments) => Run(GhExecutable, directory, arguments, null, DefaultTimeout);

    /// <summary>gh for a quick question (who is signed in): it doesn't wait two minutes for a connection that doesn't work.</summary>
    internal static ToolResult GhQuick(string directory, params string[] arguments) => Run(GhExecutable, directory, arguments, null, TimeSpan.FromSeconds(30));

    public static ToolResult GhWithInput(string directory, string input, params string[] arguments) =>
        Run(GhExecutable, directory, arguments, input, DefaultTimeout);

    public static ToolResult Run(string file, string directory, IReadOnlyList<string> arguments, string? input, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        info.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        info.Environment["NO_COLOR"] = "1";
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[name] = value;
        }

        try
        {
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (input is not null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }

            if (!process.WaitForExit(timeout))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return new ToolResult(-1, string.Empty, $"{Path.GetFileName(file)} no respondió en {timeout.TotalSeconds:0} s.");
            }

            return new ToolResult(process.ExitCode, output.Result.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd(), error.Result.Trim());   // the start matters: git status --porcelain
        }
        catch (System.ComponentModel.Win32Exception)
        {
            var tool = Path.GetFileNameWithoutExtension(file);
            var install = tool == "gh" ? "winget install --id GitHub.cli -e" : "winget install --id Git.Git -e";
            return new ToolResult(-1, string.Empty, $"No se encuentra {tool}: instálalo ({install}, o desde su web) y vuelve a intentarlo.");
        }
    }
}
