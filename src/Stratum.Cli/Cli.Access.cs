using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Core.Model;

namespace Stratum.Cli;

/// <summary>"stratum access": who can do what, by roles, only with their own or without signing in (1.7).</summary>
internal static partial class Cli
{
    private const string AccessUsage = """
        Uso: stratum access [list]                                                        [--path <sistema o servicio>]
             stratum access set <Entidad> <acciones> --roles employee[,admin] [--own customer] [--owner <campo>] [--path <servicio>] [--dry-run]
             stratum access set <Entidad> read --public
             stratum access owner <Entidad> <campo> [--claim email]                       de quién es cada uno (stratum access owner <Entidad>: opciones)
             stratum access off <Entidad>                                                 cualquiera con sesión puede todo, como antes
             stratum access backoffice <roles> | off                                      [--path <sistema>]   quién entra en /backoffice/

          acciones: read, create, update, delete, una operación (Confirm) o all; varias, separadas por comas
          --roles   los que pueden con todos; signed-in: cualquiera con sesión
          --own     los que pueden solo con lo suyo (antes, di de quién es cada uno: owner)
          --public  sin iniciar sesión (solo para ver)
          --nobody  nadie, salvo los propios servicios

        Ejemplo, una reserva que el cliente ve, hace y cancela solo si es suya:
          stratum access owner Booking PlayerId.Email
          stratum access set Booking all --roles employee
          stratum access set Booking read,create,Cancel --roles employee --own customer
        """;

    private static int AccessCommand(string[] args, TextWriter output)
    {
        var path = ".";
        string? roles = null, own = null, claim = null, owner = null;
        bool isPublic = false, nobody = false, dryRun = false;
        var words = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--roles" or "--role": roles = Value(args, ref i, args[i]); break;
                case "--own": own = Value(args, ref i, args[i]); break;
                case "--owner": owner = Value(args, ref i, args[i]); break;
                case "--claim": claim = Value(args, ref i, args[i]); break;
                case "--public": isPublic = true; break;
                case "--nobody": nobody = true; break;
                case "--dry-run": dryRun = true; break;
                case "-h" or "--help": output.WriteLine(AccessUsage); return 0;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'.\n{AccessUsage}");
                    }

