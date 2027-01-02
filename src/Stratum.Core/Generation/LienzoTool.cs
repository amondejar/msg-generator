using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stratum.Core.GitHub;

namespace Stratum.Core.Generation;

/// <param name="Path">Where it is; null when it isn't installed.</param>
/// <param name="Version">What it says of itself; null when it doesn't answer.</param>
public sealed record LienzoCheck(string? Path, string? Version)
{
    /// <summary>It's there and it knows how to make the pages it's asked for (0.3.0).</summary>
    public bool Ok => Version is not null && System.Version.TryParse(Version.Split('-', '+')[0], out var v) && v >= System.Version.Parse(LienzoTool.Minimum);
}

/// <summary>The web as Lienzo describes it ("lienzo --paginas").</summary>
public sealed record WebState([property: JsonPropertyName("paginas")] IReadOnlyList<WebPageState> Pages);

/// <param name="Name">What to call it in a list: its title or, when it comes from the data, "Cada pista".</param>
/// <param name="Route">"/mis-reservas", "/mis-reservas/{id}".</param>
/// <param name="Private">Only for whoever signs in.</param>
/// <param name="Notes">What's left to do in it, in Lienzo's words.</param>
public sealed record WebPageState(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("nombre")] string Name,
    [property: JsonPropertyName("ruta")] string Route,
    [property: JsonPropertyName("soloSesion")] bool Private,
    [property: JsonPropertyName("enMenu")] bool InMenu,
    [property: JsonPropertyName("datos")] IReadOnlyList<WebPageData> Data,
    [property: JsonPropertyName("avisos")] IReadOnlyList<string> Notes);

/// <param name="Use">lista, ficha, crear, cambiar or an operation.</param>
public sealed record WebPageData([property: JsonPropertyName("datos")] string Data, [property: JsonPropertyName("uso")] string Use);

/// <summary>
/// Lienzo (https://github.com/amondejar/lienzo-generator), the visual editor of the system's web ("stratum web"): a .NET tool of its
/// own. Stratum gives it the data of the services and asks it to write the web's code; it never needs Stratum.
/// </summary>
public static class LienzoTool
{
    /// <summary>The first one that makes the pages of a plan and says how each page is.</summary>
    public const string Minimum = "0.3.0";

    /// <summary>Installs it, or brings it up to date.</summary>
    public const string InstallCommand = "dotnet tool update -g Lienzo.Cli";

    public static LienzoCheck Check()
    {
        var path = ToolLocator.Find("lienzo");
        if (!File.Exists(path))
        {
            return new(null, null);
        }

        var result = GitHubTools.Run(path, Path.GetTempPath(), ["--version"], null, TimeSpan.FromSeconds(30));
        return new(path, result.ExitCode == 0 ? result.Output.Trim().Split('\n')[^1].Trim() : null);
    }

    /// <summary>What is missing, in one sentence (null: nothing).</summary>
    public static (string Es, string En)? Problem(LienzoCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check.Ok ? null
            : check.Path is null
                ? ($"Falta Lienzo, el editor con el que se diseña la web. Instálalo con: {InstallCommand}", $"Lienzo, the editor the web is designed with, is missing. Install it with: {InstallCommand}")
            : check.Version is null
                ? ($"Lienzo está instalado, pero no responde. Vuelve a instalarlo con: {InstallCommand}", $"Lienzo is installed but doesn't answer. Install it again with: {InstallCommand}")
            : ($"Hace falta Lienzo {Minimum} o posterior, y tienes el {check.Version}. Actualízalo con: {InstallCommand}", $"Lienzo {Minimum} or later is needed, and you have {check.Version}. Update it with: {InstallCommand}");
    }

