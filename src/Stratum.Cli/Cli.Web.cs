using System.Diagnostics;
using System.Globalization;
using Stratum.Core;
using Stratum.Core.Generation;

namespace Stratum.Cli;

/// <summary>"stratum web": the system's public web, designed with Lienzo and served by the gateway (1.8).</summary>
internal static partial class Cli
{
    private const string WebUsage = """
        Uso: stratum web [status] | on | off | update | edit [--port N] [--no-browser]   [--path <carpeta del sistema>]

          on       crea <Sistema>.Web, la web pública: la sirve el gateway en / y arranca con el resto del sistema
          edit     la abre en Lienzo para diseñarla (listas, fichas y formularios con los datos de tus servicios)
          update   vuelve a escribir sus datos y su código, si cambiaste algo sin tener Lienzo a mano
          off      la quita del sistema; su carpeta se conserva

        Necesita Lienzo: dotnet tool update -g Lienzo.Cli
        """;

    private static int WebCommand(string[] args, TextWriter output)
    {
        var root = ".";
        int? port = null;
        var browser = true;
        var words = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": root = Value(args, ref i, args[i]); break;
                case "--port":
                    port = int.TryParse(Value(args, ref i, args[i]), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is > 0 and < 65536
                        ? number
                        : throw new StratumException("--port es un número entre 1 y 65535.");
                    break;
                case "--no-browser": browser = false; break;
                case "-h" or "--help": output.WriteLine(WebUsage); return 0;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'.\n{WebUsage}");
                    }

                    words.Add(args[i].ToLowerInvariant());
                    break;
            }
        }

        if (words.Count > 1)
        {
            throw new StratumException(WebUsage);
        }

        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. La web es del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
        }

        var name = AspireGenerator.DefaultSystemName(root);
        var folder = Path.Combine(Path.GetFullPath(root), WebGenerator.ProjectName(name));
        void Needed()
        {
            if (!WebGenerator.Enabled(root, name))
            {
                throw new StratumException("El sistema no tiene web. Créala: stratum web on");
            }
        }

        switch (words.FirstOrDefault() ?? "status")
        {
            case "status":
                if (!WebGenerator.Enabled(root, name))
                {
                    output.WriteLine("El sistema no tiene web. Créala: stratum web on (se diseña con Lienzo y la sirve el gateway en /).");
                    return 0;
                }

                PrintWeb(output, root, name);
                if (LienzoTool.Problem(LienzoTool.Check()) is { } missing)
                {
                    output.WriteLine($"⚠ {missing.Es}");
                }

                return 0;

            case "on" or "off" or "update":
            {
                var on = words[0] != "off";
                if (words[0] == "update")
                {
                    Needed();
                }

                var result = AspireGenerator.Generate(root, name, AspireGenerator.Discover(root), web: on);
                if (words[0] == "update" && LienzoTool.Generate(folder) is { } failed)
                {
                    throw new StratumException(failed);
                }

                output.WriteLine(!on ? $"✔ {result.AppHostName}: sin web (la carpeta {WebGenerator.ProjectName(name)} se conserva: bórrala si ya no la quieres)"
                    : words[0] == "update" ? $"✔ {WebGenerator.ProjectName(name)}: sus datos y su código están al día"
                    : $"✔ {result.AppHostName}: web {WebGenerator.ProjectName(name)}, servida por el gateway ({(result.Gateway == GatewayGenerator.Bff ? "BFF: se entra con el proveedor de identidad" : "proxy: sin inicio de sesión")})");
                foreach (var file in result.Created)
                {
                    output.WriteLine($"  + {file}");
                }

                foreach (var file in result.Updated)
                {
                    output.WriteLine($"  ~ {file}");
                }

                foreach (var note in result.Notes)
                {
                    output.WriteLine($"⚠ {note}");
                }

                if (words[0] == "on")
                {
                    output.WriteLine();
                    PrintWeb(output, root, name);
                }

                return 0;
            }

            case "edit":
            {
                Needed();
                var check = LienzoTool.Check();
                if (LienzoTool.Problem(check) is { } problem)
                {
                    throw new StratumException(problem.Es);
                }

                // Its own output: it says its address, and Ctrl+C closes both.
                using var lienzo = Process.Start(new ProcessStartInfo(check.Path!, LienzoTool.Arguments(folder, port ?? LienzoTool.FreePort(), browser)) { UseShellExecute = false })
                    ?? throw new StratumException("Lienzo no ha arrancado.");
                Console.CancelKeyPress += (_, e) => e.Cancel = true;
                lienzo.WaitForExit();
                return lienzo.ExitCode;
            }

            default:
                throw new StratumException(WebUsage);
        }
    }

    private static void PrintWeb(TextWriter output, string root, string name)
    {
        var services = AspireGenerator.Discover(root);
        var shown = WebData.Shown(services);
        var gateway = ServiceUrls.Gateway(Path.GetFullPath(root));
        output.WriteLine($"Web ({WebGenerator.ProjectName(name)}): puede usar {shown.Sum(s => s.Definition.Entities.Count)} entidad(es) de {shown.Count} servicio(s).");
        output.WriteLine($"  Con el sistema arrancado (aspire run): {(gateway is null ? "<gateway>" : gateway.TrimEnd('/'))}/");
        output.WriteLine("  Para diseñarla: stratum web edit (abre Lienzo).");
        output.WriteLine($"  Es tuyo todo menos {WebGenerator.DataFile(name)} (Stratum) y la carpeta Lienzo (Lienzo).");
        if (IdentityGenerator.Mode(root, name) is not null)
        {
            output.WriteLine(IdentityGenerator.Registration(root, name) is { } role
                ? $"  Registro de clientes: abierto{(role.Length > 0 ? $", con el rol {role}" : string.Empty)}."
                : "  Registro de clientes: cerrado. Para abrirlo: stratum identity registration on");
        }
    }

    /// <summary>"stratum identity registration on|off": customers make their own account.</summary>
    private static int RegistrationCommand(string root, string? action, string? role, TextWriter output)
    {
        var name = AspireGenerator.DefaultSystemName(root);
        if (action is null or "status")
        {
            output.WriteLine(IdentityGenerator.Registration(root, name) is { } given
                ? $"El registro de clientes está abierto{(given.Length > 0 ? $": quien se registra recibe el rol {given}" : string.Empty)}. Sus correos, en local: http://localhost:{IdentityGenerator.MailPort(name)}"
                : "El registro de clientes está cerrado. Ábrelo: stratum identity registration on [--role cliente]");
            return 0;
        }

        if (action is not ("on" or "off"))
        {
            throw new StratumException("Uso: stratum identity registration on [--role <rol>] | off  [--path <carpeta del sistema>]");
        }

        var result = IdentityGenerator.SetRegistration(root, name, action == "on", role);
        output.WriteLine(action == "on"
            ? $"✔ {result.AppHostName}: registro de clientes abierto, con el rol {IdentityGenerator.Registration(root, name)}"
            : $"✔ {result.AppHostName}: registro de clientes cerrado");
        output.WriteLine($"  ~ {IdentityGenerator.RealmFile(name)}");
        foreach (var file in result.Created.Concat(result.Updated).Where(f => f != IdentityGenerator.RealmFile(name)))
        {
            output.WriteLine($"  ~ {file}");
        }

        foreach (var note in result.Notes)
        {
            output.WriteLine($"⚠ {note}");
        }

        if (action == "on")
        {
            output.WriteLine();
            output.WriteLine("  En la página de entrar aparece «Registrarse». Hay que confirmar el correo antes de entrar, porque con él se sabe qué es de cada uno.");
            output.WriteLine($"  En local, esos correos no salen de tu equipo: están en http://localhost:{IdentityGenerator.MailPort(name)}");
            if (result.PublicUrl is { } url)
            {
                output.WriteLine($"  En el servidor sigue cerrado hasta que Keycloak pueda enviar correos: {url}/auth/admin, realm {IdentityGenerator.Realm(name)}, Realm settings, Email. Después, vuelve a desplegar.");
            }
        }

        return 0;
    }
}