                    words.Add(args[i]);
                    break;
            }
        }

        switch (words.FirstOrDefault() ?? "list")
        {
            case "list" when words.Count <= 1:
                return ListAccess(path, output);

            case "set" when words.Count == 3:
            {
                if (!isPublic && !nobody && roles is null && own is null)
                {
                    throw new StratumException($"Di quién: --roles employee, --own customer, --public o --nobody.\n{AccessUsage}");
                }

                if ((isPublic || nobody) && (roles is not null || own is not null) || isPublic && nobody)
                {
                    throw new StratumException("--public (cualquiera) y --nobody (nadie) van solos: no se combinan con --roles ni --own.");
                }

                var current = ServicePlanner.Load(path);
                var actions = words[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var owned = owner is null ? current : Permissions.SetOwner(current, words[1], owner, claim, Flows.System(path));
                return SaveAccess(path, current, Permissions.SetRules(owned, words[1], actions, isPublic, Permissions.ParseRoles(roles), Permissions.ParseRoles(own)), words[1], dryRun, output);
            }

            case "owner" when words.Count == 2:
            {
                var definition = ServicePlanner.Load(path);
                var entity = ServicePlanner.FindEntity(definition, words[1]);
                output.WriteLine(Permissions.OwnerText(definition, entity) ?? $"No está dicho de quién es cada {entity.Name}.");
                output.WriteLine($"Puede decirlo: {string.Join(", ", Permissions.OwnerOptions(Permissions.Reaching(definition, entity, Flows.System(path)), entity).Select(o => $"{o.Text} ({o.Claim})").DefaultIfEmpty("nada todavía. Hace falta un texto, como su correo, o una referencia a algo que lo tenga"))}");
                return 0;
            }

            case "owner" when words.Count == 3:
            {
                var current = ServicePlanner.Load(path);
                return SaveAccess(path, current, Permissions.SetOwner(current, words[1], words[2] is "none" or "off" ? null : words[2], claim, Flows.System(path)), words[1], dryRun, output);
            }

            case "off" when words.Count == 2:
            {
                var current = ServicePlanner.Load(path);
                return SaveAccess(path, current, Permissions.Set(current, words[1], null), words[1], dryRun, output);
            }

            case "backoffice" when words.Count == 2:
            {
                var name = AspireGenerator.DefaultSystemName(path);
                var chosen = words[1] is "off" or "none" ? [] : Permissions.ParseRoles(words[1]).Where(r => r != AccessRuleSettings.SignedIn).ToList();
                var updated = Permissions.SetBackoffice(path, name, chosen);
                output.WriteLine(chosen.Count == 0 ? "✔ En el backoffice entra cualquiera con sesión." : $"✔ En el backoffice entra solo: {string.Join(", ", chosen)}.");
                foreach (var file in updated)
                {
                    output.WriteLine($"  ~ {file}");
                }

                return 0;
            }

            default:
                throw new StratumException(AccessUsage);
        }
    }

    private static int SaveAccess(string path, ServiceDefinition current, ServiceDefinition updated, string entityName, bool dryRun, TextWriter output)
    {
        if (!current.Features.Auth && updated.Features.Auth)
        {
            output.WriteLine($"ℹ {current.Service.Name} no tenía Autenticación: se activa, porque sin ella no se sabe quién llama. Configura Auth (Authority y Audience), o deja que lo haga stratum identity keycloak.");
        }

        foreach (var copy in (updated.Replicas ?? []).Where(r => (current.Replicas ?? []).Any(c => c.Entity == r.Entity && c.Service == r.Service && c.Properties.Count != r.Properties.Count)))
        {
            output.WriteLine($"ℹ La copia de {copy.Entity} ({copy.Service}) trae ahora también lo que dice de quién es: {string.Join(", ", copy.Properties.Select(p => p.Name))}. " +
                             "Crea su migración (en el Studio: Datos y migraciones); al arrancar se rellena sola.");
        }

        Written(path, current, updated, dryRun, output);
        output.WriteLine();
        PrintAccess(output, updated, ServicePlanner.FindEntity(updated, entityName));
        return 0;
    }

    private static int ListAccess(string path, TextWriter output)
    {
        if (ServiceGenerator.FindDefinition(path) is not null)
        {
            PrintAccess(output, ServicePlanner.Load(path));
            return 0;
        }

        var services = AspireGenerator.Discover(path).Where(s => !s.Definition.IsWorker).ToList();
        foreach (var service in services)
        {
            PrintAccess(output, service.Definition);
        }

        var name = AspireGenerator.DefaultSystemName(path);
        if (BackofficeGenerator.Enabled(path, name))
        {
            output.WriteLine($"Backoffice: {(WorkspaceFile.Load(path).BackofficeRoles is { Count: > 0 } roles ? string.Join(", ", roles) : "cualquiera con sesión")}");
        }

        if (services.All(s => s.Definition.Entities.All(e => e.Access is null)))
        {
            output.WriteLine("\nNingún servicio tiene permisos todavía: quien inicia sesión puede todo. Empieza por stratum access --help.");
        }

        return 0;
    }

    private static void PrintAccess(TextWriter output, ServiceDefinition definition, EntityDefinition? only = null)
    {
        if (only is null)
        {
            output.WriteLine(definition.Service.Name + (definition.Features.Auth ? string.Empty : "  (sin Autenticación: cualquiera puede llamarlo)"));
        }

        foreach (var entity in only is null ? definition.Entities : [only])
        {
            output.WriteLine($"  {entity.Name}");
            foreach (var line in Permissions.Describe(definition, entity))
            {
                output.WriteLine("    " + line);
            }

            foreach (var warning in Permissions.Warnings(definition, entity))
            {
                output.WriteLine("    ⚠ " + warning);
            }
        }
    }
}
