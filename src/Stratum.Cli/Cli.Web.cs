using System.Diagnostics;
using System.Globalization;
using Stratum.Core;
using Stratum.Core.Generation;

namespace Stratum.Cli;

/// <summary>"stratum web": the system's public web, designed with Lienzo and served by the gateway (1.8).</summary>
internal static partial class Cli
{
    private const string WebUsage = """
        Uso: stratum web [status] | on | off | update | edit [--page <ruta>] [--port N] [--no-browser]   [--path <carpeta del sistema>]
             stratum web pages [add [<Entidad>...] [--title "..."] [--text "..."] [--keep-names]]

          on       crea <Sistema>.Web, la web pública: la sirve el gateway en / y arranca con el resto del sistema
          pages    dice qué páginas tiene, qué le falta a cada una y cuáles propone según los permisos de tus servicios
          pages add  hace las propuestas (o las de las entidades que digas), con nombres en español y enlazadas en el menú;
                   --title y --text son los de la portada, y --keep-names deja los nombres como están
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
        string? page = null, title = null, text = null;
        var keep = false;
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
                case "--page": page = Value(args, ref i, args[i]); break;
                case "--title": title = Value(args, ref i, args[i]); break;
                case "--text": text = Value(args, ref i, args[i]); break;
                case "--keep-names": keep = true; break;
                case "-h" or "--help": output.WriteLine(WebUsage); return 0;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'.\n{WebUsage}");
                    }

                    words.Add(args[i]);
                    break;
            }
        }

        var action = words.FirstOrDefault()?.ToLowerInvariant() ?? "status";
        var adding = action == "pages" && words.Count > 1 && words[1].Equals("add", StringComparison.OrdinalIgnoreCase);
        if (words.Count > (adding ? int.MaxValue : 1) || !adding && (title is not null || text is not null || keep) || action != "edit" && page is not null)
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

        switch (action)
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
                var on = action != "off";
                if (action == "update")
                {
                    Needed();
                }

                var result = AspireGenerator.Generate(root, name, AspireGenerator.Discover(root), web: on);
                if (action == "update" && LienzoTool.Generate(folder) is { } failed)
                {
                    throw new StratumException(failed);
                }

                output.WriteLine(!on ? $"✔ {result.AppHostName}: sin web (la carpeta {WebGenerator.ProjectName(name)} se conserva: bórrala si ya no la quieres)"
                    : action == "update" ? $"✔ {WebGenerator.ProjectName(name)}: sus datos y su código están al día"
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

                if (action == "on")
                {
                    output.WriteLine();
                    PrintWeb(output, root, name);
                }

                return 0;
            }

            case "pages":
                Needed();
                return adding ? AddPages(output, root, name, [.. words.Skip(2)], new WebHome(title, text), keep) : PrintPages(output, root, name, folder);

            case "edit":
            {
                Needed();
                var check = LienzoTool.Check();
                if (LienzoTool.Problem(check) is { } problem)
                {
                    throw new StratumException(problem.Es);
                }

                // Its own output: it says its address, and Ctrl+C closes both.
                using var lienzo = Process.Start(new ProcessStartInfo(check.Path!, LienzoTool.Arguments(folder, port ?? LienzoTool.FreePort(), browser, page)) { UseShellExecute = false })
                    ?? throw new StratumException("Lienzo no ha arrancado.");
                Console.CancelKeyPress += (_, e) => e.Cancel = true;
                lienzo.WaitForExit();
                return lienzo.ExitCode;
            }

            default:
                throw new StratumException(WebUsage);
        }
    }

    private static int PrintPages(TextWriter output, string root, string name, string folder)
    {
        var state = LienzoTool.Pages(folder);
        output.WriteLine($"Páginas de {WebGenerator.ProjectName(name)}:");
        foreach (var page in state.Pages)
        {
            output.WriteLine($"  {page.Route}  {page.Name}  {(page.Private ? "(quien inicia sesión)" : "(cualquiera)")}  {(page.Notes.Count == 0 ? "lista" : $"{page.Notes.Count} cosa(s) por hacer")}");
            foreach (var note in page.Notes)
            {
                output.WriteLine($"      - {note}");
            }
        }

        var options = WebPages.Options(root, name, AspireGenerator.Discover(root)).Where(o => !WebPages.Has(state, o)).ToList();
        foreach (var (group, heading) in new[] { (options.Where(o => o.Suggested), "Propuestas, según lo que puede cada uno (stratum web pages add):"), (options.Where(o => !o.Suggested), "No se proponen (stratum web pages add <Entidad>, si las quieres):") })
        {
            if (group.ToList() is not { Count: > 0 } some)
            {
                continue;
            }

            output.WriteLine();
            output.WriteLine(heading);
            foreach (var option in some)
            {
                var titles = WebPages.Choose(option).Titles;
                output.WriteLine($"  {option.Data}: {string.Join(", ", new[] { titles.List, titles.Create, titles.Change }.OfType<string>().Select(t => $"«{t}»"))}  ({Audience(option)})");
            }
        }

        return 0;
    }

    private static string Audience(WebPageOption option) => option.Unprotected ? "sin permisos: di antes quién puede qué, con stratum access" : option.Audience switch
    {
        WebAudience.Anyone => option.Open ? "cualquiera, porque su servicio no pide iniciar sesión" : "cualquiera",
        WebAudience.Own => "cada cliente, lo suyo",
        WebAudience.SignedIn => "quien inicia sesión",
        _ => $"solo {(option.Roles.Count == 0 ? "tu personal" : string.Join(", ", option.Roles))}: ya lo tiene en el backoffice",
    };

    private static int AddPages(TextWriter output, string root, string name, IReadOnlyList<string> entities, WebHome home, bool keepNames)
    {
        var options = WebPages.Options(root, name, AspireGenerator.Discover(root));
        var chosen = entities.Count == 0 ? options.Where(o => o.Suggested).ToList()
            : [.. entities.Select(e => options.Where(o => o.Data.Equals(e, StringComparison.OrdinalIgnoreCase) || o.Entity.Equals(e, StringComparison.OrdinalIgnoreCase)).ToList() switch
            {
                [var one] => one,
                [] => throw new StratumException($"No hay ninguna entidad '{e}' para la web. Hay: {string.Join(", ", options.Select(o => o.Entity))}."),
                var many => throw new StratumException($"Hay varias entidades {e}: {string.Join(", ", many.Select(m => m.Data))}. Di cuál."),
            }).Distinct()];
        if (chosen.Count == 0)
        {
            throw new StratumException("No hay páginas que proponer: los permisos de tus servicios no dejan nada a tus clientes. Dáselo con stratum access, o di qué entidades quieres: stratum web pages add <Entidad>.");
        }

        if (chosen.FirstOrDefault(o => o.Unprotected) is { } open)
        {
            output.WriteLine($"⚠ {open.Data} no tiene permisos: cualquiera que entre verá lo de todos, y su página no deja crear ni cambiar. Se arregla con: stratum access set {open.Entity} ...");
        }

        var result = WebPages.Create(root, name, home, [.. chosen.Select(WebPages.Choose).Select(c => keepNames ? c with { Names = new Dictionary<string, string>() } : c)]);
        output.WriteLine(result.Pages == 0 ? "No hay páginas nuevas: la web ya tenía las de esas entidades." : $"✔ {WebGenerator.ProjectName(name)}: {result.Pages} página(s) nueva(s), enlazadas en el menú");
        if (result.Renamed.Count > 0)
        {
            output.WriteLine($"  Nombres en español para {string.Join(", ", result.Renamed)} (también en el backoffice). Para corregir uno: stratum backoffice entity <Entidad> --label \"Nombre=Texto\"");
        }

        foreach (var note in result.Notes)
        {
            output.WriteLine($"⚠ {note}");
        }

        output.WriteLine("  Cómo está cada una: stratum web pages. Para diseñarlas: stratum web edit");
        return 0;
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