    /// <summary>Installs or updates it, as a global tool of this user.</summary>
    public static LienzoCheck Install()
    {
        var result = GitHubTools.Run(ToolLocator.Find("dotnet"), Path.GetTempPath(), InstallCommand.Split(' ')[1..], null, TimeSpan.FromMinutes(5));
        if (result.ExitCode != 0)
        {
            throw new StratumException($"No se ha podido instalar Lienzo:\n{(result.Output + "\n" + result.Error).Trim()}");
        }

        var check = Check();
        return Problem(check) is { } problem ? throw new StratumException(problem.Es) : check;
    }

    /// <summary>Writes the web's code from its design and its data; null, or why it couldn't.</summary>
    public static string? Generate(string folder)
    {
        var check = Check();
        if (Problem(check) is { } problem)
        {
            return problem.Es;
        }

        ToolResult Write() => GitHubTools.Run(check.Path!, folder, ["--web", folder, "--generar"], null, TimeSpan.FromMinutes(2));
        var result = Write();
        if (result.ExitCode != 0)
        {
            Thread.Sleep(1500);   // Lienzo open on this web sees the new data too, and writes the same files at the same time
            result = Write();
        }

        return result.ExitCode == 0 ? null : "Lienzo no ha podido escribir el código de la web: " + (result.Error.Trim() is { Length: > 0 } error ? error : result.Output.Trim());
    }

    /// <summary>Makes the pages of a plan (<see cref="WebPages.Plan"/>) and says how many. With Lienzo open, they appear in it.</summary>
    public static int Create(string folder, string plan)
    {
        var before = Pages(folder).Pages.Count;
        var file = Path.Combine(Path.GetTempPath(), $"stratum-plan-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, plan);
            Ask(folder, "no ha podido hacer las páginas", "--crear", file);
        }
        finally
        {
            File.Delete(file);
        }

        return Pages(folder).Pages.Count - before;
    }

    /// <summary>The pages the web has and what each one lacks, as Lienzo says.</summary>
    public static WebState Pages(string folder)
    {
        try
        {
            return JsonSerializer.Deserialize<WebState>(Ask(folder, "no ha podido decir qué páginas hay", "--paginas"), JsonSerializerOptions.Web) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new StratumException($"Lienzo ha contestado algo que Stratum no entiende. Actualízalo: {InstallCommand}");
        }
    }

    private static string Ask(string folder, string failed, params string[] arguments)
    {
        var check = Check();
        if (Problem(check) is { } problem)
        {
            throw new StratumException(problem.Es);
        }

        if (!Directory.Exists(folder))
        {
            throw new StratumException($"Falta la carpeta de la web, {Path.GetFileName(folder)}. Para crearla otra vez: stratum web on");
        }

        var result = GitHubTools.Run(check.Path!, folder, ["--web", folder, .. arguments], null, TimeSpan.FromMinutes(2));
        return result.ExitCode == 0 ? result.Output : throw new StratumException($"Lienzo {failed}: " + (result.Error.Trim() is { Length: > 0 } error ? error : result.Output.Trim()));
    }

    /// <summary>What it's started with to design the web of a folder.</summary>
    /// <param name="page">The id or the address of the page it opens with.</param>
    public static string[] Arguments(string folder, int port, bool browser = true, string? page = null) =>
        ["--web", folder, "--puerto", port.ToString(System.Globalization.CultureInfo.InvariantCulture), .. browser ? Array.Empty<string>() : ["--sin-navegador"], .. page is null ? Array.Empty<string>() : ["--pagina", page]];

    /// <summary>"/editar/1f2e…": where it has the web of that folder open. Lienzo names it by its path.</summary>
    public static string EditorPath(string folder) =>
        "/editar/" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(folder))))[..10];

    /// <summary>Its usual port, or the next one that nobody uses.</summary>
    public static int FreePort()
    {
        for (var port = 5080; port < 5100; port++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return port;
            }
            catch (SocketException)
            {
                // Somebody else's.
            }
        }

        throw new StratumException("Los puertos del 5080 al 5099 están ocupados: cierra algún Lienzo que tengas abierto.");
    }
}
