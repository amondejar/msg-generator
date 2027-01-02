using System.Globalization;
using System.Text;
using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Core.GitHub;
using Stratum.Core.Import;
using Stratum.Core.Model;
using Stratum.Core.Processes;
using Stratum.Core.Templating;
using Stratum.Studio;
using Stratum.Studio.State;

namespace Stratum.Cli;

/// <summary>
/// Hand-rolled argument parsing: Phase 1 has a single command and we want zero dependencies.
/// Move to System.CommandLine when the command set grows (add, regen, upgrade...).
/// </summary>
internal static partial class Cli
{
    private const string Usage = """
        Stratum {0} — generador de microservicios .NET

        Uso:
          stratum new <Nombre> [opciones]        Crea un servicio nuevo
          stratum new --from <stratum.json> [opc.]   Crea un servicio a partir de una definición
          stratum add entity <Nombre> --props "Campo:tipo, ..." [--plural <P>] [--db postgres|sqlserver|mongodb] [--path] [--dry-run]
                                                 Añade una entidad con CRUD, EF Core y tests
          stratum entity list [--path <carpeta>]          Entidades del servicio y sus propiedades
          stratum entity update <Entidad> --props "..." [--rename Viejo=Nuevo]... [--path] [--dry-run]
                                                 Cambia las propiedades (las que falten se eliminan)
          stratum entity remove <Entidad> [--delete-own-files] [--path] [--dry-run]
                                                 Elimina una entidad (tus archivos solo con --delete-own-files)
          stratum enum list | add <Nombre> --values "A, B" | update <Nombre> --values "..." | remove <Nombre> [--path] [--dry-run]
                                                 Enumerados del servicio; úsalos como tipo: "Status:OrderStatus" (se guardan como texto)
          stratum type list | add <Nombre> --props "..." | update <Nombre> --props "..." | remove <Nombre> [--path] [--dry-run]
                                                 Tipos de elemento para listas de objetos: "Items:OrderItem[]" (tabla propia)
          stratum valueobject list | add <Nombre> --props "..." | update <Nombre> --props "..." | remove <Nombre> [--path] [--dry-run]
                                                 Value objects: "Price:Money", "Discount:Money?", "Prices:Money[]" (iguales por valor,
                                                 válidos al crearse, en columnas de la entidad); de un campo ("Value:string"), ese valor
          stratum entity operation add <Entidad> <Operación> [--params "..."] [--event <E>] [--publish] [--path] [--dry-run]
                                                 Operación de negocio del agregado (clean-ddd): evento, comando,
                                                 POST /<entidades>/{{id}}/<operación>; la regla la escribes tú.
                                                 --publish: también evento de integración propio (OrderShipped)
          stratum entity operation publish <Entidad> <Operación> [--off] [--path] [--dry-run]
          stratum entity operation remove <Entidad> <Operación> [--path] [--dry-run]
          stratum entity lifecycle <Entidad> [--state <Propiedad> --transition "Op: Origen, Origen -> Destino" ...] [--off]
                                                 Ciclo de vida del agregado (clean-ddd): estado enumerado y qué operación
                                                 lo lleva de qué estados a cuál (sin opciones: lo muestra)
          stratum entity audit <Entidad> [--off] [--path] [--dry-run]
                                                 Historial de cambios: quién, cuándo y cada campo antes y después
                                                 (tabla audit_entries, GET .../{{id}}/history y el backoffice)
          stratum entity convert <Entidad> [--path] [--dry-run]
                                                 Pasa una entidad anterior a 0.10 al formato editable
          stratum feature list|on|off <feature>... [--path <carpeta>] [--dry-run]
                                                 Activa o desactiva features en un servicio existente
                                                 (observability, openApi, resilience, auth, tests, docker, ci, mcp, cache)
          stratum feature convert [--path] [--dry-run]
                                                 Pasa un Program.cs anterior a 0.12 a StratumWiring.g.cs
          stratum messaging on --broker kafka|azureServiceBus|inMemory [--path] [--dry-run]
          stratum messaging off [--path] [--dry-run]
                                                 Eventos de integración entre servicios (outbox, inbox, reintentos)
          stratum events on|off <Entidad>... [--path] [--dry-run]
                                                 Publica <Entidad>Created/Updated/Deleted para otros servicios
          stratum subscribe <carpeta del publicador> <Entidad>[.Created|.Updated|.Deleted] [--path] [--dry-run]
                                                 Este servicio escucha eventos de otro (contrato + handler tuyo)
          stratum subscribe --sync [--prune] [--path] [--dry-run]
                                                 Vuelve a copiar los contratos si los publicadores cambiaron
                                                 (--prune quita las de eventos que ya no se publican)
          stratum unsubscribe <Publicador> <Entidad>[.<Evento>] [--path] [--dry-run]
          stratum import openapi <fichero|URL> [--name <S>] [-o <carpeta>] [--path <servicio>] [--dry-run]
                                                 Servicio (o entidades nuevas) desde una especificación OpenAPI
          stratum events map [--path <sistema>]          Quién publica y quién escucha cada evento
          stratum events asyncapi [--path] [-o <fichero>] AsyncAPI 3.1 de los eventos (asyncapi.yaml, o .json)
          stratum events check [--path <sistema>] [--against <rama|etiqueta>]
                                                 ¿Algún servicio espera de un evento lo que ya no llega? (código 1 si se rompe)
                                                 Con --against (lo desplegado: origin/main, v1.4.0): los mensajes que
                                                 aún están en el broker y los servicios de esa versión durante el despliegue
          stratum service remove <carpeta del servicio> [--path <sistema>] [--keep-files] [--drop-database] [--yes]
                                                 Elimina un servicio y lo que cuelga de él (suscripciones de otros
                                                 servicios, AppHost, stratum.workspace.json). Sin --yes solo lo muestra
          stratum workspace list|add <carpeta>|remove <carpeta> [--path <sistema>]
                                                 Servicios de otras carpetas que forman parte del sistema
                                                 (stratum.workspace.json; los usan stratum aspire y stratum studio)
          stratum migration review [--path <carpeta>] [--dry-run]
          stratum migration undo [--revert] [--offline] [--path <servicio>] [--system <carpeta del sistema>]
                                                 Revisa la última migración de EF Core: aplica los renombrados
                                                 (RenameColumn) y avisa de lo que borra datos
          stratum migration check --against <rama|etiqueta> [--path <sistema|servicio>]
                                                 ¿Funcionaría la versión desplegada con la base de datos migrada (volver
                                                 atrás, o las dos a la vez al desplegar)? (código 1 si no)
          stratum aspire [--name <Sistema>] [--path <carpeta>]
                                                 AppHost de Aspire con todos los servicios de la carpeta
          stratum studio [--path <carpeta>] [--port 5150] [--no-browser]
                                                 Editor visual en el navegador
          stratum mcp [--path <sistema>] [--package-source <carpeta>]
                                                 Servidor MCP (stdio) para asistentes de IA: Claude, Copilot, Cursor
          stratum mcp config [--path <sistema>]          Configuración para Claude Desktop, Claude Code, VS Code y Cursor
          stratum templates list [--path <carpeta>]        Plantillas de Stratum y del equipo (.stratum/templates)
          stratum templates eject <set>[/<archivo>] [--path <carpeta>] [--force]
                                                 Copia plantillas a .stratum/templates para personalizarlas
          stratum upgrade [--path <servicio o sistema>] [--to <versión>] [--dry-run]
                                                 Actualiza los paquetes Stratum.* de un servicio existente
          stratum verify [--fix] [--path <servicio o sistema>]
                                                 ¿El código generado es el que generan los modelos? Un .g.cs editado
                                                 a mano, un stratum.json sin regenerar o lo que sobra (código 1; CI;
                                                 código 2 si solo es otra versión de Stratum)
          stratum diff [--base <rama>] [--markdown] [--path <servicio o sistema>]
                                                 Plan del cambio de una rama: qué cambia en los modelos respecto a la
                                                 base (main), qué rompe (API, eventos) y si falta migración (PR en CI)
          stratum owners [set <@usuario|@org/equipo|email>... | clear] [--system] [--path <servicio o sistema>]
                                                 Responsables de cada servicio (o del sistema): .github/CODEOWNERS
          stratum merge [--prefer ours|theirs] [--no-migrations] [--dry-run] [--path <carpeta>]
                                                 Tras un git merge/rebase con conflictos: fusiona los stratum.json por
                                                 significado, regenera lo generado (servicios, AppHost) y rehace el
                                                 snapshot de EF si las dos ramas traen migraciones
          stratum rule list | set <Entidad|Tipo>.<Propiedad> [--min-length N] [--max-length N] [--format email|url|phone|none]
                     [--pattern <regex>] [--example <valor>] [--min N] [--max N] | clear <Entidad|Tipo>.<Propiedad> [--path] [--dry-run]
                                         Validación de una propiedad: longitud, formato, patrón, rango (API 400, dominio y columna)
          stratum rule set <Entidad>.<Propiedad> --requires "Status = Active" [--requires-message <texto>]
                                         Solo se puede elegir una fila de la copia de otro servicio que lo cumpla (al crear, o al cambiarla)
          stratum check [--build | --test] [--markdown] [--path <sistema>]  El veredicto: generado, reglas, contratos, requisitos y tests
          stratum rules [init | add … | allow … | remove <regla>]  Reglas de arquitectura del sistema y lo que las rompe
          stratum eject --output <carpeta nueva> [--build] [--path <sistema>]  El sistema sin Stratum: un proyecto .NET normal, en otra carpeta
          stratum clean  [--path <sistema>]         Borra bin y obj de los proyectos (paquetes restaurados con otra versión de .NET)
          stratum deploy [list] | add docker|azure [--public-url https://...] | remove docker|azure | url <https://...|none> | monitoring on|off | backups on|off  [--path <sistema>]
          stratum deploy github [on [--manual] | off | now [<versión>]]     desplegar en tu servidor Linux desde GitHub
                                                 Dónde se despliega el sistema (Docker Compose, Azure Container Apps)
          stratum gateway [status] | on [proxy|bff] | off  [--path <sistema>]
                                                 Gateway único (YARP) delante de los servicios: la puerta del frontend (BFF)
          stratum monolith [status] | on | off | extract <Servicio> | include <Servicio>  [--move-data [--yes]]  [--path <sistema>]
          stratum update [--yes]   Comprueba si hay una versión nueva de Stratum en nuget.org; con --yes la instala
          stratum ps               Lo que Stratum tiene en marcha en este equipo: Studios, servidores MCP y lo que han arrancado
          stratum stop <PID>... | --left | --all   Lo cierra, con lo que arrancó (--left: solo lo que quedó suelto de otra sesión)
          stratum backoffice [status] | on | off | repair | entity <Entidad> [--display P] [--columns "..."] [--hide "..."] [--label "P=Texto"] [--groups "Título: a, b; ..."] [--reset]  [--path <sistema>]
                                                 Backoffice del sistema (React + Vite) servido por el gateway en /backoffice/
                                                 repair: instala de cero sus paquetes de npm, si se quedaron a medias
          stratum web [status] | on | off | update | pages [add [<Entidad>...]] | edit  [--path <sistema>]
                                                 La web pública del sistema: se diseña con Lienzo y la sirve el gateway en /
                                                 pages: las páginas que tiene, qué les falta y las que propone según los permisos
          stratum scenario list | check [nombre] | run [nombre...] [--report junit.xml] | new "<nombre>"  [--path <sistema>]
                                                 Escenarios: flujos de negocio de punta a punta contra el sistema arrancado
          stratum github check | detect | connect | repos | link <usuario/repo> | status | publish [--owner <usuario|org>] [--layout system|service] [--public] [--yes]
                         | save "<mensaje>" [--direct] [--services a,b] | update | clone <usuario/repo> [carpeta] | hooks [on|off]  [--path <sistema>]
                                                 Monolito modular: los servicios como módulos de un solo proceso (dentro del gateway)
          stratum database [list] | drop <base> [--yes] | schema <Servicio>  [--path <sistema>]
                                                 Bases de datos de los contenedores del sistema; borra las que ya no usa ningún servicio
          stratum cache [status] | on [--entity <Entidad>]... | off [--entity <Entidad>]...  [--path <servicio>] [--dry-run]
                                                 Caché de las lecturas de las entidades (GET y listas), olvidada al guardarlas
          stratum cache store redis|valkey|garnet  [--path <sistema>]
                                                 Servidor de caché del sistema en Aspire (Redis por defecto)
          stratum identity [status] | keycloak | none  [--path <sistema>]
                                                 Proveedor de identidad local (Keycloak) para el BFF y los servicios, en aspire run
          stratum identity registration on [--role <rol>] | off  [--path <sistema>]
                                                 Registro de clientes: cada uno crea su cuenta y confirma su correo
          stratum replica list | add <carpeta del publicador> <Entidad> [--fields "Name, Email"]
                        | fields <carpeta del publicador> <Entidad> --fields ... | remove <Publicador>.<Entidad>  [--path] [--dry-run]
                                                 Copia local de una entidad de otro servicio, al día con sus eventos
          stratum relation list | add <Entidad>[.<Propiedad>] <Destino> [--one-to-one | --many] [--optional] [--on-delete restrict|cascade|set-null]
                         | update <Entidad>.<Propiedad> [--one-to-one|--one-to-many] [--optional|--required] [--on-delete ...]
                         | compose <Entidad>.<Propiedad> <TipoDeElemento> [--list] [--optional] | remove <Entidad>.<Propiedad>  [--path] [--dry-run]
                                                 Relaciones entre entidades del servicio (1–N, 1–1, N–M, composición)
          stratum job list | add <Nombre> --every 1h | remove <Nombre> [--delete-own-files]  [--path] [--dry-run]
                                                 Tareas programadas: código tuyo cada intervalo (30s, 5m, 1h, 1d, 1h30m)
          stratum process list | show <Proceso> | set <Proceso> --entity <Entidad> --step "Payment: 15m -> Cancel" --on "Payment: Confirm -> completed"
                        | remove <Proceso>  [--path] [--dry-run]   | running [--stuck] | retry <Servicio> <id>
                                                 Procesos de varios pasos entre servicios: qué espera cada uno, cuánto, y qué se deshace
          stratum access list | set <Entidad> <acciones> --roles employee [--own customer] | set <Entidad> read --public | owner <Entidad> PlayerId.Email
                       | off <Entidad>  [--path] [--dry-run]   | backoffice <roles> | off
                                                 Permisos: quién puede hacer qué, quién solo con lo suyo y qué se ve sin iniciar sesión
          stratum spec [--path <servicio o sistema>] [--dry-run]
                                                 Especificación e historias de usuario en docs/ (para personas y modelos)
          stratum story list | show <ID> | new "<título>" [--as <rol>] [--want <qué>] [--so <beneficio>]
                      | plan <ID> [--apply] | check [<ID>] [--run] | status <ID> <estado>  [--path <servicio o sistema>]
                                                 Historias (spec-driven): reglas y escenarios, el plan del modelo, las
                                                 tareas que quedan y la verificación de cada escenario con sus tests
          stratum change list [--all] | show <ID> | new "<título>" [--services a,b] [--why <por qué>] | plan <ID> [--apply]
                       | analyze [<ID>] | check [<ID>] [--run] | task <ID> "<tarea>" [--undo] | status <ID> <estado>
                       | undo <ID> [--apply] [--force]
                                                 deshace un cambio aplicado: el sistema como estaba (con --force, tu
                                                 código se guarda en la carpeta del cambio)
                       | archive <ID> [--force] | prompt <ID> | propose <ID> --from <propuesta.json> [--apply]
                       | test <ID> "<escenario>" [--from <test.json>] [--apply]  [--path <sistema>]
                                                 Cambios (spec-driven, como OpenSpec): propuesta, requisitos con
                                                 escenarios, diseño (comandos del modelo por servicio) y tareas; al
                                                 verificarlos se archivan y pasan a la spec viva (docs/specs)
          stratum handler <Entidad.Evento> [--from <handler.json>] [--apply] [--path <servicio>]
                                                 Escribe un handler tuyo (crear una entidad o ejecutar su acción) y la
                                                 consulta que necesita; sin --apply, solo lo enseña
          stratum model apply --from <stratum.json> [--path <servicio>] [--dry-run]
                                                 Lleva el servicio a esa definición entera (lo que guarda el modo cambio
                                                 del Studio): el mismo plan que «Revisar y aplicar»
          stratum --version

        Opciones:
          -o, --output <carpeta>   Carpeta de salida (por defecto ./<Nombre>)
              --force              Sobrescribe si la carpeta no está vacía
              --dry-run            Muestra los archivos sin escribirlos
              --no-consumers       Al cambiar los eventos que publica un servicio, no actualiza los que
                                   los escuchan (por defecto siguen el cambio: contrato, réplica, renombrados)
              --architecture <a>   vertical-slice (por defecto) o clean-ddd
              --worker             Servicio sin API pública: reacciona a eventos, réplicas y tareas
                                   programadas (con base de datos: --db postgres|sqlserver|mongodb)
              --package-source <carpeta>
                                   Usa paquetes Stratum.* empaquetados en local (antes de publicarlos
                                   en nuget.org). Genera un nuget.config con source mapping.

        Features (activas por defecto salvo auth y mcp):
          --[no-]observability     OpenTelemetry: trazas, métricas y logs
          --[no-]openapi           Documento OpenAPI + Scalar (/scalar)
          --[no-]resilience        Reintentos/timeout/circuit breaker en HttpClient
          --[no-]auth              JWT bearer, autenticado por defecto      (off)
          --[no-]mcp               Servidor MCP en /mcp con las entidades   (off)
          --[no-]cache             Caché de lecturas (HybridCache + Redis)  (off)
          --[no-]tests             Tests de integración
          --[no-]docker            Dockerfile
          --[no-]ci                GitHub Actions

        Siempre incluido: estructura de solución, Central Package Management, health checks,
        ProblemDetails, correlation id, logs estructurados y configuración validada.
        Lo común llega como paquetes Stratum.ServiceDefaults.*: 'stratum upgrade' lo actualiza sin regenerar.

        Tipos de --props: string, int, long, decimal, bool, guid, date, datetime. Añade ? si es opcional.
        Referencia a otra entidad del servicio (clave ajena): "CustomerId:Customer" (o "CustomerId:Customer?").
        Enumerado del servicio (stratum enum add): "Status:OrderStatus".
        Listas: "Tags:string[]", "Statuses:OrderStatus[]" o de objetos "Items:OrderItem[]" (stratum type add OrderItem --props "..."; un tipo de elemento puede llevar value objects: "UnitPrice:Money").
          stratum add entity Product --props "Name:string, Price:decimal, Description:string?"
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        if (args.Length > 0 && args[0] == "studio")
        {
            return await Studio(args[1..], output).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == "mcp")
        {
            return await Mcp(args[1..]).ConfigureAwait(false);
        }

        return Run(args, output);
    }

    public static int Run(string[] args, TextWriter output)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            output.WriteLine(Usage, StratumInfo.Version);
            return 0;
        }

        if (args[0] is "--version" or "-v")
        {
            output.WriteLine(StratumInfo.Version);
            return 0;
        }

        // --no-consumers (any command that changes a service): the services that listen to its events don't follow it.
        if (args.Contains("--no-consumers"))
        {
            args = [.. args.Where(a => a != "--no-consumers")];
            ConsumerFollowing.Enabled = false;
        }

        return args[0] switch
        {
            "new" => New(args[1..], output),
            "upgrade" => Upgrade(args[1..], output),
            "add" => Add(args[1..], output),
            "entity" => Entity(args[1..], output),
            "migration" => Migration(args[1..], output),
            "feature" => Feature(args[1..], output),
            "messaging" => Messaging(args[1..], output),
            "events" => Events(args[1..], output),
            "workspace" => WorkspaceCommand(args[1..], output),
            "service" => ServiceCommand(args[1..], output),
            "subscribe" => Subscribe(args[1..], output, subscribe: true),
            "unsubscribe" => Subscribe(args[1..], output, subscribe: false),
            "aspire" => Aspire(args[1..], output),
            "merge" => Merge(args[1..], output),
            "verify" => Verify(args[1..], output),
            "diff" => Diff(args[1..], output),
            "owners" => Owners(args[1..], output),
            "deploy" => Deploy(args[1..], output),
            "clean" => Clean(args[1..], output),
            "eject" => Eject(args[1..], output),
            "rules" => RulesCommand.Run(args[1..], output),
            "adopt" => AdoptCommand.Run(args[1..], output),
            "check" => Check(args[1..], output),
            "gateway" => Gateway(args[1..], output),
            "monolith" => Monolith(args[1..], output),
            "github" => GitHub(args[1..], output),
            "scenario" or "scenarios" => Scenarios(args[1..], output),
            "backoffice" => Backoffice(args[1..], output),
            "web" => WebCommand(args[1..], output),
            "update" => UpdateStratum(args[1..], output),
            "ps" => ListProcesses(args[1..], output),
            "handler" => WriteHandler(args[1..], output),
            "stop" => StopProcesses(args[1..], output),
            "identity" => Identity(args[1..], output),
            "cache" => CacheCommand(args[1..], output),
            "database" => Database(args[1..], output),
            "templates" => Templates(args[1..], output),
            "import" => Import(args[1..], output),
            "enum" => Enums(args[1..], output),
            "type" => Types(args[1..], output),
            "valueobject" or "value-object" or "vo" => Types(args[1..], output, valueObjects: true),
            "spec" => Spec(args[1..], output),
            "story" or "stories" => Story(args[1..], output),
            "change" or "changes" => Change(args[1..], output),
            "model" => Model(args[1..], output),
            "relation" => RelationCommand(args[1..], output),
            "rule" => RuleCommand(args[1..], output),
            "replica" => ReplicaCommand(args[1..], output),
            "job" => JobCommand(args[1..], output),
            "process" or "processes" => ProcessCommand(args[1..], output),
            "access" or "permissions" => AccessCommand(args[1..], output),
            _ => throw new StratumException($"Comando desconocido '{args[0]}'. Usa 'stratum --help'."),
        };
    }

    private static int New(string[] args, TextWriter output)
    {
        string? name = null, outputDir = null, from = null, packageSource = null, architecture = null, db = null;
        bool force = false, dryRun = false, worker = false;
        var overrides = new List<(string Feature, bool Enabled)>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-o" or "--output":
                    outputDir = Value(args, ref i, arg);
                    break;
                case "--from":
                    from = Value(args, ref i, arg);
                    break;
                case "--package-source":
                    packageSource = Value(args, ref i, arg);
                    if (!Directory.Exists(packageSource))
                    {
                        throw new StratumException($"La carpeta de paquetes '{packageSource}' no existe. Créala con 'dotnet pack Stratum.slnx -c Release -o <carpeta>'.");
                    }

                    break;
                case "--force":
                    force = true;
                    break;
                case "--architecture" or "-a":
                    architecture = Architectures.Validate(Value(args, ref i, arg).ToLowerInvariant());
                    break;
                case "--worker":
                    worker = true;
                    break;
                case "--db":
                    db = Value(args, ref i, arg).ToLowerInvariant();
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "-h" or "--help":
                    output.WriteLine(Usage, StratumInfo.Version);
                    return 0;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                    {
                        var enabled = !arg.StartsWith("--no-", StringComparison.Ordinal);
                        var feature = enabled ? arg[2..] : arg[5..];
                        overrides.Add((ResolveFeature(feature, arg), enabled));
                    }
                    else if (name is null)
                    {
                        name = arg;
                    }
                    else
                    {
                        throw new StratumException($"Argumento inesperado '{arg}'.");
                    }

                    break;
            }
        }

        var definition = from is not null
            ? LoadDefinition(from, name)
            : new ServiceDefinition
            {
                Service = new ServiceInfo
                {
                    Name = ServiceName.Normalize(name ?? throw new StratumException("Falta el nombre del servicio: stratum new <Nombre>")),
                },
            };

        var features = definition.Features;
        foreach (var (feature, enabled) in overrides)
        {
            features = features.With(feature, enabled);
        }

        definition = definition with
        {
            Features = features,
            Architecture = architecture ?? definition.Architecture,
        };

        if (worker || definition.IsWorker)
        {
            if (architecture is not null && architecture != Architectures.VerticalSlice)
            {
                throw new StratumException("Un worker no tiene entidades ni capas: --worker no se combina con --architecture clean-ddd.");
            }

            var api = overrides.Where(o => o.Enabled && o.Feature is "openApi" or "mcp" or "auth").Select(o => o.Feature).ToList();
            if (api.Count > 0)
            {
                throw new StratumException($"Un worker no tiene API pública: --{string.Join(", --", api)} no aplica.");
            }

            definition = ServiceKinds.AsWorker(definition, db is null ? null : ServicePlanner.ResolveProvider(db, null));
        }
        else if (db is not null)
        {
            throw new StratumException("--db en stratum new solo vale con --worker (un servicio normal elige la base de datos con su primera entidad: stratum add entity ... --db).");
        }

        ModelRules.Validate(definition);
        ServicePlanner.CheckNewService(definition);
        var serviceName = definition.Service.Name;
        outputDir ??= serviceName;
        var team = TeamTemplates.Find(Path.GetDirectoryName(Path.GetFullPath(outputDir))!);
        var files = ServiceGenerator.Generate(definition, new GenerationOptions { LocalPackageSource = packageSource ?? StratumPackages.LocalSource(), Team = team });

        if (dryRun)
        {
            foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                output.WriteLine(file.Path);
            }

            return 0;
        }

        FileWriter.Write(files, outputDir, force);
        PrintSummary(output, definition, files.Count, outputDir);
        PrintTeam(output, team);
        return 0;
    }

    private static int Add(string[] args, TextWriter output)
    {
        if (args.Length == 0 || args[0] != "entity")
        {
            throw new StratumException("Uso: stratum add entity <Nombre> --props \"Campo:tipo, ...\"");
        }

        string? name = null, props = null, plural = null, db = null;
        var path = ".";
        var dryRun = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--props":
                    props = Value(args, ref i, args[i]);
                    break;
                case "--plural":
                    plural = Value(args, ref i, args[i]);
                    break;
                case "--db":
                    db = Value(args, ref i, args[i]).ToLowerInvariant();
                    break;
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (name is null && !args[i].StartsWith('-'))
                    {
                        name = args[i];
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'.");
            }
        }

        var result = EntityAdder.Add(new AddEntityRequest
        {
            ServiceDirectory = path,
            Name = name ?? throw new StratumException("Falta el nombre de la entidad: stratum add entity <Nombre> --props \"...\""),
            Properties = props ?? throw new StratumException("Falta --props \"Campo:tipo, ...\" (p. ej. \"Name:string, Price:decimal\")."),
            Plural = plural,
            Provider = db,
            DryRun = dryRun,
        });

        var entity = result.Entity;
        if (dryRun)
        {
            output.WriteLine($"Vista previa (--dry-run, no se ha escrito nada): entidad {entity.Name} ({result.Provider}) → /api/v1/{ServiceName.ToKebab(entity.Plural)}");
            foreach (var file in result.Created)
            {
                output.WriteLine($"  + {file}");
            }

            foreach (var file in result.Updated)
            {
                output.WriteLine($"  ~ {file}");
            }

            foreach (var warning in result.Warnings)
            {
                output.WriteLine($"⚠ {warning}");
            }

            return 0;
        }

        if (result.TeamTemplates is { } teamRoot)
        {
            output.WriteLine($"  plantillas del equipo: {teamRoot}");
        }

        output.WriteLine($"✔ Entidad {entity.Name} añadida ({result.Provider}) → /api/v1/{ServiceName.ToKebab(entity.Plural)}");
        foreach (var file in result.Created)
        {
            output.WriteLine($"  + {file}");
        }

        foreach (var file in result.Updated)
        {
            output.WriteLine($"  ~ {file}");
        }

        foreach (var warning in result.Warnings)
        {
            output.WriteLine();
            output.WriteLine($"⚠ {warning}");
        }

        output.WriteLine();
        output.WriteLine("Siguientes pasos:");
        var definition = ServiceGenerator.Deserialize(File.ReadAllText(Path.Combine(path, ServiceGenerator.DefinitionFileName)));
        foreach (var line in NextSteps.AfterModelChange(path, definition, $"Add{entity.Name}", path))
        {
            output.WriteLine("  " + line);
        }

        return 0;
    }

    /// <summary>MCP server over stdio: stdout carries only protocol messages, diagnostics go to stderr.</summary>
    private static async Task<int> Mcp(string[] args)
    {
        if (args.Length > 0 && args[0] == "config")
        {
            return McpConfig(args[1..], Console.Out);
        }

        var root = ".";
        string? packageSource = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    root = Value(args, ref i, args[i]);
                    break;
                case "--package-source":
                    packageSource = Path.GetFullPath(Value(args, ref i, args[i]));
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum mcp [--path <sistema>] [--package-source <carpeta>]");
            }
        }

        if (!Directory.Exists(root))
        {
            throw new StratumException($"No existe la carpeta '{Path.GetFullPath(root)}'.");
        }

        // Relative paths in tool calls (and the default folder of a new service) are relative to the system.
        Directory.SetCurrentDirectory(Path.GetFullPath(root));
        root = ".";

        var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false };
        await Console.Error.WriteLineAsync($"stratum mcp {StratumInfo.Version}: sistema {Path.GetFullPath(root)}").ConfigureAwait(false);
        using var registered = StratumProcesses.RegisterCurrent(StratumProcesses.Mcp, "Servidor MCP", root);
        ParentProcess.EndWithIt();
        await new Mcp.McpServer(root, packageSource).RunAsync(input, output).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Configuration snippets for MCP clients, with this installation's paths.</summary>
    private static int McpConfig(string[] args, TextWriter output)
    {
        var root = ".";
        for (var i = 0; i < args.Length; i++)
        {
            root = args[i] == "--path" ? Value(args, ref i, args[i]) : throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum mcp config [--path <sistema>]");
        }

        output.Write(McpClientConfig.Text(Path.GetFullPath(root)));
        return 0;
    }

    private static async Task<int> Studio(string[] args, TextWriter output)
    {
        var path = ".";
        var port = 5150;
        var openBrowser = true;
        string? packageSource = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--port":
                    port = int.TryParse(Value(args, ref i, args[i]), out var p) && p is > 0 and < 65536
                        ? p
                        : throw new StratumException("--port necesita un número entre 1 y 65535.");
                    break;
                case "--no-browser":
                    openBrowser = false;
                    break;
                case "--package-source":
                    packageSource = Path.GetFullPath(Value(args, ref i, args[i]));
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum studio [--path <carpeta>] [--port 5150] [--no-browser]");
            }
        }

        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
        {
            throw new StratumException($"No existe la carpeta '{full}'.");
        }

        // Opened on a service folder: the system is its parent, and that service is opened.
        var isService = ServiceGenerator.FindDefinition(full) is not null;

        // "dotnet run --project .../Stratum.Cli" starts in the project folder, not where you typed it:
        // never turn a .NET project folder into a system of services.
        if (!isService && Directory.EnumerateFiles(full, "*.csproj").Any())
        {
            throw new StratumException(
                $"'{full}' es un proyecto .NET, no una carpeta de servicios (¿lo lanzaste con dotnet run?). " +
                "Indica la carpeta con --path, p. ej.: stratum studio --path C:\\Repos\\servicios");
        }
        var options = new StudioOptions
        {
            Workspace = isService ? Path.GetDirectoryName(full)! : full,
            OpenService = isService ? Path.GetFileName(full) : null,
            PackageSource = packageSource,
            Port = port,
            Tools = new Mcp.McpStudioTools(isService ? Path.GetDirectoryName(full)! : full, packageSource),   // the assistant's
        };

        await NoticeNewVersionAsync(output).ConfigureAwait(false);
        await StudioServer.RunAsync(options, port, openBrowser, output).ConfigureAwait(false);
        return 0;
    }

    private static void PrintTeam(TextWriter output, TeamTemplates? team)
    {
        if (team is null)
        {
            return;
        }

        var custom = team.CustomizedFiles();
        output.WriteLine($"  plantillas del equipo: {team.Root} ({custom.Count} archivo(s), {team.Tokens.Count} token(s))");
    }

    private static int Templates(string[] args, TextWriter output)
    {
        if (args.Length == 0 || args[0] is not ("list" or "eject"))
        {
            throw new StratumException("Uso: stratum templates list | stratum templates eject <set>[/<archivo>]  (sets: " + string.Join(", ", TemplateSource.Sets) + ")");
        }

        var path = ".";
        var force = false;
        string? target = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--force":
                    force = true;
                    break;
                default:
                    if (target is null && !args[i].StartsWith('-'))
                    {
                        target = args[i].Replace('\\', '/').Trim('/');
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'.");
            }
        }

        var team = TeamTemplates.Find(path);
        return args[0] == "list" ? ListTemplates(output, team) : EjectTemplates(output, team, path, target, force);
    }

    private static int ListTemplates(TextWriter output, TeamTemplates? team)
    {
        output.WriteLine(team is null
            ? "Sin plantillas del equipo (crea una con: stratum templates eject <set>/<archivo>)."
            : $"Plantillas del equipo: {team.Root}");
        if (team is not null && team.Tokens.Count > 0)
        {
            output.WriteLine($"  tokens: {string.Join(", ", team.Tokens.Keys.Select(k =>
                "{{" + k + "}}" + (ServiceGenerator.ReservedTokens.Contains(k) ? " (ignorado: es de Stratum)" : string.Empty)))}");
        }

        foreach (var set in TemplateSource.Sets)
        {
            output.WriteLine();
            output.WriteLine($"{set}/");
            var custom = team?.FilesFor(set) ?? new Dictionary<string, string>();
            var embedded = TemplateSource.LoadEmbedded(set).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);

            foreach (var file in embedded.Union(custom.Keys).Order(StringComparer.Ordinal))
            {
                var mark = !custom.TryGetValue(file, out var content) ? "     "
                    : !embedded.Contains(file) ? "[+]  "
                    : string.IsNullOrWhiteSpace(content) ? "[-]  "
                    : "[~]  ";
                output.WriteLine($"  {mark}{file}");
            }
        }

        output.WriteLine();
        output.WriteLine("[~] personalizada por el equipo  [+] añadida por el equipo  [-] desactivada (archivo vacío)");
        return 0;
    }

    private static int EjectTemplates(TextWriter output, TeamTemplates? team, string path, string? target, bool force)
    {
        if (string.IsNullOrEmpty(target))
        {
            throw new StratumException("Indica qué copiar: stratum templates eject service/src/__Service__.Api/Program.cs  (o un set entero: stratum templates eject service)");
        }

        var slash = target.IndexOf('/', StringComparison.Ordinal);
        var set = slash < 0 ? target : target[..slash];
        var file = slash < 0 ? null : target[(slash + 1)..];

        if (!TemplateSource.Sets.Contains(set))
        {
            throw new StratumException($"Set desconocido '{set}'. Sets: {string.Join(", ", TemplateSource.Sets)}.");
        }

        var selected = TemplateSource.LoadEmbedded(set).Where(f => file is null || f.Path == file).ToList();
        if (selected.Count == 0)
        {
            throw new StratumException($"No existe la plantilla '{target}'. Míralas con: stratum templates list");
        }

        var msgFolder = team?.Root ?? Path.Combine(Path.GetFullPath(path), TeamTemplates.FolderName);
        var config = Path.Combine(msgFolder, TeamTemplates.ConfigFile);
        if (!File.Exists(config))
        {
            Directory.CreateDirectory(msgFolder);
            File.WriteAllText(config, """
                {
                  // Tokens of your team, usable as {{Company}} in any template under .stratum/templates.
                  "tokens": {
                    "Company": "MiEmpresa"
                  }
                }

                """);
            output.WriteLine($"  + {Path.GetRelativePath(Path.GetFullPath(path), config)}");
        }

        foreach (var template in selected)
        {
            var destination = Path.Combine(msgFolder, TeamTemplates.TemplatesFolder, set, template.Path);
            if (File.Exists(destination) && !force)
            {
                output.WriteLine($"  = {set}/{template.Path} (ya existe; --force para sobrescribir)");
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, template.Content);
            output.WriteLine($"  + {Path.GetRelativePath(Path.GetFullPath(path), destination)}");
        }

        output.WriteLine();
        output.WriteLine("Edítalas y haz commit de .stratum: stratum new, stratum add entity y stratum studio las usarán en todo el repo.");
        output.WriteLine("Un archivo vacío desactiva esa plantilla; un archivo nuevo se añade a lo que genera Stratum.");
        return 0;
    }

    /// <summary>"stratum diff": what the branch changes in the models against its base (the plan of a pull request).</summary>
    private static int Diff(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum diff [--base <rama>] [--markdown] [--fail-on-breaking] [--path <servicio o sistema>]";
        var path = ".";
        string? baseRef = null;
        var markdown = false;
        var failOnBreaking = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--base": baseRef = Value(args, ref i, args[i]); break;
                case "--markdown": markdown = true; break;
                case "--fail-on-breaking": failOnBreaking = true; break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default: throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        baseRef ??= DefaultBase(path);
        var diffs = ModelDiff.Against(path, baseRef);
        output.Write(markdown ? ModelDiff.Markdown(diffs, baseRef) : ModelDiff.Text(diffs, baseRef));
        return failOnBreaking && diffs.Any(d => d.Changes.Any(c => c.Breaking) || d.Impacts.Any(x => x.Breaking)) ? 1 : 0;

        static string DefaultBase(string folder)
        {
            var head = Stratum.Core.GitHub.GitHubTools.Git(Path.GetFullPath(folder), "symbolic-ref", "--short", "refs/remotes/origin/HEAD");
            if (head.Ok && head.Output.Trim().Length > 0)
            {
                return head.Output.Trim();   // origin/main
            }

            return Stratum.Core.GitHub.GitHubTools.Git(Path.GetFullPath(folder), "rev-parse", "--verify", "--quiet", "origin/main").Ok ? "origin/main" : "main";
        }
    }

    /// <summary>"stratum owners": who owns each service (and the system), written to .github/CODEOWNERS.</summary>
    private static int Owners(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum owners [set <@usuario|@org/equipo|email>... | clear] [--system] [--path <servicio o sistema>]";
        var path = ".";
        var system = false;
        string? action = null;
        var values = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--system": system = true; break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                case "set" or "clear" when action is null: action = args[i]; break;
                default:
                    if (action == "set" && !args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        values.Add(args[i]);
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var full = Path.GetFullPath(path);
        var isService = ServiceGenerator.FindDefinition(full) is not null;
        if (system && isService)
        {
            full = Path.GetDirectoryName(full) ?? full;   // the system of that service
            isService = false;
        }

        if (action is not null)
        {
            var owners = action == "set" ? CodeOwners.Parse(values) : [];
            if (action == "set" && owners.Count == 0)
            {
                throw new StratumException(usage);
            }

            if (isService)
            {
                var current = ServicePlanner.Load(full);
                var updated = current with { Service = current.Service with { Owners = owners.Count == 0 ? null : owners } };
                ServicePlanner.Plan(full, current, updated, new GenerationOptions { Team = TeamTemplates.Find(full) }).Apply();
                output.WriteLine(owners.Count == 0 ? $"{current.Service.Name} ya no tiene responsables." : $"Responsables de {current.Service.Name}: {string.Join(' ', owners)}");
            }
            else if (system)
            {
                WorkspaceFile.SaveOwners(full, owners);
                output.WriteLine(owners.Count == 0 ? "El sistema ya no tiene responsables." : $"Responsables del sistema: {string.Join(' ', owners)}");
            }
            else
            {
                throw new StratumException("Indica de quién: --path <servicio>, o --system para los del sistema (AppHost, gateway, backoffice).");
            }

            foreach (var file in CodeOwners.Update(full))
            {
                output.WriteLine($"  ↻ {Path.GetRelativePath(Directory.GetCurrentDirectory(), file).Replace('\\', '/')}");
            }

            return 0;
        }

        // List them.
        if (isService)
        {
            var definition = ServicePlanner.Load(full);
            output.WriteLine($"{definition.Service.Name}: {(definition.Service.Owners is { Count: > 0 } own ? string.Join(' ', own) : "sin responsables")}");
            return 0;
        }

        var systemOwners = WorkspaceFile.Load(full).Owners ?? [];
        output.WriteLine($"Sistema: {(systemOwners.Count > 0 ? string.Join(' ', systemOwners) : "sin responsables")}");
        foreach (var (name, folder, own) in CodeOwners.List(full))
        {
            output.WriteLine($"  {name} ({folder}): {(own.Count > 0 ? string.Join(' ', own) : systemOwners.Count > 0 ? "los del sistema" : "sin responsables")}");
        }

        return 0;
    }

    private static int Verify(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum verify [--fix] [--path <servicio o sistema>]";
        var path = ".";
        var fix = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--fix": fix = true; break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default: throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var results = GeneratedCodeVerifier.Verify(path);
        foreach (var result in results)
        {
            if (result.Ok)
            {
                output.WriteLine($"✔ {result.Name}: el código generado es el de su modelo");
                continue;
            }

            output.WriteLine($"✕ {result.Name}:");
            foreach (var issue in result.Issues)
            {
                output.WriteLine($"    {issue.Path}: {issue.Problem}");
            }
        }

        var failed = results.Where(r => !r.Ok).ToList();
        if (failed.Count == 0)
        {
            return 0;
        }

        if (failed.All(f => f.VersionNote is not null))
        {
            output.WriteLine();
            output.WriteLine("Verifica cada servicio con la versión de Stratum que lo generó (la de su stratum.json), como hace el CI.");
            return 2;   // only another version: the git hooks let it pass (0.83), the CI fails as with 1
        }

        if (!fix)
        {
            output.WriteLine();
            output.WriteLine(failed.Any(f => f.Issues.Any(i => i.Problem.StartsWith("editado a mano", StringComparison.Ordinal)))
                ? "Lleva lo editado a mano a las clases partial y regenera: stratum verify --fix (lo editado en los .g.cs se pierde)."
                : "Regenera lo que no corresponde: stratum verify --fix");
            return 1;
        }

        foreach (var done in GeneratedCodeVerifier.Fix(failed))
        {
            output.WriteLine($"  ↻ {done}");
        }

        var again = GeneratedCodeVerifier.Verify(path).Where(r => !r.Ok).ToList();
        foreach (var result in again)
        {
            output.WriteLine($"✕ {result.Name}: {string.Join("; ", result.Issues.Select(i => $"{i.Path}: {i.Problem}"))}");
        }

        output.WriteLine(again.Count == 0 ? "✔ Regenerado: el código generado es el de sus modelos." : string.Empty);
        return again.Count == 0 ? 0 : 1;
    }

    private static int Merge(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum merge [--prefer ours|theirs] [--no-migrations] [--dry-run] [--path <carpeta>]";
        var path = ".";
        var options = new MergeOptions();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": options = options with { DryRun = true }; break;
                case "--no-migrations": options = options with { Migrations = false }; break;
                case "--prefer":
                    options = options with
                    {
                        Prefer = Value(args, ref i, args[i]).ToLowerInvariant() switch
                        {
                            "ours" or "head" => MergePreference.Ours,
                            "theirs" => MergePreference.Theirs,
                            var other => throw new StratumException($"--prefer {other}: usa ours (HEAD) o theirs (lo que entra)."),
                        },
                    };
                    break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default: throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var outcome = MergeResolver.Resolve(path, options);
        if (outcome.NothingToDo)
        {
            output.WriteLine("No hay ninguna fusión a medias: git no tiene archivos en conflicto.");
            return 0;
        }

        var dry = options.DryRun ? " (simulación: no se ha cambiado nada)" : string.Empty;
        output.WriteLine($"▶ {outcome.Operation} con conflictos en {outcome.Root}{dry}");
        if (outcome.Resolved.Count > 0)
        {
            output.WriteLine($"✔ {outcome.Resolved.Count} archivo(s) resueltos{(options.DryRun ? string.Empty : " y añadidos a git")}:");
            foreach (var file in outcome.Resolved)
            {
                output.WriteLine($"    {file}");
            }
        }

        foreach (var note in outcome.Notes)
        {
            output.WriteLine(note.StartsWith(' ') ? $"    {note}" : $"  · {note}");
        }

        foreach (var model in outcome.ModelConflicts)
        {
            output.WriteLine();
            output.WriteLine($"✕ {model.Service}: las dos ramas cambian lo mismo de su modelo de forma distinta:");
            foreach (var conflict in model.Conflicts)
            {
                output.WriteLine($"    {conflict.Describe()}");
            }

            output.WriteLine("  Decide: stratum merge --prefer ours (lo de HEAD) o --prefer theirs (lo que entra), o edita su stratum.json y vuelve a ejecutarlo.");
        }

        if (outcome.Remaining.Count > 0)
        {
            output.WriteLine();
            output.WriteLine($"⚠ {outcome.Remaining.Count} archivo(s) siguen en conflicto:");
            foreach (var group in outcome.Remaining.GroupBy(r => r.Reason))
            {
                if (group.Count() > 4)
                {
                    output.WriteLine($"    {group.Count()} archivos: {group.Key}");
                    output.WriteLine($"      ({string.Join(", ", group.Take(3).Select(r => Path.GetFileName(r.Path)))}...)");
                    continue;
                }

                foreach (var (file, reason) in group)
                {
                    output.WriteLine($"    {file}: {reason}");
                }
            }
        }

        output.WriteLine();
        var next = outcome.Operation == "rebase" ? "git rebase --continue" : outcome.Operation == "cherry-pick" ? "git cherry-pick --continue" : "git commit";
        output.WriteLine(outcome.Done
            ? $"Listo. Compila y prueba (dotnet build, dotnet test), y termina: {next}"
            : $"Resuelve lo que queda, git add, y después: {next}");
        return outcome.Done || options.DryRun ? 0 : 1;
    }

    private static int Aspire(string[] args, TextWriter output)
    {
        var root = ".";
        string? name = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    root = Value(args, ref i, args[i]);
                    break;
                case "--name":
                    name = Value(args, ref i, args[i]);
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum aspire [--name <Sistema>] [--path <carpeta>]");
            }
        }

        // A service folder is not a system: run it from the folder that contains the services.
        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. Ejecuta 'stratum aspire' en la carpeta que contiene tus servicios (o usa --path).");
        }

        var appHostName = ServiceName.Normalize(name ?? AspireGenerator.DefaultSystemName(root));
        var services = AspireGenerator.Discover(root);
        var result = AspireGenerator.Generate(root, appHostName, services);

        output.WriteLine($"✔ {result.AppHostName} con {services.Count} servicio(s)");
        foreach (var service in services)
        {
            var db = service.Definition.Persistence?.Provider is { } provider ? $" + {provider} ({service.ResourceName}-db)" : string.Empty;
            output.WriteLine($"  · {service.ResourceName,-20} {service.RelativeDirectory}{db}");
        }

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
            output.WriteLine($"  ⚠ {note}");
        }

        if (result.Gateway is not null)
        {
            output.WriteLine($"  · {GatewayGenerator.ProjectName(result.AppHostName[..^".AppHost".Length])}: rutas al día (stratum gateway para verlas)");
        }

        if (result.Identity is not null)
        {
            output.WriteLine($"  · Keycloak local en aspire run: http://localhost:{IdentityGenerator.KeycloakPort}, usuario demo / demo (stratum identity para más)");
        }

        output.WriteLine();
        output.WriteLine("Siguientes pasos (necesitas Docker o Podman para las bases de datos):");
        output.WriteLine("  aspire run                                    # o: dotnet run --project " + result.AppHostName);
        output.WriteLine("  El dashboard muestra servicios, trazas, métricas y logs de todos ellos.");
        return 0;
    }

    private static int Deploy(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum deploy [list] | add docker|azure [--public-url https://<nombre>] | remove docker|azure | url <https://<nombre>|none> | monitoring on|off | backups on|off [--keep <días>] [--copy-to <nombre>:<carpeta>|none] | github [on [--manual] | off | now [<versión>]]  [--path <carpeta del sistema>]";
        var root = ".";
        string? publicUrl = null, keep = null, copyTo = null;
        var manual = false;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": root = Value(args, ref i, args[i]); break;
                case "--manual": manual = true; break;
                case "--keep": keep = Value(args, ref i, args[i]); break;
                case "--copy-to": copyTo = Value(args, ref i, args[i]); break;
                case "--public-url": publicUrl = Value(args, ref i, args[i]); break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(positional.Count == 2 && positional[0] == "github" ? args[i] : args[i].ToLowerInvariant());   // a tag keeps its case
                    break;
            }
        }

        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. El despliegue es del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
        }

        var action = positional.Count == 0 ? "list" : positional[0];
        var name = AspireGenerator.DefaultSystemName(root);
        var current = AspireGenerator.Deploy(root, name);
        if (action == "list")
        {
            if (current.Count == 0)
            {
                output.WriteLine("El sistema no tiene destinos de despliegue. Añade uno: stratum deploy add docker (Docker Compose) o stratum deploy add azure (Azure Container Apps).");
                return 0;
            }

            PrintDeploy(output, current, AspireGenerator.PublicUrl(root, name), $"{name}.AppHost");
            if (AspireGenerator.Monitoring(root, name))
            {
                output.WriteLine($"    Monitorización: Grafana en {AspireGenerator.PublicUrl(root, name)}/grafana (stratum deploy monitoring off para quitarla).");
            }

            if (ServerBackups.Of(root, name) is { } kept)
            {
                output.WriteLine($"    Copias de seguridad: cada noche y antes de cada despliegue, {kept.KeepDays} días{(kept.CopyTo is null ? ", solo en el servidor" : $", y en {kept.CopyTo}")} (stratum deploy backups).");
            }
            else if (AspireGenerator.PublicUrl(root, name) is not null)
            {
                output.WriteLine("    Copias de seguridad: ninguna (stratum deploy backups on).");
            }

            return 0;
        }

        if (action == "github")
        {
            return DeployFromGitHub(root, positional, manual, usage, output);
        }

        // The server's public address ("stratum deploy url https://..."): Caddy with HTTPS in front of the gateway.
        if (action == "url")
        {
            if (positional.Count != 2 && publicUrl is null)
            {
                throw new StratumException(usage);
            }

            var url = publicUrl ?? positional[1];
            var changed = AspireGenerator.Generate(root, name, AspireGenerator.Discover(root), current, publicUrl: url);
            output.WriteLine(changed.PublicUrl is null
                ? $"✔ {changed.AppHostName}: sin dirección pública (Docker Compose sin Caddy delante)"
                : $"✔ {changed.AppHostName}: en el servidor, en {changed.PublicUrl}");
            PrintChanges(output, changed);
            if (changed.PublicUrl is not null)
            {
                output.WriteLine();
                PrintDeploy(output, current, changed.PublicUrl, changed.AppHostName);
            }

            return 0;
        }

        // Grafana on the server ("stratum deploy monitoring on"): metrics, logs and traces of every service, kept.
        if (action == "monitoring")
        {
            var on = positional.Count == 2 ? positional[1] switch
            {
                "on" => true,
                "off" => false,
                _ => throw new StratumException(usage),
            } : throw new StratumException(usage);
            var changed = AspireGenerator.Generate(root, name, AspireGenerator.Discover(root), current, monitoring: on);
            output.WriteLine(changed.Monitoring
                ? $"✔ {changed.AppHostName}: con monitorización, Grafana en {changed.PublicUrl}/grafana (usuario admin, contraseña grafana-admin de {changed.AppHostName}/.deploy/secrets.json en el servidor)"
                : $"✔ {changed.AppHostName}: sin monitorización (la telemetría va solo al dashboard de Aspire)");
            PrintChanges(output, changed);
            foreach (var note in changed.Notes)
            {
                output.WriteLine($"  ! {note}");
            }

            if (changed.Monitoring)
            {
                output.WriteLine();
                output.WriteLine("Llega al servidor con el siguiente despliegue: git push aquí; allí git pull y aspire deploy.");
            }

            return 0;
        }

        // The backups of the server ("stratum deploy backups on"): every night, before each deployment, and out of it if you want.
        if (action == "backups")
        {
            var now = ServerBackups.Of(root, name);
            if (positional.Count == 1)
            {
                output.WriteLine(now is null ? "Sin copias de seguridad. Actívalas: stratum deploy backups on" : Said(now));
                PrintGuide(output, now, name);
                return 0;
            }

            var on = positional.Count == 2 && positional[1] is "on" or "off" ? positional[1] == "on" : throw new StratumException(usage);
            var days = keep is null ? now?.KeepDays ?? ServerBackups.DefaultKeepDays
                : int.TryParse(keep, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw new StratumException($"--keep: '{keep}' no es un número de días.");
            var wanted = on ? new ServerBackups(days, copyTo is null ? now?.CopyTo : copyTo == "none" ? null : copyTo) : ServerBackups.Off;
            var changed = AspireGenerator.Generate(root, name, AspireGenerator.Discover(root), current, backups: wanted);
            output.WriteLine(changed.Backups is { } set ? $"✔ {changed.AppHostName}: {Said(set)}" : $"✔ {changed.AppHostName}: sin copias de seguridad (las que hay en el servidor se quedan en .deploy/backups)");
            PrintChanges(output, changed);
            foreach (var path in ContinuousDeploy.Auto(root) is { } auto ? ContinuousDeploy.Enable(root, auto) : [])
            {
                output.WriteLine($"  ~ {path}");
            }

            foreach (var note in changed.Notes)
            {
                output.WriteLine($"  ! {note}");
            }

            if (changed.Backups is not null)
            {
                output.WriteLine();
                output.WriteLine("Llegan al servidor con el siguiente despliegue; la primera copia se hace unos minutos después.");
                PrintGuide(output, changed.Backups, name);
            }

            return 0;

            static string Said(ServerBackups b) => $"copias de seguridad cada noche (03:00 UTC) y antes de cada despliegue, guardadas {b.KeepDays} días{(b.CopyTo is null ? "; solo en el servidor: si se pierde, se pierden con él (--copy-to para sacarlas fuera)" : $" y también en {b.CopyTo}")}.";

            static void PrintGuide(TextWriter output, ServerBackups? backups, string system)
            {
                foreach (var (title, note, commands) in backups?.Guide(system) ?? [])
                {
                    output.WriteLine();
                    output.WriteLine($"{title}. {note}");
                    foreach (var line in commands.Split('\n'))
                    {
                        output.WriteLine($"  {line}");
                    }
                }
            }
        }

        if (publicUrl is not null && (action != "add" || !positional.Skip(1).Contains(AspireGenerator.DeployDocker)))
        {
            throw new StratumException("--public-url es la dirección del servidor con Docker: stratum deploy add docker --public-url https://<nombre> (o stratum deploy url https://<nombre>).");
        }

        if (action is not ("add" or "remove") || positional.Count < 2)
        {
            throw new StratumException(usage);
        }

        var targets = positional[1..];
        foreach (var target in targets.Where(t => !AspireGenerator.DeployTargets.Contains(t)))
        {
            throw new StratumException($"No conozco el destino '{target}'. Destinos: {string.Join(", ", AspireGenerator.DeployTargets)}.");
        }

        var updated = action == "add" ? current.Union(targets).ToList() : current.Except(targets).ToList();
        var services = AspireGenerator.Discover(root);
        var result = AspireGenerator.Generate(root, name, services, updated, publicUrl: publicUrl);
        output.WriteLine($"✔ {result.AppHostName}: {(updated.Count == 0 ? "sin destinos de despliegue" : "despliega en " + string.Join(" y ", updated.Select(DeployName)))}"
                         + (result.PublicUrl is null ? string.Empty : $" (servidor: {result.PublicUrl})"));
        PrintChanges(output, result);
        if (updated.Count > 0)
        {
            output.WriteLine();
            PrintDeploy(output, updated, result.PublicUrl, result.AppHostName);
        }

        return 0;
    }

    /// <summary>The system deployed to a Linux server from GitHub: how it is, on, off, or deploy now.</summary>
    private static int DeployFromGitHub(string root, List<string> positional, bool manual, string usage, TextWriter output)
    {
        switch (positional.Count > 1 ? positional[1] : "status")
        {
            case "on" when positional.Count == 2:
                var written = ContinuousDeploy.Enable(root, !manual);
                output.WriteLine($"✔ El sistema se despliega desde GitHub {(manual ? "cuando lo pidas" : $"con cada cambio de {GitHubManager.DefaultBranch(root)} (si pasan los tests)")}.");
                foreach (var path in written)
                {
                    output.WriteLine($"  + {path}");
                }

                Guide();
                output.WriteLine("Y sube los archivos nuevos: stratum github save \"Desplegar desde GitHub\".");
                return 0;

            case "off" when positional.Count == 2:
                foreach (var path in ContinuousDeploy.Disable(root))
                {
                    output.WriteLine($"  - {path}");
                }

                output.WriteLine("✔ GitHub ya no despliega el sistema (súbelo: stratum github save). El servidor se queda como está; borra la llave cuando quieras: gh secret delete " + ContinuousDeploy.KeySecret + ".");
                return 0;

            case "now" when positional.Count <= 3:
                ContinuousDeploy.Launch(root, positional.Count == 3 ? positional[2] : null);
                output.WriteLine("✔ GitHub ha empezado el despliegue. Síguelo con: stratum deploy github");
                return 0;

            case "status" when positional.Count <= 2:
                foreach (var step in ContinuousDeploy.Steps(root))
                {
                    output.WriteLine($"  {(step.Done == true ? "✔" : "·")} {step.Text}");
                }

                if (ContinuousDeploy.Auto(root) is not { } auto)
                {
                    output.WriteLine();
                    output.WriteLine("Apagado. Para encenderlo: stratum deploy github on (o on --manual, solo cuando lo pidas).");
                    return 0;
                }

                output.WriteLine($"  ✔ Se despliega {(auto ? $"con cada cambio de {GitHubManager.DefaultBranch(root)}" : "solo cuando lo pides")}");
                var configured = ContinuousDeploy.Configured(root);
                var missing = configured is null ? null : ContinuousDeploy.Variables.Append(ContinuousDeploy.KeySecret).Where(n => !configured.Contains(n)).ToList();
                output.WriteLine(missing is null ? "  ? No se puede preguntar a GitHub qué está configurado (gh)."
                    : missing.Count == 0 ? "  ✔ El servidor y la llave están configurados en GitHub" : $"  · Falta configurar en GitHub: {string.Join(", ", missing)}");
                if (missing is { Count: > 0 })
                {
                    Guide();
                }

                foreach (var run in ContinuousDeploy.Runs(root) ?? [])
                {
                    output.WriteLine($"  {(run.State == "ok" ? "✔" : run.State == "error" ? "✕" : "…")} {run.Started.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)}  {run.Commit[..Math.Min(7, run.Commit.Length)]}  {run.Title}  {run.Url}");
                }

                return 0;

            default:
                throw new StratumException(usage);
        }

        void Guide()
        {
            var number = 1;
            foreach (var (title, note, commands) in ContinuousDeploy.Guide(root))
            {
                output.WriteLine();
                output.WriteLine($"{number++}. {title}");
                output.WriteLine($"   {note}");
                output.WriteLine();
                foreach (var line in commands.Split('\n'))
                {
                    output.WriteLine($"     {line.TrimEnd('\r')}");
                }
            }

            output.WriteLine();
        }
    }

    private static void PrintChanges(TextWriter output, AspireResult result)
    {
        foreach (var file in result.Created)
        {
            output.WriteLine($"  + {file}");
        }

        foreach (var file in result.Updated)
        {
            output.WriteLine($"  ~ {file}");
        }
    }

    private static int Gateway(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum gateway [status] | on [proxy|bff] | off  [--path <carpeta del sistema>]";
        var root = ".";
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": root = Value(args, ref i, args[i]); break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i].ToLowerInvariant());
                    break;
            }
        }

        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. El gateway es del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
        }

        var action = positional.Count == 0 ? "status" : positional[0];
        var name = AspireGenerator.DefaultSystemName(root);
        var services = AspireGenerator.Discover(root);
        if (action == "status")
        {
            var mode = GatewayGenerator.Mode(root, name);
            if (mode is null)
            {
                output.WriteLine("El sistema no tiene gateway. Añádelo: stratum gateway on (el frontend manda su token) o stratum gateway on bff (el gateway guarda la sesión).");
                return 0;
            }

            PrintGateway(output, name, services, mode);
            return 0;
        }

        if (action is not ("on" or "off") || positional.Count > 2 || (action == "off" && positional.Count > 1))
        {
            throw new StratumException(usage);
        }

        var requested = action == "off" ? "none" : positional.Count == 2 ? positional[1] : GatewayGenerator.Mode(root, name) ?? GatewayGenerator.Proxy;
        if (action == "on" && !GatewayGenerator.Modes.Contains(requested))
        {
            throw new StratumException($"No conozco el modo '{requested}'. {usage}");
        }

        var result = AspireGenerator.Generate(root, name, services, gateway: requested);
        output.WriteLine(result.Gateway is null
            ? $"✔ {result.AppHostName}: sin gateway (la carpeta {GatewayGenerator.ProjectName(name)} se conserva: bórrala si ya no la quieres)"
            : $"✔ {result.AppHostName}: gateway {GatewayGenerator.ProjectName(name)} ({(result.Gateway == GatewayGenerator.Bff ? "BFF: el gateway guarda la sesión" : "proxy: el frontend manda su token")})");
        foreach (var file in result.Created)
        {
            output.WriteLine($"  + {file}");
        }

        foreach (var file in result.Updated)
        {
            output.WriteLine($"  ~ {file}");
        }

        if (result.Gateway is not null)
        {
            output.WriteLine();
            PrintGateway(output, name, services, result.Gateway);
        }

        return 0;
    }

    /// <summary>
    /// "stratum github": the system on GitHub (git and gh). One repository for the whole system by default, or one per
    /// service (--layout service); recorded in stratum.workspace.json.
    /// </summary>
    private static int GitHub(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum github check | detect | connect | repos [--owner <usuario|org>] | link <usuario/repo> [--no-workflows]" +
                             " | status [--no-fetch] | publish [--owner <usuario|org>] [--layout system|service] [--name <repo>] [--public] [--no-workflows] [--yes]" +
                             " | save \"<mensaje>\" [--direct] [--services a,b] | update | clone <usuario/repo> [carpeta] | workflows on|off | hooks [on|off] | disconnect  [--path <carpeta del sistema>]";
        var path = ".";
        string? owner = null, layout = null, name = null, services = null;
        bool yes = false, isPublic = false, direct = false, fetch = true, workflows = true;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--owner": owner = Value(args, ref i, args[i]); break;
                case "--layout": layout = Value(args, ref i, args[i]); break;
                case "--name": name = Value(args, ref i, args[i]); break;
                case "--services": services = Value(args, ref i, args[i]); break;
                case "--yes": yes = true; break;
                case "--public": isPublic = true; break;
                case "--direct": direct = true; break;
                case "--no-fetch": fetch = false; break;
                case "--no-workflows": workflows = false; break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var action = positional.Count > 0 ? positional[0] : "status";
        var root = Path.GetFullPath(path);
        void Progress(string line) => output.WriteLine(line);
        switch (action)
        {
            case "check":
            {
                var check = GitHubManager.Check();
                output.WriteLine($"git: {check.Git ?? "no encontrado"}");
                output.WriteLine($"gh:  {check.Gh ?? "no encontrado"}");
                output.WriteLine($"GitHub: {(check.Account is { } account ? "sesión iniciada como " + account : "sin sesión")}");
                if (check.Problem is { } problem)
                {
                    output.WriteLine($"⚠ {problem}");
                }

                return check.Ready ? 0 : 1;
            }

            case "detect":
            {
                var detection = GitHubManager.Detect(root);
                WriteDetection(detection, output);
                return detection.Problems.Count == 0 ? 0 : 1;
            }

            case "connect":
            {
                var settings = GitHubManager.Connect(root);
                output.WriteLine($"✔ Trabaja con {(settings.Repository.Length > 0 ? settings.Repository : "los repositorios de sus servicios")}" +
                                 $"{(settings.Services.Count > 0 ? $" y {string.Join(", ", settings.Services.Select(s => $"{s.Value} ({s.Key})"))}" : string.Empty)}.");
                output.WriteLine("  No se ha creado ni subido nada, ni se añaden workflows (si los quieres: stratum github workflows on). Para ver cómo está: stratum github status");
                return 0;
            }

            case "repos":
            {
                var repositories = GitHubManager.AccountRepositories(owner);
                foreach (var repository in repositories)
                {
                    output.WriteLine($"{repository.Repository,-40} {(repository.Private ? "privado" : "público"),-8} {(repository.Empty ? "vacío" : repository.Updated?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty),-10}" +
                                     $"{(repository.Archived ? " archivado" : string.Empty)}{(repository.Fork ? " fork" : string.Empty)}  {repository.Description}");
                }

                output.WriteLine($"{repositories.Count} repositorio(s). Para usar uno con este sistema: stratum github link <usuario/repo>; para traerlo a otra carpeta: stratum github clone <usuario/repo> [carpeta]");
                return 0;
            }

            case "link":
            {
                if (positional.Count < 2)
                {
                    throw new StratumException("Falta el repositorio: stratum github link <usuario/repo>");
                }

                GitHubManager.Link(root, positional[1], workflows, Progress);
                output.WriteLine("✔ Hecho. Para ver cómo está: stratum github status");
                return 0;
            }

            case "workflows":
            {
                var on = positional.Count > 1 && positional[1] is "on" or "off"
                    ? positional[1] == "on"
                    : throw new StratumException("Uso: stratum github workflows on|off");
                GitHubManager.SetWorkflows(root, on);
                output.WriteLine(on ? "✔ Stratum mantiene los workflows de CI: se escriben con el próximo stratum github save." : "✔ Stratum ya no toca los workflows (los que haya se quedan).");
                return 0;
            }

            case "hooks":
            {
                if (positional.Count > 1 && positional[1] == "off")
                {
                    output.WriteLine(GitHooks.Uninstall(root)
                        ? $"✔ git ya no usa los hooks de Stratum en esta copia (los archivos de {GitHooks.Folder} se quedan)."
                        : "· git no usaba los hooks de Stratum en esta copia.");
                    return 0;
                }

                if (positional.Count > 1 && positional[1] != "on")
                {
                    throw new StratumException("Uso: stratum github hooks [on|off]");
                }

                foreach (var line in GitHooks.Install(root))
                {
                    output.WriteLine(line);
                }

                output.WriteLine($"  Los hooks van en {GitHooks.Folder}/ (en git: haz commit). Quien clone el repositorio los activa con stratum github hooks (o stratum github clone, que lo hace solo).");
                return 0;
            }
            case "disconnect":
                GitHubManager.Disconnect(root);
                output.WriteLine("✔ Stratum ya no trabaja con GitHub en este sistema (git y GitHub siguen como estaban).");
                return 0;

            case "publish":
            {
                // The plan alone needs neither gh nor a session when the owner is given.
                var check = yes || owner is null ? GitHubManager.Check() : null;
                if (check is { Ready: false })
                {
                    throw new StratumException(check.Problem!);
                }

                var current = WorkspaceFile.Load(root).GitHub;
                var plan = GitHubManager.PlanPublish(root, layout ?? current?.Layout ?? GitHubLayouts.System, owner ?? check!.Account!, !isPublic, name, workflows);
                output.WriteLine(plan.Settings.Layout == GitHubLayouts.System
                    ? $"Un repositorio para todo el sistema ({(isPublic ? "público" : "privado")}):"
                    : $"Un repositorio por servicio, más el del sistema (AppHost, gateway) ({(isPublic ? "públicos" : "privados")}):");
                foreach (var target in plan.Targets)
                {
                    output.WriteLine($"  · {target.Repository}  ← {(target.RelativeDirectory.Length == 0 ? "la carpeta del sistema" : target.RelativeDirectory)}" +
                                     $"{(target.Services.Count > 0 && target.RelativeDirectory.Length == 0 ? $" ({string.Join(", ", target.Services)})" : string.Empty)}" +
                                     (target.Action switch
                                     {
                                         PublishActions.Use => $" — ya apunta ahí ({target.ExistingRemote}): solo se suben sus commits",
                                         PublishActions.Fill => " — ya existe en GitHub, vacío: se sube ahí",
                                         _ => " — se crea",
                                     }));
                }

                foreach (var workflow in plan.Workflows)
                {
                    output.WriteLine($"  + {workflow}");
                }

                foreach (var problem in plan.Problems)
                {
                    output.WriteLine($"✕ {problem}");
                }

                if (plan.Problems.Count > 0)
                {
                    return 1;
                }

                if (!yes)
                {
                    output.WriteLine("Repite con --yes para publicarlo.");
                    return 0;
                }

                var ok = GitHubManager.Publish(plan, Progress);
                output.WriteLine(ok ? "✔ Publicado. Para ver cómo está: stratum github status" : "✕ No se pudo publicar todo (arriba, qué falló). Puedes repetirlo: lo hecho no se repite.");
                return ok ? 0 : 1;
            }

            case "status":
            {
                if (WorkspaceFile.Load(root).GitHub is null)
                {
                    var detection = GitHubManager.Detect(root);
                    if (detection.Proposal is not null || detection.Problems.Count > 0)
                    {
                        WriteDetection(detection, output);
                        return 0;
                    }
                }

                var statuses = GitHubManager.Status(root, fetch);
                foreach (var status in statuses)
                {
                    var repository = status.Repository;
                    output.WriteLine($"{repository.Repository ?? "(sin publicar)"}  [{repository.Label}]");
                    if (status.IsRepository)
                    {
                        output.WriteLine($"  rama {status.Branch}{(status.Branch != status.DefaultBranch ? $" (principal: {status.DefaultBranch})" : string.Empty)}" +
                                         $" · {status.Changed} cambio(s) sin guardar" +
                                         (status.HasUpstream ? $" · {status.Ahead} por subir · {status.Behind} por bajar" : " · rama sin subir"));
                    }

                    foreach (var service in status.Services)
                    {
                        var ci = service.LastRun is { } run ? run.State switch { "ok" => "CI ✔", "error" => "CI ✕", "running" => "CI …", var other => "CI " + other } : "CI —";
                        output.WriteLine($"    {service.Service,-20} {ci,-6} {(service.Changed > 0 ? $"{service.Changed} cambio(s)" : "sin cambios")}" +
                                         (service.LastRun is { State: "error" } failed ? $"  {failed.Url}" : string.Empty));
                    }

                    foreach (var pr in status.PullRequests)
                    {
                        output.WriteLine($"  PR #{pr.Number} {pr.Title}  {pr.Url}");
                    }

                    foreach (var note in status.Notes)
                    {
                        output.WriteLine($"  · {note}");
                    }
                }

                return 0;
            }

            case "save":
            {
                if (positional.Count < 2 || string.IsNullOrWhiteSpace(positional[1]))
                {
                    throw new StratumException("Falta el mensaje: stratum github save \"Qué has cambiado\"");
                }

                var urls = GitHubManager.Save(root, positional[1], direct,
                    services?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), Progress);
                if (urls.Count > 0)
                {
                    output.WriteLine($"✔ {(urls.Count == 1 ? "Pull request" : "Pull requests")}: {string.Join("  ", urls)}");
                    output.WriteLine("  Cuando lo fusiones: stratum github update (vuelve a la rama principal, al día).");
                }

                return 0;
            }

            case "update":
                GitHubManager.Update(root, Progress);
                return 0;

            case "clone":
            {
                if (positional.Count < 2)
                {
                    throw new StratumException("Falta el repositorio: stratum github clone <usuario/repo> [carpeta]");
                }

                var target = GitHubManager.Clone(positional[1], positional.Count > 2 ? positional[2] : null, Progress);
                output.WriteLine($"✔ Sistema en {target}. Ábrelo con: stratum studio --path \"{target}\"");
                return 0;
            }

            default:
                throw new StratumException(usage);
        }
    }

    /// <summary>
    /// "stratum backoffice": the system's backoffice (Shop.Backoffice, React + TypeScript + Vite), generated from the
    /// stratum.json of its services and served by the gateway at /backoffice/. "entity" sets how an entity is shown.
    /// </summary>
    private static int Backoffice(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum backoffice [status] | on | off | repair | entity <Entidad|servicio.Entidad> [--display Propiedad] [--columns \"A, B\"] [--hide \"C\"] [--label \"A=Texto\"]... [--groups \"Título: A, B; Otro: C\"] [--reset]  [--path <carpeta del sistema>]";
        var root = ".";
        var positional = new List<string>();
        string? display = null, columns = null, hide = null, groups = null;
        var labels = new List<string>();
        var reset = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": root = Value(args, ref i, args[i]); break;
                case "--display": display = Value(args, ref i, args[i]); break;
                case "--columns": columns = Value(args, ref i, args[i]); break;
                case "--hide": hide = Value(args, ref i, args[i]); break;
                case "--groups": groups = Value(args, ref i, args[i]); break;
                case "--label": labels.Add(Value(args, ref i, args[i])); break;
                case "--reset": reset = true; break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. El backoffice es del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
        }

        var action = positional.Count == 0 ? "status" : positional[0].ToLowerInvariant();
        var name = AspireGenerator.DefaultSystemName(root);
        var services = AspireGenerator.Discover(root);
        switch (action)
        {
            case "status":
                if (!BackofficeGenerator.Enabled(root, name))
                {
                    output.WriteLine("El sistema no tiene backoffice. Añádelo: stratum backoffice on (React + Vite, servido por el gateway en /backoffice/).");
                    return 0;
                }

                PrintBackoffice(output, root, name, services);
                if (BackofficePackages.Check(root) is { } packages && packages.State is not (PackagesState.Ok or PackagesState.NotInstalled))
                {
                    output.WriteLine($"⚠ {BackofficePackages.Say(packages).Es}{(packages.State == PackagesState.Broken ? " Arréglalo: stratum backoffice repair" : string.Empty)}");
                }

                return 0;

            case "repair":
            {
                var before = BackofficePackages.Check(root) ?? throw new StratumException("El sistema no tiene backoffice. Añádelo: stratum backoffice on");
                if (before.State is PackagesState.NoNode or PackagesState.OldNode)
                {
                    throw new StratumException(BackofficePackages.Say(before).Es);
                }

                if (before.State == PackagesState.Broken)
                {
                    output.WriteLine($"· {BackofficePackages.Say(before).Es}");
                }

                output.WriteLine($"  Instalando de cero los paquetes de {before.Folder} (npm)…");
                output.WriteLine($"✔ {BackofficePackages.Say(BackofficePackages.Repair(root)).Es}");
                return 0;
            }

            case "on" or "off":
            {
                if (positional.Count > 1)
                {
                    throw new StratumException(usage);
                }

                var result = AspireGenerator.Generate(root, name, services, backoffice: action == "on");
                output.WriteLine(result.Backoffice
                    ? $"✔ {result.AppHostName}: backoffice {BackofficeGenerator.ProjectName(name)}, servido por el gateway ({(result.Gateway == GatewayGenerator.Bff ? "BFF: inicia sesión con el proveedor de identidad" : "proxy: sin inicio de sesión")})"
                    : $"✔ {result.AppHostName}: sin backoffice (la carpeta {BackofficeGenerator.ProjectName(name)} se conserva: bórrala si ya no la quieres)");
                foreach (var file in result.Created.Where(f => !f.Contains("/src/stratum/", StringComparison.Ordinal)))
                {
                    output.WriteLine($"  + {file}");
                }

                var runtime = result.Created.Concat(result.Updated).Count(f => f.Contains("/src/stratum/", StringComparison.Ordinal));
                if (runtime > 0)
                {
                    output.WriteLine($"  ~ {runtime} archivo(s) generados en {BackofficeGenerator.ProjectName(name)}/src/stratum");
                }

                foreach (var file in result.Updated.Where(f => !f.Contains("/src/stratum/", StringComparison.Ordinal)))
                {
                    output.WriteLine($"  ~ {file}");
                }

                if (result.Backoffice)
                {
                    output.WriteLine();
                    PrintBackoffice(output, root, name, services);
                }

                return 0;
            }

            case "entity":
            {
                if (positional.Count != 2)
                {
                    throw new StratumException(usage);
                }

                var (service, entity) = FindBackofficeEntity(services, positional[1]);
                var current = entity.Backoffice ?? new BackofficeSettings();
                string Property(string text, string option) =>
                    entity.Properties.FirstOrDefault(p => p.Name.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase))?.Name
                    ?? (option == "--columns" && text.Trim().ToLowerInvariant() is "id" or "createdat" or "updatedat" ? ServiceName.Normalize(text.Trim()) : null)
                    ?? throw new StratumException($"{entity.Name} no tiene la propiedad '{text.Trim()}' ({option}). Tiene: {string.Join(", ", entity.Properties.Select(p => p.Name))}.");
                List<string>? Names(string? text, string option) => text is null ? null
                    : text.Trim().Length == 0 ? []
                    : [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(n => Property(n, option))];

                var updatedSettings = reset ? new BackofficeSettings() : current;
                if (display is not null)
                {
                    updatedSettings = updatedSettings with { Display = display.Trim().Length == 0 ? null : Property(display, "--display") };
                }

                if (Names(columns, "--columns") is { } chosenColumns)
                {
                    updatedSettings = updatedSettings with { Columns = chosenColumns.Count == 0 ? null : chosenColumns };
                }

                if (Names(hide, "--hide") is { } hidden)
                {
                    updatedSettings = updatedSettings with { Hidden = hidden.Count == 0 ? null : hidden };
                }

                if (groups is not null)
                {
                    updatedSettings = updatedSettings with
                    {
                        Groups = groups.Trim().Length == 0 ? null
                            : [.. groups.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(g =>
                            {
                                var colon = g.IndexOf(':', StringComparison.Ordinal);
                                return colon <= 0
                                    ? throw new StratumException($"Cada grupo es \"Título: Propiedad, Propiedad\" (separados por ;): '{g}'.")
                                    : new BackofficeGroup { Title = g[..colon].Trim(), Fields = Names(g[(colon + 1)..], "--groups") ?? [] };
                            })],
                    };
                }

                if (labels.Count > 0)
                {
                    var all = new Dictionary<string, string>(updatedSettings.Labels ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                    foreach (var label in labels)
                    {
                        var equals = label.IndexOf('=', StringComparison.Ordinal);
                        if (equals <= 0)
                        {
                            throw new StratumException($"--label es \"Propiedad=Texto\" (o \"{entity.Name}=Texto\", \"{entity.Plural}=Texto\" para la entidad): '{label}'.");
                        }

                        var key = label[..equals].Trim();
                        key = key.Equals(entity.Name, StringComparison.OrdinalIgnoreCase) ? entity.Name
                            : key.Equals(entity.Plural, StringComparison.OrdinalIgnoreCase) ? entity.Plural
                            : LabelKey(service.Definition, entity, key) ?? Property(key, "--label");
                        var text = label[(equals + 1)..].Trim();
                        if (text.Length == 0)
                        {
                            all.Remove(key);
                        }
                        else
                        {
                            all[key] = text;
                        }
                    }

                    updatedSettings = updatedSettings with { Labels = all.Count == 0 ? null : all };
                }

                var changed = reset || display is not null || columns is not null || hide is not null || groups is not null || labels.Count > 0;
                if (changed)
                {
                    var withSettings = entity with { Backoffice = updatedSettings.IsEmpty ? null : updatedSettings };
                    if (ModelRules.BackofficeProblems(withSettings).ToList() is { Count: > 0 } problems)
                    {
                        throw new StratumException(string.Join("\n", problems));
                    }

                    var directory = Path.Combine(Path.GetFullPath(root), service.RelativeDirectory);
                    var definition = ServicePlanner.Load(directory);
                    var updated = definition with { Entities = [.. definition.Entities.Select(e => e.Name == entity.Name ? withSettings : e)] };
                    ServicePlanner.Plan(directory, definition, updated, new GenerationOptions { Team = TeamTemplates.Find(directory) }).Apply();
                    entity = withSettings;
                    if (BackofficeGenerator.Enabled(root, name) || WebGenerator.Enabled(root, name))
                    {
                        AspireGenerator.Generate(root, name, AspireGenerator.Discover(root));
                    }
                }

                var shown = entity.Backoffice;
                output.WriteLine($"{(changed ? "✔ " : string.Empty)}{service.Name}.{entity.Name} en el backoffice:");
                output.WriteLine($"  nombre de cada fila: {BackofficeGenerator.Display(entity) ?? "su id"}{(shown?.Display is null ? " (por defecto)" : string.Empty)}");
                output.WriteLine($"  columnas: {(shown?.Columns is { } c ? string.Join(", ", c) : "por defecto")}");
                output.WriteLine($"  ocultas: {(shown?.Hidden is { Count: > 0 } h ? string.Join(", ", h) : "ninguna")}");
                output.WriteLine($"  etiquetas: {(shown?.Labels is { Count: > 0 } l ? string.Join(", ", l.Select(x => $"{x.Key}={x.Value}")) : "las de sus nombres")}");
                output.WriteLine($"  grupos del formulario: {(shown?.Groups is { Count: > 0 } g ? string.Join("; ", g.Select(x => $"{x.Title}: {string.Join(", ", x.Fields)}")) : "ninguno")}");
                if (changed && !BackofficeGenerator.Enabled(root, name) && !WebGenerator.Enabled(root, name))
                {
                    output.WriteLine("Guardado en su stratum.json; el sistema aún no tiene backoffice: stratum backoffice on.");
                }

                return 0;
            }

            default:
                throw new StratumException(usage);
        }
    }

    /// <summary>"confirm" → "Confirm" (an operation), "status.pending" → "Status.Pending" (a value of its enumeration); null: neither.</summary>
    private static string? LabelKey(ServiceDefinition definition, EntityDefinition entity, string text)
    {
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0)
        {
            return entity.Properties.Any(p => p.Name.Equals(text, StringComparison.OrdinalIgnoreCase)) ? null
                : (entity.Operations ?? []).FirstOrDefault(o => o.Name.Equals(text, StringComparison.OrdinalIgnoreCase))?.Name;
        }

        var property = entity.Properties.FirstOrDefault(p => p.Name.Equals(text[..dot].Trim(), StringComparison.OrdinalIgnoreCase));
        var values = property?.Enum is { } name ? definition.Enums?.FirstOrDefault(e => e.Name == name)?.Values : null;
        return values?.FirstOrDefault(v => v.Equals(text[(dot + 1)..].Trim(), StringComparison.OrdinalIgnoreCase)) is { } value ? $"{property!.Name}.{value}"
            : throw new StratumException($"--label \"Propiedad.Valor=Texto\" es para los valores de una enumeración, y {entity.Name} no tiene {text}.{(values is null ? string.Empty : $" Los de {property!.Name}: {string.Join(", ", values)}.")}");
    }

    private static (AspireService Service, EntityDefinition Entity) FindBackofficeEntity(IReadOnlyList<AspireService> services, string text)
    {
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var serviceName = dot > 0 ? text[..dot] : null;
        var entityName = dot > 0 ? text[(dot + 1)..] : text;
        var matches = services
            .Where(s => serviceName is null || s.Name.Equals(serviceName, StringComparison.OrdinalIgnoreCase) || s.ResourceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Definition.Entities.Where(e => e.Name.Equals(entityName, StringComparison.OrdinalIgnoreCase)).Select(e => (s, e)))
            .ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new StratumException($"No hay ninguna entidad '{text}' en el sistema."),
            _ => throw new StratumException($"Hay varias entidades '{entityName}': {string.Join(", ", matches.Select(m => $"{m.s.ResourceName}.{m.e.Name}"))}. Di cuál: servicio.Entidad."),
        };
    }

    private static void PrintBackoffice(TextWriter output, string root, string name, IReadOnlyList<AspireService> services)
    {
        var shown = BackofficeGenerator.Shown(services);
        var gateway = ServiceUrls.Gateway(Path.GetFullPath(root));
        output.WriteLine($"Backoffice ({BackofficeGenerator.ProjectName(name)}): {shown.Sum(s => s.Definition.Entities.Count)} entidad(es) de {shown.Count} servicio(s).");
        output.WriteLine($"  Con el sistema arrancado (aspire run): {(gateway is null ? "<gateway>" : gateway.TrimEnd('/'))}{BackofficeGenerator.BasePath}");
        output.WriteLine("  Aspire instala sus paquetes (npm) y arranca Vite; hace falta Node.js 22 o posterior.");
        output.WriteLine($"  Para desplegarlo: npm run build en {BackofficeGenerator.ProjectName(name)} (lo deja en {GatewayGenerator.ProjectName(name)}/wwwroot/backoffice).");
        output.WriteLine("  Cómo se ve cada entidad: stratum backoffice entity <Entidad> --display, --columns, --hide, --label, --groups.");
        output.WriteLine($"  Tus cambios en código: {BackofficeGenerator.ProjectName(name)}/src/custom (Stratum no los toca).");
    }

    /// <summary>
    /// "stratum scenario": the system's scenarios (scenarios/*.scenario.json), business flows run end to end against the
    /// running system: list, check (against the model), run (the exit code says whether all passed; --report writes a
    /// JUnit report for CI) and new.
    /// </summary>
    private static int Scenarios(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum scenario list | check [nombre] | run [nombre...] [--report junit.xml] | new \"<nombre>\"  [--path <carpeta del sistema>]";
        var path = ".";
        string? report = null;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--report": report = Value(args, ref i, args[i]); break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var root = Path.GetFullPath(path);
        var action = positional.Count > 0 ? positional[0] : "list";
        var names = positional.Skip(1).ToList();
        var system = Stratum.Core.Scenarios.ScenarioSystem.Of(root);
        var all = Stratum.Core.Scenarios.ScenarioFiles.List(root, system);
        IReadOnlyList<Stratum.Core.Scenarios.ScenarioInfo> Chosen()
        {
            if (names.Count == 0)
            {
                return all;
            }

            return [.. names.Select(n => all.FirstOrDefault(s => s.Id == n || string.Equals(s.Name, n, StringComparison.CurrentCultureIgnoreCase) || s.Id == Stratum.Core.Scenarios.ScenarioFiles.IdOf(n))
                ?? throw new StratumException($"No hay ningún escenario '{n}' (hay: {(all.Count == 0 ? "ninguno" : string.Join(", ", all.Select(s => s.Id)))}).")).Distinct()];
        }

        switch (action)
        {
            case "list":
                foreach (var scenario in all)
                {
                    output.WriteLine($"{scenario.Id,-30} {scenario.Steps,2} paso(s)  {scenario.Name}{(scenario.Problems.Count > 0 ? $"  ✕ {scenario.Problems.Count} problema(s)" : string.Empty)}");
                }

                output.WriteLine(all.Count == 0
                    ? $"No hay escenarios todavía ({Stratum.Core.Scenarios.ScenarioFiles.Folder}/*{Stratum.Core.Scenarios.ScenarioFiles.Extension}): stratum scenario new \"Pedido pagado\", o desde las trazas del Studio."
                    : $"{all.Count} escenario(s). Para ejecutarlos (con el sistema arrancado): stratum scenario run");
                return 0;

            case "check":
            {
                var ok = true;
                foreach (var scenario in Chosen())
                {
                    output.WriteLine($"{(scenario.Problems.Count == 0 ? "✔" : "✕")} {scenario.Name} ({scenario.File})");
                    foreach (var problem in scenario.Problems)
                    {
                        output.WriteLine($"    {problem}");
                    }

                    ok &= scenario.Problems.Count == 0;
                }

                return ok ? 0 : 1;
            }

            case "new":
            {
                if (names.Count == 0)
                {
                    throw new StratumException("Falta el nombre: stratum scenario new \"Pedido pagado\"");
                }

                var id = Stratum.Core.Scenarios.ScenarioFiles.Create(root, string.Join(' ', names));
                output.WriteLine($"✔ {Stratum.Core.Scenarios.ScenarioFiles.Folder}/{id}{Stratum.Core.Scenarios.ScenarioFiles.Extension}: complétalo y ejecútalo con stratum scenario run {id}");
                return 0;
            }

            case "run":
            {
                var chosen = Chosen();
                if (chosen.Count == 0)
                {
                    output.WriteLine("No hay escenarios que ejecutar.");
                    return 0;
                }

                var results = new List<Stratum.Core.Scenarios.ScenarioResult>();
                var runner = new Stratum.Core.Scenarios.ScenarioRunner(root);
                foreach (var scenario in chosen)
                {
                    output.WriteLine($"▶ {scenario.Name}");
                    var result = runner.RunAsync(scenario.Id, step =>
                    {
                        if (step.Status == Stratum.Core.Scenarios.StepStatus.Running)
                        {
                            return;
                        }

                        var mark = step.Status switch { "ok" => "✔", "failed" => "✕", _ => "·" };
                        output.WriteLine($"  {mark} {step.Number}. {step.Title}{(step.Status == "skipped" ? " (no se ejecuta)" : $"  {step.DurationMs} ms")}{(step.Message is null ? string.Empty : " — " + step.Message)}");
                        foreach (var detail in step.Details)
                        {
                            output.WriteLine($"      {detail}");
                        }
                    }).GetAwaiter().GetResult();
                    foreach (var problem in result.Problems)
                    {
                        output.WriteLine($"  ✕ {problem}");
                    }

                    output.WriteLine($"  {(result.Ok ? "✔ Pasa" : "✕ Falla")} ({result.DurationMs} ms) · trace id {result.TraceId}");
                    results.Add(result);
                }

                if (report is not null)
                {
                    File.WriteAllText(Path.GetFullPath(report), Stratum.Core.Scenarios.ScenarioRunner.JUnit(results));
                    output.WriteLine($"Informe JUnit: {Path.GetFullPath(report)}");
                }

                var failed = results.Count(r => !r.Ok);
                output.WriteLine(failed == 0 ? $"✔ {results.Count} escenario(s) pasan." : $"✕ {failed} de {results.Count} escenario(s) fallan.");
                return failed == 0 ? 0 : 1;
            }

            default:
                throw new StratumException(usage);
        }
    }

    /// <summary>What the system already has on git and GitHub, and how to work with it.</summary>
    private static void WriteDetection(GitHubDetection detection, TextWriter output)
    {
        var system = detection.System;
        output.WriteLine(system.IsRepository
            ? $"Sistema: repositorio de git (rama {system.Branch ?? "sin commits"}){(system.Remote is { } remote ? $", origin {remote}" : ", sin remoto")}"
            : system.InsideAnother ? $"Sistema: dentro del repositorio {system.TopLevel}" : "Sistema: no es un repositorio de git");
        foreach (var service in detection.Services)
        {
            output.WriteLine($"  {service.RelativeDirectory}: repositorio propio{(service.Remote is { } serviceRemote ? $", origin {serviceRemote}" : ", sin remoto")}");
        }

        if (detection.Settings is { } settings)
        {
            output.WriteLine($"Stratum ya trabaja con {(settings.Repository.Length > 0 ? settings.Repository : "los repositorios de sus servicios")}: stratum github status");
        }
        else if (detection.Proposal is { } proposal)
        {
            output.WriteLine($"Ya está en GitHub ({string.Join(", ", new[] { proposal.Repository }.Concat(proposal.Services.Values).Where(r => r.Length > 0))}): " +
                             "para trabajar con eso tal como está, sin crear nada: stratum github connect");
        }
        else
        {
            output.WriteLine("No está en GitHub: crea su repositorio (stratum github publish) o usa uno de tu cuenta (stratum github repos, stratum github link <usuario/repo>).");
        }

        foreach (var problem in detection.Problems)
        {
            output.WriteLine($"✕ {problem}");
        }
    }

    /// <summary>"stratum update": a newer Stratum on nuget.org; with --yes, installed once this process exits.</summary>
    private static int UpdateStratum(string[] args, TextWriter output)
    {
        var yes = args.Contains("--yes");
        if (args.Any(a => a != "--yes"))
        {
            throw new StratumException("Uso: stratum update [--yes]");
        }

        var latest = StratumUpdates.LatestAsync(useCache: false).GetAwaiter().GetResult();
        if (latest is null)
        {
            output.WriteLine("No se pudo consultar nuget.org (¿sin conexión?, ¿STRATUM_NO_UPDATE_CHECK?).");
            return 1;
        }

        if (!StratumUpdates.IsNewer(latest, StratumInfo.Version))
        {
            output.WriteLine($"✔ Stratum {StratumInfo.Version} es la última versión.");
            return 0;
        }

        var install = StratumUpdates.Install();
        output.WriteLine($"Hay una versión nueva de Stratum: {latest} (tienes {StratumInfo.Version}).");
        if (!install.CanUpdate)
        {
            output.WriteLine("Este Stratum está compilado desde su código: actualízalo con git pull y compilándolo.");
            return 0;
        }

        if (!yes)
        {
            output.WriteLine($"Para instalarla: stratum update --yes  (o: {StratumUpdates.UpdateCommand(install, latest)})");
            return 0;
        }

        var (started, message) = StratumUpdates.StartUpdate(latest, install, Environment.ProcessId, Directory.GetCurrentDirectory(), restartStudio: null);
        output.WriteLine(started ? $"✔ {message} Cierra antes otros Stratum abiertos (los ves con stratum ps y los cierras con stratum stop)." : $"✕ {message}");
        output.WriteLine("  Después, en tus servicios: stratum upgrade (o el aviso «Actualizar» del Studio).");
        return started ? 0 : 1;
    }

    /// <summary>One line when nuget.org has a newer Stratum (never waits more than 2 seconds).</summary>
    private static async Task NoticeNewVersionAsync(TextWriter output)
    {
        var check = StratumUpdates.LatestAsync();
        if (await Task.WhenAny(check, Task.Delay(2000)).ConfigureAwait(false) == check
            && await check.ConfigureAwait(false) is { } latest && StratumUpdates.IsNewer(latest, StratumInfo.Version))
        {
            await output.WriteLineAsync($"ℹ Hay una versión nueva de Stratum: {latest} (tienes {StratumInfo.Version}). Actualízala desde el Studio o con: stratum update --yes").ConfigureAwait(false);
        }
    }

    private static int Monolith(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum monolith [status] | on | off | extract <Servicio> | include <Servicio>  [--move-data [--yes]]  [--path <carpeta del sistema>]";
        var root = ".";
        var moveData = false;
        var yes = false;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": root = Value(args, ref i, args[i]); break;
                case "--move-data": moveData = true; break;
                case "--yes": yes = true; break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i].ToLowerInvariant());
                    break;
            }
        }

        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. El monolito es del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
        }

        var action = positional.Count == 0 ? "status" : positional[0];
        var single = action is "extract" or "include";
        if (positional.Count > (single ? 2 : 1) || (single && positional.Count != 2) || action is not ("status" or "on" or "off" or "extract" or "include"))
        {
            throw new StratumException(usage);
        }

        var name = AspireGenerator.DefaultSystemName(root);
        var services = AspireGenerator.Discover(root);
        if (action == "status")
        {
            output.WriteLine(GatewayGenerator.Monolith(root, name)
                ? MonolithText(name, services, GatewayGenerator.Extracted(root, name))
                : "El sistema se ejecuta como microservicios (un proceso por servicio). Para ejecutarlo como un solo proceso: stratum monolith on");
            return 0;
        }

        if (moveData && action == "status")
        {
            throw new StratumException(usage);
        }

        var appHost = Directory.GetDirectories(root, "*.AppHost").Select(Path.GetFileName).FirstOrDefault();
        // extract / include: one service out of the monolith (a microservice next to it) or back in.
        AspireService? target = null;
        var extracted = GatewayGenerator.Extracted(root, name).ToHashSet(StringComparer.Ordinal);
        if (single)
        {
            if (!GatewayGenerator.Monolith(root, name))
            {
                throw new StratumException("El sistema no es un monolito modular: sus servicios ya son microservicios. Para pasarlo: stratum monolith on");
            }

            target = services.FirstOrDefault(s => s.Name.Equals(positional[1], StringComparison.OrdinalIgnoreCase) || s.ResourceName == positional[1].ToLowerInvariant())
                ?? throw new StratumException($"No hay ningún servicio '{positional[1]}' en el sistema: {string.Join(", ", services.Select(s => s.Name))}.");
            if ((action == "extract") == extracted.Contains(target.ResourceName))
            {
                output.WriteLine(action == "extract" ? $"{target.Name} ya está fuera del monolito." : $"{target.Name} ya está dentro del monolito.");
                return 0;
            }

            if (action == "extract")
            {
                extracted.Add(target.ResourceName);
            }
            else
            {
                extracted.Remove(target.ResourceName);
            }
        }

        // Going into the monolith ("on", "include"): the data goes to the shared database; going out, to its own.
        var transfer = SchemaTransfer.Plan(root, name, target is null ? services : [target], toMonolith: action is "on" or "include");
        if (!single)
        {
            // The services already out of the monolith have their data in their own database: nothing to move.
            transfer = transfer with { Moves = [.. transfer.Moves.Where(m => !extracted.Contains(services.First(s => s.Name == m.Service).ResourceName))] };
        }

        if (moveData)
        {
            if (!yes)
            {
                output.WriteLine(transfer.Moves.Count == 0
                    ? "No hay datos que mover (ningún servicio con esquema propio en PostgreSQL)."
                    : $"Con --yes, antes de {action switch { "on" => "pasar a monolito", "off" => "volver a microservicios", "extract" => $"sacar {target!.Name} del monolito", _ => $"meter {target!.Name} en el monolito" }} se moverán estos datos (con el sistema parado):");
                foreach (var move in transfer.Moves)
                {
                    output.WriteLine($"  · {move.Service}: esquema {move.Schema}, {move.From} → {move.To}" +
                                     $"{(move.Migrations.Count > 0 ? $" (y el historial de sus {move.Migrations.Count} migración(es))" : string.Empty)}");
                }

                foreach (var skipped in transfer.Skipped)
                {
                    output.WriteLine($"  – {skipped}");
                }

                if (transfer.Moves.Count > 0)
                {
                    output.WriteLine("Lo que el destino tuviera en ese esquema se sustituye; en el origen se borra después de copiarlo. Repite con --yes para hacerlo.");
                }

                return 0;
            }

            foreach (var move in transfer.Moves)
            {
                var (ok, message) = SchemaTransfer.Move(appHost, move);
                output.WriteLine((ok ? "✔ " : "✘ ") + message);
                if (!ok)
                {
                    output.WriteLine("No se ha cambiado el modo del sistema. Corrige el problema (¿el contenedor de PostgreSQL existe? ¿el sistema está parado?) y repite.");
                    return 1;
                }
            }

            foreach (var skipped in transfer.Skipped)
            {
                output.WriteLine($"– {skipped}");
            }
        }

        var result = single
            ? AspireGenerator.Generate(root, name, services, extracted: extracted)
            : AspireGenerator.Generate(root, name, services, monolith: action == "on");
        output.WriteLine(single
            ? (action == "extract"
                ? $"✔ {target!.Name} sale del monolito: es un microservicio junto a {GatewayGenerator.ProjectName(name)}, con su propia base de datos ({target.ResourceName}-db)."
                : $"✔ {target!.Name} vuelve al monolito: un módulo más de {GatewayGenerator.ProjectName(name)}.")
            : result.Monolith
            ? $"✔ {result.AppHostName}: monolito modular (los servicios corren dentro de {GatewayGenerator.ProjectName(name)})"
            : $"✔ {result.AppHostName}: microservicios (un proceso por servicio; el gateway {(result.Gateway is null ? "no está" : "sigue delante")})");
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

        output.WriteLine();
        output.WriteLine(result.Monolith
            ? MonolithText(name, services, result.Extracted)
            : "Cada servicio vuelve a ser un proyecto en el AppHost, con su broker (Kafka / Service Bus) si lo usa.");
        if (!moveData && transfer.Moves.Count > 0)
        {
            output.WriteLine($"Los datos de {string.Join(", ", transfer.Moves.Select(m => m.Service))} no se han movido: siguen en {string.Join(", ", transfer.Moves.Select(m => m.From).Distinct())}. " +
                             $"Para llevarlos: stratum monolith {string.Join(' ', positional)} --move-data (te enseña qué hará; con --yes lo hace).");
        }

        return 0;
    }

    private static string MonolithText(string name, IReadOnlyList<AspireService> services, IReadOnlySet<string> extracted)
    {
        var layout = new MonolithLayout(extracted);
        var modules = layout.Modules(services);
        var outside = services.Where(s => !layout.IsModule(s)).ToList();
        return $"Monolito modular: {GatewayGenerator.ProjectName(name)} ejecuta {modules.Count} servicio(s) como módulos de un solo proceso " +
        $"({string.Join(", ", modules.Select(s => s.ResourceName))}).\n" +
        (outside.Count == 0 ? string.Empty
            : $"  · Fuera, como microservicios: {string.Join(", ", outside.Select(s => s.ResourceName))} (con su propia base de datos; " +
              $"{(layout.InProcessEvents(services) ? "los eventos siguen dentro del proceso" : "los eventos pasan por el broker del sistema, también entre módulos")}).\n") +
        "  · Cada módulo ejecuta su propio Program (tu código, sus migraciones) con su configuración, escuchando solo en 127.0.0.1.\n" +
        (layout.InProcessEvents(services)
            ? "  · Los eventos van de un módulo a otro dentro del proceso (outbox e inbox de cada uno: no se pierden). Sin Kafka.\n"
            : "  · Los eventos pasan por el broker del sistema (outbox e inbox de cada uno), para llegar también a los de fuera.\n") +
        "  · Los módulos con esquema propio comparten una base de datos, cada uno en su esquema; el gateway es la única dirección pública.\n" +
        "  · Ajustes de un módulo: Modules:<nombre>:<clave> (p. ej. Modules__orders__Auth__Audience).\n" +
        "  · Sacar un módulo a su propio microservicio: stratum monolith extract <Servicio> (--move-data: con sus datos); volver: include.\n" +
        "  · aspire run arranca el gateway con todo dentro. Para volver a microservicios: stratum monolith off (--move-data: con sus datos)";
    }

    private static int CacheCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum cache [status] | on [--entity <Entidad>]... | off [--entity <Entidad>]...  [--path <servicio>] [--dry-run]\n" +
                             "     stratum cache store redis|valkey|garnet  [--path <carpeta del sistema>]";
        var path = ".";
        var dryRun = false;
        var positional = new List<string>();
        var entities = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": dryRun = true; break;
                case "--entity" or "-e": entities.AddRange(Value(args, ref i, args[i]).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i].ToLowerInvariant());
                    break;
            }
        }

        var action = positional.Count == 0 ? "status" : positional[0];
        if (action == "store")
        {
            if (positional.Count != 2 || entities.Count > 0)
            {
                throw new StratumException(usage);
            }

            if (ServiceGenerator.FindDefinition(path) is not null)
            {
                throw new StratumException("Esta carpeta es un servicio. El servidor de caché es del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
            }

            var name = AspireGenerator.DefaultSystemName(path);
            var services = AspireGenerator.Discover(path);
            var result = AspireGenerator.Generate(path, name, services, cache: positional[1]);
            var store = AspireGenerator.CacheStore(path, name) ?? AspireGenerator.CacheRedis;
            output.WriteLine($"✔ {result.AppHostName}: servidor de caché {store}");
            foreach (var file in result.Created)
            {
                output.WriteLine($"  + {file}");
            }

            foreach (var file in result.Updated)
            {
                output.WriteLine($"  ~ {file}");
            }

            if (!AspireGenerator.UsesCache(services))
            {
                output.WriteLine("Ningún servicio usa todavía la caché: actívala en los que quieras (stratum cache on --path <servicio>).");
            }

            return 0;
        }

        if (positional.Count > 1 || action is not ("status" or "on" or "off"))
        {
            throw new StratumException(usage);
        }

        if (ServiceGenerator.FindDefinition(path) is null)
        {
            throw new StratumException($"'{Path.GetFullPath(path)}' no es un servicio de Stratum (no tiene stratum.json). Usa --path <servicio>.");
        }

        var current = ServicePlanner.Load(path);
        var named = entities.Select(e => ServicePlanner.FindEntity(current, e).Name).ToHashSet(StringComparer.Ordinal);
        if (action == "status")
        {
            output.WriteLine(current.Features.Cache
                ? $"Caché: activada (HybridCache; con Aspire, el servidor de caché del sistema). Caducidad: Caching:Expiration (5 min) y Caching:LocalExpiration (30 s)."
                : "Caché: desactivada. Actívala: stratum cache on");
            foreach (var entity in current.Entities)
            {
                var cached = EntityCodeGen.IsCached(current, entity);
                output.WriteLine($"  [{(cached ? "x" : " ")}] {entity.Name}{(current.Features.Cache && !cached ? entity.IsEditable ? " (excluida: stratum cache on --entity " + entity.Name + ")" : " (formato anterior a 0.10)" : string.Empty)}");
            }

            if (current.Features.Cache && current.Persistence is null)
            {
                output.WriteLine("  Sin entidades: inyecta EntityCache o HybridCache en tu código para cachear lo tuyo.");
            }

            return 0;
        }

        var features = current.Features with { Cache = action == "on" || current.Features.Cache };
        var updated = ServicePlanner.SetFeatures(path, current, features);
        IReadOnlyList<EntityDefinition> marked = action switch
        {
            // on: every entity; on --entity: those (turning the cache on, only those; already on, the others stay as they are).
            "on" when named.Count == 0 => [.. current.Entities.Select(e => e with { Cache = null })],
            "on" => [.. current.Entities.Select(e => named.Contains(e.Name) ? e with { Cache = null } : current.Features.Cache ? e : e with { Cache = false })],
            // off --entity: those out; off: the cache goes (and with it every mark).
            _ when named.Count > 0 => [.. current.Entities.Select(e => named.Contains(e.Name) ? e with { Cache = false } : e)],
            _ => [.. current.Entities.Select(e => e with { Cache = null })],
        };
        if (action == "off" && named.Count == 0)
        {
            updated = ServicePlanner.SetFeatures(path, current, current.Features with { Cache = false });
        }

        updated = updated with { Entities = marked };
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
            if (updated.Features.Cache != current.Features.Cache)
            {
                output.WriteLine(updated.Features.Cache
                    ? "La caché del sistema (Redis; otro: stratum cache store valkey|garnet) entra en el AppHost con: stratum aspire (o Ejecutar sistema en el Studio)."
                    : "Actualiza el AppHost (stratum aspire) para que deje de pasarle el servidor de caché.");
            }
        }

        return 0;
    }

    private static int Identity(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum identity [status] | keycloak | none | registration [on [--role <rol>] | off]  [--path <carpeta del sistema>]";
        var root = ".";
        string? role = null;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": root = Value(args, ref i, args[i]); break;
                case "--role": role = Value(args, ref i, args[i]); break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i].ToLowerInvariant());
                    break;
            }
        }

        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. El proveedor de identidad es del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
        }

        var name = AspireGenerator.DefaultSystemName(root);
        var services = AspireGenerator.Discover(root);
        var action = positional.Count == 0 ? "status" : positional[0];
        if (action == "registration" && positional.Count <= 2)
        {
            return RegistrationCommand(root, positional.ElementAtOrDefault(1), role, output);
        }

        if (positional.Count > 1 || role is not null || action is not ("status" or IdentityGenerator.Keycloak or "none" or "off"))
        {
            throw new StratumException(usage);
        }

        if (action == "status")
        {
            output.WriteLine(IdentityGenerator.Mode(root, name) is null
                ? "El sistema no tiene proveedor de identidad local. Añádelo: stratum identity keycloak"
                : IdentityText(name, services, GatewayGenerator.Mode(root, name)));
            return 0;
        }

        var result = AspireGenerator.Generate(root, name, services, identity: action);
        output.WriteLine(result.Identity is null
            ? $"✔ {result.AppHostName}: sin proveedor de identidad local ({IdentityGenerator.RealmFile(name)} se conserva)"
            : $"✔ {result.AppHostName}: Keycloak local en aspire run");
        foreach (var file in result.Created)
        {
            output.WriteLine($"  + {file}");
        }

        foreach (var file in result.Updated)
        {
            output.WriteLine($"  ~ {file}");
        }

        if (result.Identity is not null)
        {
            output.WriteLine();
            output.WriteLine(IdentityText(name, services, result.Gateway));
        }

        return 0;
    }

    private static int Database(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum database [list] | drop <base de datos> [--yes] | schema <Servicio>  [--path <carpeta del sistema>]";
        var root = ".";
        var yes = false;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": root = Value(args, ref i, args[i]); break;
                case "--yes": yes = true; break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        if (ServiceGenerator.FindDefinition(root) is not null)
        {
            throw new StratumException("Esta carpeta es un servicio. Las bases de datos son del sistema: ejecútalo en la carpeta que contiene tus servicios (o usa --path).");
        }

        var action = positional.Count == 0 ? "list" : positional[0].ToLowerInvariant();
        var services = AspireGenerator.Discover(root);
        var appHost = Directory.Exists(root) ? Path.GetFileName(Directory.GetDirectories(root, "*.AppHost").FirstOrDefault()) : null;
        switch (action)
        {
            case "schema" when positional.Count == 2:
            {
                var service = services.FirstOrDefault(s => s.Name.Equals(positional[1], StringComparison.OrdinalIgnoreCase) || s.ResourceName == positional[1])
                    ?? throw new StratumException($"No hay ningún servicio '{positional[1]}' en el sistema: {string.Join(", ", services.Select(s => s.Name))}.");
                var directory = Path.Combine(root, service.RelativeDirectory);
                var current = ServicePlanner.Load(directory);
                if (current.Persistence is not { } persistence)
                {
                    throw new StratumException($"{current.Service.Name} no tiene base de datos.");
                }

                if (current.UsesMongo)
                {
                    throw new StratumException($"{current.Service.Name} usa MongoDB, que no tiene esquemas: cada servicio tiene su base de datos.");
                }

                if (persistence.Schema is { } existing)
                {
                    output.WriteLine($"{current.Service.Name} ya tiene sus tablas en el esquema {existing}.");
                    return 0;
                }

                var schema = PersistenceSettings.DefaultSchema(current.Service.Name);
                var plan = ServicePlanner.Plan(directory, current, current with { Persistence = persistence with { Schema = schema } }, new GenerationOptions { Team = TeamTemplates.Find(directory) });
                plan.Apply();
                PrintPlan(output, plan, dryRun: false);
                output.WriteLine();
                output.WriteLine($"Ahora crea una migración (en el Studio: Datos y migraciones; o dotnet ef migrations add MoveToSchema): EF moverá cada tabla de {current.Service.Name} al esquema {schema} (RenameTable), sin perder datos.");
                output.WriteLine("En el monolito modular (stratum monolith), con su esquema comparte la base de datos del sistema: regenera el AppHost (stratum aspire).");
                return 0;
            }

            case "list" when positional.Count <= 1:
            {
                var inventory = ContainerDatabase.Inventory(appHost, services, startStopped: true);
                if (inventory.Databases.Count == 0)
                {
                    output.WriteLine("No hay bases de datos en los contenedores del sistema.");
                }

                foreach (var database in inventory.Databases)
                {
                    var size = database.SizeBytes is { } bytes ? $"{bytes / 1024d / 1024d:0.0} MB" : "?";
                    output.WriteLine($"  {database.Name,-28} {size,10}  {database.Provider,-9} {database.Container.Name,-24} "
                                     + (database.Orphan ? "⚠ sin servicio: stratum database drop " + database.Name + " --yes" : "→ " + database.Service));
                }

                foreach (var note in inventory.Notes)
                {
                    output.WriteLine($"  ⚠ {note}");
                }

                return 0;
            }

            case "drop" when positional.Count == 2:
            {
                var name = positional[1];
                if (!yes)
                {
                    output.WriteLine($"Se borraría la base de datos {name} (y todos sus datos) del contenedor del sistema, si ningún servicio la usa. Repite con --yes.");
                    return 0;
                }

                var (ok, message) = ContainerDatabase.DropUnused(appHost, services, name);
                output.WriteLine(ok ? $"✔ {message}" : $"✖ {message}");
                return ok ? 0 : 1;
            }

            default:
                throw new StratumException(usage);
        }
    }

    private static string IdentityText(string name, IReadOnlyList<AspireService> services, string? gateway)
    {
        var withAuth = services.Where(s => s.Definition.Features.Auth).Select(s => s.Name).ToList();
        return $"""
            Keycloak (solo en aspire run) en http://localhost:{IdentityGenerator.KeycloakPort}, realm {IdentityGenerator.Realm(name)} ({IdentityGenerator.RealmFile(name)}, tuyo):
              usuario demo / demo; la consola de administración, con el usuario y la contraseña que muestra el dashboard.
              {(gateway == GatewayGenerator.Bff
                  ? $"Gateway BFF: cliente {IdentityGenerator.GatewayClient(name)}, ya configurado. Abre el gateway → Sign in."
                  : $"Sin gateway BFF: tu frontend inicia sesión con el cliente público {IdentityGenerator.SpaClient(name)} (stratum gateway on bff para que lo haga el gateway).")}
              {(withAuth.Count > 0
                  ? $"Servicios con Autenticación ({string.Join(", ", withAuth)}): aceptan sus tokens (Auth:Authority y Audience los pone el AppHost)."
                  : "Ningún servicio tiene Autenticación: actívala (General → Autenticación) para que solo acepten peticiones con token.")}
              Desplegado: en tu servidor (stratum deploy add docker --public-url) Keycloak va con el sistema, en /auth y con sus
              propias contraseñas; en otro sitio, configura Gateway:Oidc y Auth:Authority con tu proveedor real.
            """;
    }

    private static void PrintGateway(TextWriter output, string name, IReadOnlyList<AspireService> services, string mode)
    {
        var (routes, conflicts) = GatewayGenerator.Routes(services);
        output.WriteLine($"Gateway {GatewayGenerator.ProjectName(name)} ({mode}). Rutas (se regeneran con stratum aspire):");
        foreach (var route in routes)
        {
            output.WriteLine($"  /api/v1/{route.Route,-28} → {route.Service.ResourceName}");
        }

        foreach (var service in services.OrderBy(s => s.ResourceName, StringComparer.Ordinal))
        {
            output.WriteLine($"  /services/{service.ResourceName + "/…",-26} → {service.ResourceName} (cualquier endpoint, sin el prefijo)");
        }

        output.WriteLine("  /*                                    → el frontend: wwwroot, o Gateway:Frontend:Url (su servidor de desarrollo)");
        foreach (var conflict in conflicts)
        {
            output.WriteLine($"  ⚠ {conflict}");
        }

        output.WriteLine();
        output.WriteLine(mode == GatewayGenerator.Bff
            ? "BFF: configura Gateway:Oidc (Authority, ClientId, ClientSecret, Scopes) en appsettings.json o user secrets. El frontend entra con /bff/login, sale con /bff/logout, pregunta con /bff/user y manda X-CSRF: 1 en cada llamada a /api."
            : "Proxy: el frontend manda su propio token (Authorization: Bearer ...) y el gateway lo pasa a los servicios. Desde otro origen: Gateway:Cors:Origins.");
        output.WriteLine("aspire run: el gateway sale en el dashboard; desplegado, es la única dirección pública del sistema.");
    }

    private static string DeployName(string target) => target == AspireGenerator.DeployDocker ? "Docker Compose" : "Azure Container Apps";

    private static void PrintDeploy(TextWriter output, IReadOnlyList<string> targets, string? publicUrl = null, string? appHost = null)
    {
        output.WriteLine("Para desplegar, con el CLI de Aspire (aspire), desde la carpeta del sistema:");
        foreach (var target in targets)
        {
            output.WriteLine();
            output.WriteLine($"  {DeployName(target)}:");
            if (targets.Count > 1)
            {
                output.WriteLine($"    $env:STRATUM_DEPLOY = \"{target}\"        # PowerShell (bash: export STRATUM_DEPLOY={target})");
            }

            if (target == AspireGenerator.DeployDocker && publicUrl is not null)
            {
                // On the server: the clone of the repository there, with Docker, the .NET SDK, the Aspire CLI and Node.js.
                output.WriteLine($"    En el servidor (Linux con Docker, .NET 10 SDK, CLI de Aspire y Node.js 22+; puertos 80 y 443 abiertos),");
                output.WriteLine($"    con el nombre {new Uri(publicUrl).Host} apuntando a su IP:");
                output.WriteLine("      git pull");
                output.WriteLine("      aspire deploy                     # compila las imágenes y el backoffice, y docker compose up allí");
                output.WriteLine($"    Después: {publicUrl} (Caddy pide el certificado HTTPS la primera vez).");
                output.WriteLine($"    Contraseñas del servidor (admin de Keycloak en {publicUrl}/auth/admin, usuarios del realm): {appHost ?? "<Sistema>.AppHost"}/.deploy/secrets.json");
                output.WriteLine("    El resto de puertos solo en el servidor: ssh -L 18888:localhost:18888 <servidor> para el dashboard.");
                continue;
            }

            if (target == AspireGenerator.DeployDocker)
            {
                output.WriteLine("    aspire deploy                       # docker compose up en esta máquina (pide las contraseñas)");
                output.WriteLine("    aspire publish -o deploy/docker     # solo docker-compose.yaml y .env, para llevarlos a otro servidor");
            }
            else
            {
                output.WriteLine("    az login");
                output.WriteLine("    aspire deploy                       # pide suscripción, región y contraseñas; crea los recursos y despliega");
            }
        }
    }

    private static int Upgrade(string[] args, TextWriter output)
    {
        var path = ".";
        var target = StratumInfo.Version;
        var dryRun = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--to":
                    target = Value(args, ref i, args[i]);
                    if (!SemVer().IsMatch(target))
                    {
                        throw new StratumException($"'{target}' no es una versión válida (p. ej. 0.3.0).");
                    }

                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum upgrade [--path <servicio o sistema>] [--to <versión>] [--dry-run]");
            }
        }

        var full = Path.GetFullPath(path);
        var isSystem = ServiceGenerator.FindDefinition(full) is null;

        // 1. Services from before 0.22 (msg.json, Msg.* packages): move them to the Stratum names first.
        var legacy = LegacyMigration.LegacyServices(full);
        var edits = legacy.SelectMany(LegacyMigration.PlanService).ToList();
        if (isSystem)
        {
            edits.AddRange(LegacyMigration.PlanSystem(full));
        }

        if (edits.Count > 0)
        {
            output.WriteLine($"Nombres anteriores a Stratum 0.22 (Msg.*, msg.json, MsgWiring): {legacy.Count} servicio(s) a migrar{(dryRun ? " (--dry-run, no se escribe nada)" : string.Empty)}:");
            foreach (var edit in edits.OrderBy(e => e.Path, StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(full, edit.Path).Replace('\\', '/');
                var mark = edit.NewPath is null ? "-" : edit.NewPath != edit.Path ? "→" : "~";
                var to = edit.NewPath is { } n && n != edit.Path ? $" → {Path.GetRelativePath(full, n).Replace('\\', '/')}" : string.Empty;
                output.WriteLine($"  {mark} {relative}{to}  ({edit.Reason})");
            }

            output.WriteLine("  Después se regeneran los .g.cs (StratumWiring.g.cs…) y el AppHost, y los paquetes pasan a Stratum.* " + target + ".");
            output.WriteLine("  Las tablas msg_outbox/msg_inbox y las cabeceras de los mensajes no cambian: la base de datos y los demás servicios siguen funcionando.");
            if (dryRun)
            {
                return 0;
            }

            LegacyMigration.Apply(edits);
            output.WriteLine();
        }
        else if (dryRun)
        {
            output.WriteLine("No hay nada con los nombres anteriores. Sin --dry-run, actualiza los paquetes Stratum.* a " + target + ".");
            return 0;
        }

        // 2. Package versions (and, for migrated services, the generated code with the new names).
        var services = isSystem
            ? AspireGenerator.Discover(full).Select(s => Path.GetFullPath(Path.Combine(full, s.RelativeDirectory))).ToList()
            : [full];
        if (services.Count == 0)
        {
            throw new StratumException($"No hay servicios de Stratum en '{full}'.");
        }

        foreach (var service in services)
        {
            UpgradeService(service, target, migrated: legacy.Contains(service), output);
            if (File.Exists(Path.Combine(service, ServiceGenerator.DefinitionFileName)) && NameClashes.Existing(ServicePlanner.Load(service)) is { Count: > 0 } clashes)
            {
                output.WriteLine($"  ⚠ Nombres que el compilador puede confundir en {Path.GetFileName(service)} (el código generado ya lo tiene en cuenta; el tuyo, revísalo):");
                foreach (var clash in clashes)
                {
                    output.WriteLine($"    · {clash}");
                }
            }
        }

        if (isSystem && legacy.Count > 0 && Directory.EnumerateDirectories(full, "*.AppHost").Any())
        {
            var result = AspireGenerator.Generate(full, AspireGenerator.DefaultSystemName(full), AspireGenerator.Discover(full));
            output.WriteLine($"✔ {result.AppHostName} regenerado (StratumServices.g.cs)");
        }

        output.WriteLine();
        output.WriteLine("Siguientes pasos: dotnet build && dotnet test, y revisa las notas de la versión.");
        return 0;
    }

    private static void UpgradeService(string directory, string target, bool migrated, TextWriter output)
    {
        var result = ServiceUpgrader.Upgrade(directory, target);
        var name = Path.GetFileName(directory);
        if (migrated)
        {
            // Regenerate with the new templates: StratumWiring.g.cs and the rest of the .g.cs with the new names.
            var definition = ServicePlanner.Load(directory);
            var plan = ServicePlanner.Plan(directory, definition, definition, new GenerationOptions { Team = TeamTemplates.Find(directory) });
            plan.Apply();
            output.WriteLine($"✔ {name}: migrado a Stratum {result.ToVersion} ({plan.Changes.Count} archivo(s) generados de nuevo)");
            foreach (var warning in plan.Warnings)
            {
                output.WriteLine($"  ⚠ {warning}");
            }
        }
        else if (result.FromVersion == result.ToVersion)
        {
            output.WriteLine($"✔ {name}: ya está en Stratum {result.ToVersion}");
        }
        else
        {
            output.WriteLine($"✔ {name}: Stratum {result.FromVersion} → {result.ToVersion} ({string.Join(", ", result.Packages)})");
        }

        if (!migrated && result.Regenerated > 0)
        {
            output.WriteLine($"  ↻ {result.Regenerated} archivo(s) generados de nuevo con las plantillas de {result.ToVersion}");
        }

        foreach (var hint in result.Hints)
        {
            output.WriteLine($"  ℹ {hint}");
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")]
    private static partial System.Text.RegularExpressions.Regex SemVer();

    /// <summary>"stratum import openapi": a new service (or new entities in an existing one) from an OpenAPI document.</summary>
    private static int Import(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum import openapi <fichero o URL .json|.yaml> [--name <Servicio>] [-o <carpeta>] [--architecture vertical-slice|clean-ddd]\n" +
                             "     [--db postgres|sqlserver|mongodb] [--path <servicio existente>] [--dry-run] [opciones de 'stratum new']";
        if (args.Length < 2 || args[0] != "openapi")
        {
            throw new StratumException(usage);
        }

        var source = args[1];
        string? name = null, existing = null, architecture = null, db = null;
        var dryRun = false;
        var passThrough = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--name":
                    name = Value(args, ref i, args[i]);
                    break;
                case "--path":
                    existing = Value(args, ref i, args[i]);
                    break;
                case "--architecture" or "-a":
                    architecture = Architectures.Validate(Value(args, ref i, args[i]).ToLowerInvariant());
                    break;
                case "--db":
                    db = Value(args, ref i, args[i]).ToLowerInvariant();
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "-o" or "--output" or "--package-source":
                    passThrough.Add(args[i]);
                    passThrough.Add(Value(args, ref i, args[i]));
                    break;
                default:
                    if (!args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    passThrough.Add(args[i]);   // --no-docker, --auth, --force...
                    break;
            }
        }

        var text = source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? Download(source)
            : File.Exists(source) ? File.ReadAllText(source) : throw new StratumException($"No existe el archivo '{source}'.");
        var doc = OpenApiImporter.Load(text);

        ServiceDefinition? current = existing is not null ? ServicePlanner.Load(existing) : null;
        var prepared = OpenApiImporter.Prepare(doc, current, name, architecture);
        var accepted = prepared.Entities;
        var serviceName = prepared.ServiceName;
        var definition = current ?? new ServiceDefinition { Service = new ServiceInfo { Name = serviceName }, Architecture = prepared.Architecture };
        output.WriteLine(prepared.Report());
        output.WriteLine();
        if (accepted.Count == 0)
        {
            output.WriteLine("No hay nada que generar.");
            return 0;
        }

        if (current is not null)
        {
            var provider = ServicePlanner.ResolveProvider(db, current.Persistence);
            var withEnums = prepared.Enums.Count == 0 ? current : current with { Enums = [.. current.Enums ?? [], .. prepared.Enums] };
            withEnums = prepared.Types.Count == 0 ? withEnums : withEnums with { Types = [.. withEnums.Types ?? [], .. prepared.Types] };
            var plan = ServicePlanner.AddEntities(existing!, withEnums, accepted, provider, new GenerationOptions { Team = TeamTemplates.Find(existing!) });
            PrintPlan(output, plan, dryRun);
            if (!dryRun && plan.Changes.Count > 0)
            {
                plan.Apply();
            }

            return 0;
        }

        var full = definition with
        {
            Entities = accepted,
            Enums = prepared.Enums.Count == 0 ? null : prepared.Enums,
            Types = prepared.Types.Count == 0 ? null : prepared.Types,
            Persistence = PersistenceSettings.For(ServicePlanner.ResolveProvider(db, null), serviceName),
            StratumVersion = StratumInfo.Version,
        };
        ModelRules.Validate(full);
        if (dryRun)
        {
            output.WriteLine($"Vista previa (--dry-run): se crearía el servicio {serviceName}. Repite sin --dry-run para crearlo.");
            return 0;
        }

        var temp = Path.Combine(Path.GetTempPath(), $"stratum-import-{Guid.NewGuid():N}.json");
        File.WriteAllText(temp, ServiceGenerator.Serialize(full));
        try
        {
            return New(["--from", temp, .. passThrough], output);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static string Download(string url)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            return http.GetStringAsync(new Uri(url)).GetAwaiter().GetResult();
        }
        catch (HttpRequestException ex)
        {
            throw new StratumException($"No se pudo descargar {url}: {ex.Message}", ex);
        }
    }

    private static ServiceDefinition LoadDefinition(string path, string? nameOverride)
    {
        if (!File.Exists(path))
        {
            throw new StratumException($"No existe el archivo '{path}'.");
        }

        var definition = ServiceGenerator.Deserialize(File.ReadAllText(path));
        return nameOverride is null
            ? definition
            : definition with { Service = definition.Service with { Name = ServiceName.Normalize(nameOverride) } };
    }

    private static int Entity(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum entity list|update|remove|convert <Entidad> [opciones]. Usa 'stratum --help'.";
        if (args.Length == 0)
        {
            throw new StratumException(usage);
        }

        if (args[0] == "operation")
        {
            return EntityOperations(args[1..], output);
        }

        if (args[0] == "lifecycle")
        {
            return EntityLifecycle(args[1..], output);
        }

        if (args[0] == "audit")
        {
            return EntityAudit(args[1..], output);
        }

        var action = args[0];
        string? name = null, props = null;
        var path = ".";
        bool dryRun = false, deleteOwn = false;
        var renames = new List<PropertyRename>();

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--props" when action == "update":
                    props = Value(args, ref i, args[i]);
                    break;
                case "--rename" when action == "update":
                    var pair = Value(args, ref i, args[i]).Split('=', StringSplitOptions.TrimEntries);
                    if (pair.Length != 2 || pair[0].Length == 0 || pair[1].Length == 0)
                    {
                        throw new StratumException("--rename espera Viejo=Nuevo (p. ej. --rename Name=Title).");
                    }

                    renames.Add(new PropertyRename { Entity = string.Empty, From = pair[0], To = pair[1] });
                    break;
                case "--delete-own-files" when action == "remove":
                    deleteOwn = true;
                    break;
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (name is null && !args[i].StartsWith('-'))
                    {
                        name = args[i];
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'.");
            }
        }

        var current = ServicePlanner.Load(path);
        if (action == "list")
        {
            ListEntities(output, current);
            return 0;
        }

        var entityName = name ?? throw new StratumException($"Falta el nombre de la entidad. {usage}");
        var updated = action switch
        {
            "update" => ServicePlanner.UpdateEntity(
                current,
                entityName,
                PropertyTypes.Parse(props ?? throw new StratumException("Falta --props con la lista completa de propiedades (las que no estén se eliminan)."), current.EnumNames, current.TypeNames),
                renames),
            "remove" => ServicePlanner.RemoveEntity(current, entityName),
            "convert" => ServicePlanner.ConvertEntity(current, entityName),
            _ => throw new StratumException(usage),
        };

        var team = TeamTemplates.Find(path);
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = team }, deleteOwn);
        PrintPlan(output, plan, dryRun);

        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
            if (action == "convert")
            {
                output.WriteLine();
                output.WriteLine("La base de datos no cambia. Si habías personalizado los archivos reemplazados, pasa esos cambios a las clases partial.");
            }
            else if (current.Persistence is not null)
            {
                output.WriteLine();
                output.WriteLine(current.UsesMongo ? "Siguientes pasos:" : "Siguientes pasos (o desde el Studio: Datos y migraciones):");
                foreach (var line in NextSteps.AfterModelChange(path, current, "<Nombre>", path))
                {
                    output.WriteLine("  " + line);
                }
            }
        }

        return 0;
    }

    /// <summary>"stratum enum list|add|update|remove": enumerations entities use as property types.</summary>
    /// <summary>"stratum type" (item types) and "stratum valueobject" (value objects): both live in stratum.json "types".</summary>
    private static int Types(string[] args, TextWriter output, bool valueObjects = false)
    {
        var command = valueObjects ? "valueobject" : "type";
        var usage = $"Uso: stratum {command} list | add <Nombre> --props \"Campo:tipo, ...\" | update <Nombre> --props \"...\" | remove <Nombre>  [--path <servicio>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("list" or "add" or "update" or "remove"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        string? name = null, props = null;
        var path = ".";
        var dryRun = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--props":
                    props = Value(args, ref i, args[i]);
                    break;
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (name is null && !args[i].StartsWith('-'))
                    {
                        name = args[i];
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var current = ServicePlanner.Load(path);
        var mine = (current.Types ?? []).Where(t => t.IsValueObject == valueObjects).ToList();
        if (action == "list")
        {
            if (mine.Count == 0)
            {
                output.WriteLine(valueObjects
                    ? $"{current.Service.Name} no tiene value objects. Crea uno: stratum valueobject add Money --props \"Currency:string, Value:decimal\""
                    : $"{current.Service.Name} no tiene tipos de elemento. Crea uno: stratum type add OrderItem --props \"ProductId:guid, Quantity:int\"");
                return 0;
            }

            foreach (var t in mine)
            {
                var usages = ModelRules.TypeUsages(current, t.Name);
                output.WriteLine($"{t.Name}: {PropertyTypes.Spec(t.Properties)}{(usages.Count == 0 ? "  (sin usar)" : $"  ← {string.Join(", ", usages)}")}");
            }

            return 0;
        }

        if (name is null)
        {
            throw new StratumException($"Falta el nombre del tipo. {usage}");
        }

        var what = valueObjects ? "value object" : "tipo";
        var other = (current.Types ?? []).FirstOrDefault(t => t.IsValueObject != valueObjects && t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
        {
            throw new StratumException(other.IsValueObject
                ? $"{other.Name} es un value object: usa stratum valueobject {action} {other.Name}."
                : $"{other.Name} es un tipo de elemento: usa stratum type {action} {other.Name}{(action == "add" ? " (o elige otro nombre)" : string.Empty)}.");
        }

        ServiceDefinition updated;
        if (action == "remove")
        {
            updated = ServicePlanner.RemoveType(current, name);
        }
        else
        {
            var exists = mine.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (action == "add" && exists)
            {
                throw new StratumException($"El {what} '{name}' ya existe: cámbialo con stratum {command} update {name} --props \"...\".");
            }

            if (action == "update" && !exists)
            {
                throw new StratumException($"No existe el {what} '{name}'. Créalo con stratum {command} add {name} --props \"...\".");
            }

            updated = ServicePlanner.SetType(current, name,
                ServicePlanner.ParseTypeProperties(current, props ?? throw new StratumException($"Falta --props (la lista completa: las que no estén se eliminan). {usage}")),
                valueObject: valueObjects);
        }

        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        PrintPlan(output, plan, dryRun);
        var used = action == "remove" ? [] : ModelRules.TypeUsages(updated, ServiceName.Normalize(name));
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
            if (action == "add")
            {
                var added = ServiceName.Normalize(name);
                output.WriteLine();
                output.WriteLine(valueObjects
                    ? $"Úsalo en una entidad: stratum relation compose <Entidad>.<Propiedad> {added} [--optional | --list], o en --props: \"Price:{added}\" (\"{added}?\" opcional, \"{added}[]\" lista).\n" +
                      $"Su comportamiento y sus reglas propias van en ValueObjects/{added}.cs, que es tuyo."
                    : $"Úsalo como lista en una entidad: stratum entity update <Entidad> --props \"..., Items:{added}[]\"");
            }
            else if (used.Count > 0 && updated.Persistence is not null)
            {
                output.WriteLine();
                output.WriteLine($"Cambia lo que se guarda de {string.Join(", ", used)}. Siguientes pasos:");
                foreach (var line in NextSteps.AfterModelChange(path, updated, $"Change{ServiceName.Normalize(name)}", path))
                {
                    output.WriteLine("  " + line);
                }
            }
        }

        return 0;
    }

    private static int Enums(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum enum list | add <Nombre> --values \"A, B, C\" | update <Nombre> --values \"...\" | remove <Nombre>  [--path <servicio>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("list" or "add" or "update" or "remove"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        string? name = null, values = null;
        var path = ".";
        var dryRun = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--values":
                    values = Value(args, ref i, args[i]);
                    break;
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (name is null && !args[i].StartsWith('-'))
                    {
                        name = args[i];
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var current = ServicePlanner.Load(path);
        if (action == "list")
        {
            if (current.Enums is not { Count: > 0 })
            {
                output.WriteLine($"{current.Service.Name} no tiene enumerados. Crea uno: stratum enum add OrderStatus --values \"Draft, Confirmed\"");
                return 0;
            }

            foreach (var e in current.Enums)
            {
                var usages = ModelRules.EnumUsages(current, e.Name);
                output.WriteLine($"{e.Name}: {string.Join(", ", e.Values)}{(usages.Count == 0 ? "  (sin usar)" : $"  ← {string.Join(", ", usages)}")}");
            }

            return 0;
        }

        if (name is null)
        {
            throw new StratumException($"Falta el nombre del enumerado. {usage}");
        }

        IReadOnlyList<string> removed = [];
        ServiceDefinition updated;
        if (action == "remove")
        {
            updated = ServicePlanner.RemoveEnum(current, name);
        }
        else
        {
            var exists = current.EnumNames.Contains(name, StringComparer.OrdinalIgnoreCase);
            if (action == "add" && exists)
            {
                throw new StratumException($"El enumerado '{name}' ya existe: cámbialo con stratum enum update {name} --values \"...\".");
            }

            if (action == "update" && !exists)
            {
                throw new StratumException($"No existe el enumerado '{name}'. Créalo con stratum enum add {name} --values \"...\".");
            }

            updated = ServicePlanner.SetEnum(current, name, ModelRules.ParseEnumValues(values ?? throw new StratumException($"Falta --values. {usage}")), out removed);
        }

        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        PrintPlan(output, plan, dryRun);
        var used = action == "remove" ? [] : ModelRules.EnumUsages(updated, ServiceName.Normalize(name));
        if (removed.Count > 0 && used.Count > 0)
        {
            output.WriteLine($"⚠ Quitas {string.Join(", ", removed)}: si alguna fila de {string.Join(", ", used)} los tiene guardados, fallará al leerse. " +
                             "Cámbialas antes (UPDATE … SET … = 'Otro') o añade ese paso a la migración.");
        }

        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
            if (action == "add")
            {
                output.WriteLine();
                output.WriteLine($"Úsalo como tipo de una propiedad: stratum entity update <Entidad> --props \"..., Status:{ServiceName.Normalize(name)}\"");
            }
        }

        return 0;
    }

    /// <summary>"stratum entity lifecycle": the state and transitions of an aggregate (clean-ddd); without options, shows them.</summary>
    /// <summary>"stratum entity audit": the history of an entity's changes, on or off.</summary>
    private static int EntityAudit(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum entity audit <Entidad> [--off] [--path] [--dry-run]";
        string? name = null;
        var path = ".";
        var dryRun = false;
        var off = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--off": off = true; break;
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": dryRun = true; break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default:
                    if (!args[i].StartsWith('-') && name is null)
                    {
                        name = args[i];
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (name is null)
        {
            throw new StratumException(usage);
        }

        var current = ServicePlanner.Load(path);
        var entity = ServicePlanner.FindEntity(current, name);
        var updated = ServicePlanner.SetAudit(current, entity.Name, audit: !off);
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        output.WriteLine(off
            ? $"{entity.Name} ya no guarda historial (la tabla audit_entries y lo guardado se quedan)."
            : $"{entity.Name} guarda su historial: GET /api/v1/{ServiceName.ToKebab(entity.Plural)}/{{id}}/history.");
        return 0;
    }

    private static int EntityLifecycle(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum entity lifecycle <Entidad> [--state <Propiedad>] [--transition \"Op: Origen, Origen -> Destino\" ...] [--off] [--path] [--dry-run]";
        string? name = null, state = null;
        var transitions = new List<LifecycleTransition>();
        var path = ".";
        var dryRun = false;
        var off = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--state": state = Value(args, ref i, args[i]); break;
                case "--transition": transitions.Add(ServicePlanner.ParseTransition(Value(args, ref i, args[i]))); break;
                case "--off": off = true; break;
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": dryRun = true; break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default:
                    if (!args[i].StartsWith('-') && name is null)
                    {
                        name = args[i];
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (name is null)
        {
            throw new StratumException(usage);
        }

        var current = ServicePlanner.Load(path);
        var entity = ServicePlanner.FindEntity(current, name);
        if (state is null && transitions.Count == 0 && !off)
        {
            output.WriteLine(entity.Lifecycle is null
                ? $"{entity.Name} no tiene ciclo de vida. Defínelo con --state <Propiedad> --transition \"Op: Origen -> Destino\"."
                : LifecycleDiagram.Text(current, entity));
            return 0;
        }

        LifecycleDefinition? lifecycle = null;
        if (!off)
        {
            var property = state ?? entity.Lifecycle?.Property
                ?? throw new StratumException($"Falta --state: la propiedad enumerada que es el estado de {entity.Name}.");
            lifecycle = new LifecycleDefinition
            {
                Property = entity.Properties.FirstOrDefault(p => p.Name.Equals(property, StringComparison.OrdinalIgnoreCase))?.Name ?? property,
                Transitions = transitions.Count > 0 ? transitions : entity.Lifecycle?.Transitions ?? [],
            };
        }

        var updated = ServicePlanner.SetLifecycle(current, entity.Name, lifecycle);
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        if (lifecycle is not null)
        {
            output.WriteLine();
            output.WriteLine(LifecycleDiagram.Text(updated, ServicePlanner.FindEntity(updated, entity.Name)));
        }

        return 0;
    }

    /// <summary>"stratum entity operation add|remove": business operations of an aggregate (clean-ddd).</summary>
    private static int EntityOperations(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum entity operation add <Entidad> <Operación> [--params \"Campo:tipo, ...\"] [--event <Evento>] [--publish] [--path] [--dry-run]\n" +
                             "     stratum entity operation publish <Entidad> <Operación> [--off] [--path] [--dry-run]\n" +
                             "     stratum entity operation remove <Entidad> <Operación> [--path] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("add" or "remove" or "publish"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        var positional = new List<string>();
        string? parameters = null, eventName = null;
        var path = ".";
        var dryRun = false;
        var publish = false;
        var off = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--publish" when action == "add":
                    publish = true;
                    break;
                case "--off" when action == "publish":
                    off = true;
                    break;
                case "--params" when action == "add":
                    parameters = Value(args, ref i, args[i]);
                    break;
                case "--event" when action == "add":
                    eventName = Value(args, ref i, args[i]);
                    break;
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (!args[i].StartsWith('-') && positional.Count < 2)
                    {
                        positional.Add(args[i]);
                        break;
                    }

                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (positional.Count < 2)
        {
            throw new StratumException(usage);
        }

        var current = ServicePlanner.Load(path);
        var entity = ServicePlanner.FindEntity(current, positional[0]);
        string? messagingNote = null;
        var start = (action == "add" && publish) || (action == "publish" && !off) ? ServicePlanner.EnsureMessaging(path, current, null, out messagingNote) : current;
        var updated = action switch
        {
            "add" => ServicePlanner.AddOperation(start, entity.Name,
                ModelRules.ParseOperation(entity.Name, positional[1], parameters, eventName, current.EnumNames, current.TypeNames) with { Publish = publish ? true : null }),
            "publish" => ServicePlanner.PublishOperation(start, entity.Name, positional[1], !off),
            _ => ServicePlanner.RemoveOperation(current, entity.Name, positional[1]),
        };

        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        if (messagingNote is not null)
        {
            output.WriteLine("ℹ " + messagingNote);
        }

        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
            var published = IntegrationEvents.Of(updated, ServicePlanner.FindEntity(updated, entity.Name))
                .FirstOrDefault(e => e.Operation?.Name == ServiceName.Normalize(positional[1]));
            if (action == "add")
            {
                var operation = ServiceName.Normalize(positional[1]);
                output.WriteLine();
                output.WriteLine($"Escribe la regla en src/{current.Service.Name}.Domain/{entity.Plural}/{entity.Name}.{operation}.cs (es tuyo).");
                output.WriteLine($"Endpoint: POST /api/v1/{EntityCodeGen.Kebab(entity.Plural)}/{{id}}/{EntityCodeGen.Kebab(operation)}");
            }

            if (action != "remove" && published is not null)
            {
                output.WriteLine($"Evento de integración: {published.EventClass} en el topic {published.Topic}. Otro servicio lo escucha con:");
                output.WriteLine($"  stratum subscribe <carpeta de {current.Service.Name}> {entity.Name}.{published.Name} --path <servicio>");
                output.WriteLine("Regenera el AppHost (stratum aspire) si usas Azure Service Bus: el emulador necesita el topic.");
            }
            else
            {
                output.WriteLine();
                output.WriteLine($"Tu archivo {entity.Name}.{ServiceName.Normalize(positional[1])}.cs se conserva: bórralo si ya no lo necesitas.");
            }
        }

        return 0;
    }

    private static int Feature(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum feature list|on|off <feature>... | stratum feature convert  [--path <carpeta>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("list" or "on" or "off" or "convert"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        var path = ".";
        var dryRun = false;
        var names = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (args[i].StartsWith('-') || action is "list" or "convert")
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    names.Add(ResolveFeature(args[i], args[i]));
                    break;
            }
        }

        var current = ServicePlanner.Load(path);
        var team = TeamTemplates.Find(path);
        var options = new GenerationOptions { Team = team };

        if (action == "list")
        {
            foreach (var name in FeatureSet.Names)
            {
                output.WriteLine($"  [{(current.Features.IsEnabled(name) ? "x" : " ")}] {name}");
            }

            if (!ServicePlanner.UsesStratumWiring(path, current))
            {
                output.WriteLine();
                output.WriteLine("Program.cs es anterior a Stratum 0.12: para cambiar features, primero: stratum feature convert --dry-run");
            }

            return 0;
        }

        ChangePlan plan;
        if (action == "convert")
        {
            plan = ServicePlanner.ConvertWiring(path, current, options);
        }
        else
        {
            if (names.Count == 0)
            {
                throw new StratumException($"Indica qué features. Válidas: {string.Join(", ", FeatureSet.Names)}.");
            }

            var features = names.Aggregate(current.Features, (set, name) => set.With(name, action == "on"));
            plan = ServicePlanner.Plan(path, current, ServicePlanner.SetFeatures(path, current, features), options);
        }

        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        return 0;
    }

    private static int Messaging(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum messaging on --broker kafka|azureServiceBus|inMemory | stratum messaging off  [--path <carpeta>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("on" or "off"))
        {
            throw new StratumException(usage);
        }

        var path = ".";
        var dryRun = false;
        string? broker = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--broker" when args[0] == "on":
                    broker = Value(args, ref i, args[i]);
                    break;
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (args[0] == "on" && broker is null)
        {
            throw new StratumException($"Falta --broker. Válidos: {string.Join(", ", MessagingSettings.Brokers)}.");
        }

        var current = ServicePlanner.Load(path);
        var updated = ServicePlanner.SetMessaging(path, current, broker);
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
            if (updated.Messaging is not null && current.Messaging is null && current.HasMigrations)
            {
                output.WriteLine();
                output.WriteLine("Siguiente paso: crea la migración con las tablas msg_outbox, msg_inbox y msg_received (Studio, o dotnet ef migrations add AddMessaging).");
            }

            if (updated.Messaging?.Broker == MessagingSettings.Kafka)
            {
                output.WriteLine("Para ejecutarlo con Kafka, regenera el AppHost (stratum aspire, o desde el Studio): añade Kafka y Kafka UI.");
            }
            else if (updated.Messaging?.Broker == MessagingSettings.AzureServiceBus)
            {
                output.WriteLine("Para ejecutarlo, regenera el AppHost (stratum aspire, o desde el Studio): añade el emulador de Service Bus con sus topics y suscripciones.");
            }
        }

        return 0;
    }

    private static int Events(string[] args, TextWriter output)
    {
        if (args.Length > 0 && args[0] == "map")
        {
            return EventsMap(args[1..], output);
        }

        if (args.Length > 0 && args[0] == "asyncapi")
        {
            return EventsAsyncApi(args[1..], output);
        }

        if (args.Length > 0 && args[0] == "check")
        {
            return EventsCheck(args[1..], output);
        }

        const string usage = "Uso: stratum events on|off <Entidad>... [--path <carpeta>] [--dry-run]";
        if (args.Length < 2 || args[0] is not ("on" or "off"))
        {
            throw new StratumException(usage);
        }

        var path = ".";
        var dryRun = false;
        var names = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    names.Add(args[i]);
                    break;
            }
        }

        var current = ServicePlanner.Load(path);
        string? note = null;
        var start = args[0] == "on" ? ServicePlanner.EnsureMessaging(path, current, null, out note) : current;
        var updated = names.Aggregate(start, (definition, name) => ServicePlanner.SetPublishEvents(definition, name, args[0] == "on"));
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        if (note is not null)
        {
            output.WriteLine("ℹ " + note);
        }

        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        return 0;
    }

    private static int Subscribe(string[] args, TextWriter output, bool subscribe)
    {
        var usage = subscribe
            ? "Uso: stratum subscribe <carpeta del publicador> <Entidad>[.Evento] | stratum subscribe --sync  [--path <servicio>] [--dry-run]"
            : "Uso: stratum unsubscribe <Publicador> <Entidad>[.Evento] [--path <servicio>] [--dry-run]";
        var path = ".";
        bool dryRun = false, sync = false, prune = false;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--sync" when subscribe:
                    sync = true;
                    break;
                case "--prune" when subscribe:
                    prune = true;
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var current = ServicePlanner.Load(path);
        ServiceDefinition updated;
        if (sync)
        {
            var others = Neighbours(path);
            updated = ServicePlanner.SyncSubscriptions(current, others, prune);
            foreach (var (subscription, latest, problem) in ServicePlanner.CheckSubscriptions(current, others).Where(c => c.Current is null))
            {
                output.WriteLine(prune ? $"✔ {subscription.Topic}: se quita ({problem})" : $"⚠ {subscription.Topic}: {problem} (--prune la quita)");
            }
        }
        else
        {
            if (positional.Count != 2)
            {
                throw new StratumException(usage);
            }

            var parts = positional[1].Split('.', 2);
            updated = current;
            if (subscribe)
            {
                var publisher = ServicePlanner.Load(positional[0]);
                updated = ServicePlanner.EnsureMessaging(path, updated, publisher.Messaging?.Broker, out var note);
                if (note is not null)
                {
                    output.WriteLine("ℹ " + note);
                }

                IReadOnlyList<string> events = parts.Length == 2 ? [parts[1]]
                    : [.. IntegrationEvents.Of(publisher, ServicePlanner.FindEntity(publisher, parts[0])).Select(e => e.Name).DefaultIfEmpty(Subscription.Created)];
                foreach (var name in events)
                {
                    updated = ServicePlanner.Subscribe(updated, ServicePlanner.SubscriptionTo(publisher, parts[0], name));
                }

                if (publisher.Messaging is not null && publisher.Messaging.Broker != updated.Messaging?.Broker)
                {
                    output.WriteLine($"⚠ {publisher.Service.Name} usa '{publisher.Messaging.Broker}' y este servicio '{updated.Messaging?.Broker}': " +
                                     "para que los eventos lleguen, los dos deben usar el mismo broker.");
                }
            }
            else
            {
                IReadOnlyList<string> events = parts.Length == 2 ? [parts[1]]
                    : [.. (current.Subscriptions ?? []).Where(x => x.Service.Equals(positional[0], StringComparison.OrdinalIgnoreCase) && x.Entity.Equals(parts[0], StringComparison.OrdinalIgnoreCase)).Select(x => x.Event)];
                if (events.Count == 0)
                {
                    throw new StratumException($"{current.Service.Name} no escucha eventos de {positional[0]} {parts[0]}.");
                }

                foreach (var name in events)
                {
                    updated = ServicePlanner.Unsubscribe(updated, positional[0], parts[0], name);
                }
            }
        }

        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        return 0;
    }

    /// <summary>The other services of the system the service belongs to (its parent folder, plus stratum.workspace.json).</summary>
    private static List<ServiceDefinition> Neighbours(string serviceDirectory)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(serviceDirectory)) ?? serviceDirectory;
        return [.. AspireGenerator.Discover(parent).Select(s => s.Definition)];
    }

    private static int EventsMap(string[] args, TextWriter output)
    {
        var root = ".";
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--path")
            {
                root = Value(args, ref i, args[i]);
            }
            else
            {
                throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum events map [--path <sistema>]");
            }
        }

        var routes = EventMap.Build(AspireGenerator.Discover(root).Select(s => s.Definition));
        if (routes.Count == 0)
        {
            output.WriteLine("Ningún servicio publica ni escucha eventos todavía (stratum events on <Entidad>, stratum subscribe ...).");
            return 0;
        }

        foreach (var route in routes)
        {
            var consumers = route.Consumers.Count == 0 ? "(nadie lo escucha)" : string.Join(", ", route.Consumers);
            output.WriteLine($"  {route.Topic,-40} {route.Publisher ?? "¿?",-14} → {consumers}");
            if (route.Problem is { } problem)
            {
                output.WriteLine($"    ⚠ {problem}");
            }

            if (route.Outdated.Count > 0)
            {
                output.WriteLine($"    · {string.Join(", ", route.Outdated)}: copia del contrato anticuada{(route.Problem is null ? " (lo que llega es igual)" : string.Empty)}; se pone al día con stratum subscribe --sync en su carpeta");
            }
        }

        return 0;
    }

    /// <summary>
    /// "stratum events check": what each service that listens expects (its copy of the contract) against what its
    /// publisher publishes now. Exit code 1 when something breaks (for CI).
    /// </summary>
    private static int EventsCheck(string[] args, TextWriter output)
    {
        var root = ".";
        string? against = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--path")
            {
                root = Value(args, ref i, args[i]);
            }
            else if (args[i] == "--against")
            {
                against = Value(args, ref i, args[i]);
            }
            else
            {
                throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum events check [--path <sistema>] [--against <rama|etiqueta>]");
            }
        }

        root = Path.GetFullPath(root);
        if (ServiceGenerator.FindDefinition(root) is not null && Path.GetDirectoryName(root) is { } parent)
        {
            root = parent;   // inside a service: its system
        }

        var services = AspireGenerator.Discover(root);
        var impacts = ContractChanges.WithUses(ContractChanges.Check(services.Select(s => s.Definition)), root);
        string Folder(string service) => services.FirstOrDefault(s => s.Definition.Service.Name == service)?.RelativeDirectory.Replace('\\', '/') ?? ServiceName.ToKebab(service);
        var acrossBreaks = against is not null && EventsAcross(root, against, output);
        if (impacts.Count == 0)
        {
            output.WriteLine("✔ Los contratos de eventos están al día: cada servicio que escucha recibe lo que espera.");
            return acrossBreaks ? 1 : 0;
        }

        foreach (var consumer in impacts.GroupBy(i => i.Consumer))
        {
            var breaking = consumer.Any(i => i.Breaking);
            output.WriteLine(breaking ? $"✕ {consumer.Key}: se rompe lo que escucha" : $"· {consumer.Key}: compatible, con datos que aún no recoge");
            foreach (var impact in consumer)
            {
                output.WriteLine($"  {(impact.Breaking ? "✕" : "·")} {impact.Detail}");
                if (impact.Uses.Count > 0)
                {
                    output.WriteLine($"      lo usa: {string.Join(", ", impact.Uses)}");
                }
            }

            output.WriteLine(consumer.Any(i => i.Gone)
                ? $"  → stratum subscribe --sync --prune --path {Folder(consumer.Key)}   (y revisa sus handlers)"
                : $"  → stratum subscribe --sync --path {Folder(consumer.Key)}{(breaking ? "   (y revisa sus handlers)" : string.Empty)}");
        }

        var count = impacts.Where(i => i.Breaking).Select(i => i.Consumer).Distinct().Count();
        output.WriteLine();
        output.WriteLine(count == 0 ? "✔ Nada roto." : $"✕ {count} servicio(s) recibirían eventos que no esperan.");
        return count == 0 && !acrossBreaks ? 0 : 1;
    }

    /// <summary>
    /// "stratum events check --against": the events between the deployed release (in git) and this one. Prints its own
    /// section first; true when something breaks.
    /// </summary>
    private static bool EventsAcross(string root, string release, TextWriter output)
    {
        var across = ReleaseCompatibility.Events(root, release);
        output.WriteLine($"Frente a lo desplegado ({release}):");
        if (across.Count == 0)
        {
            output.WriteLine("  ✔ Los mensajes que aún están en el broker se leen bien, y los servicios de esa versión leen los nuevos.");
        }

        foreach (var impact in across)
        {
            output.WriteLine($"  {(impact.Breaking ? "✕" : "·")} {impact.Detail}");
        }

        output.WriteLine();
        return across.Any(i => i.Breaking);
    }

    private static int EventsAsyncApi(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum events asyncapi [--path <sistema>] [-o <fichero .yaml|.json>] [--title <título>]";
        var root = ".";
        string? file = null;
        string? title = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    root = Value(args, ref i, args[i]);
                    break;
                case "-o" or "--output":
                    file = Value(args, ref i, args[i]);
                    break;
                case "--title":
                    title = Value(args, ref i, args[i]);
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var services = AspireGenerator.Discover(root).Select(s => s.Definition).ToList();
        if (services.Count == 0)
        {
            throw new StratumException($"No hay servicios (stratum.json) en '{Path.GetFullPath(root)}'.");
        }

        var document = AsyncApiDocument.Build(services, title ?? $"{new DirectoryInfo(Path.GetFullPath(root)).Name} events");
        var path = Path.GetFullPath(file ?? Path.Combine(root, "asyncapi.yaml"));
        var json = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(path, json ? AsyncApiDocument.ToJson(document) : AsyncApiDocument.ToYaml(document));
        var channels = document["channels"]!.AsObject().Count;
        output.WriteLine($"AsyncAPI {AsyncApiDocument.Version}: {channels} evento(s) → {path}");
        if (channels == 0)
        {
            output.WriteLine("Todavía no hay eventos: stratum events on <Entidad> en un servicio, stratum subscribe en otro.");
        }

        return 0;
    }

    private static int ServiceCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum service remove <carpeta del servicio> [--path <sistema>] [--keep-files] [--drop-database] [--yes]";
        if (args.Length < 2 || args[0] != "remove")
        {
            throw new StratumException(usage);
        }

        string? root = null;
        bool keepFiles = false, yes = false, dropDatabase = false;
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    root = Value(args, ref i, args[i]);
                    break;
                case "--keep-files":
                    keepFiles = true;
                    break;
                case "--drop-database":
                    dropDatabase = true;
                    break;
                case "--yes":
                    yes = true;
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var serviceDirectory = Path.GetFullPath(args[1]);
        // The system: --path, or the folder that contains the service.
        root ??= Path.GetDirectoryName(serviceDirectory) ?? ".";
        var plan = ServiceRemoval.Plan(root, serviceDirectory);

        output.WriteLine($"Eliminar {plan.ServiceName} ({plan.Directory}):");
        output.WriteLine(keepFiles
            ? "  · La carpeta y sus archivos se conservan (solo sale del sistema)."
            : $"  - Se borra la carpeta con sus {plan.FileCount} archivo(s).");
        foreach (var consumer in plan.Consumers)
        {
            output.WriteLine($"  - {consumer.Service} deja de escuchar {string.Join(", ", consumer.Subscriptions.Select(s => s.Topic))}:");
            foreach (var change in consumer.Plan.Changes)
            {
                output.WriteLine($"      {(change.Kind == ChangeKind.Delete ? "-" : "~")} {change.Path}");
            }

            foreach (var warning in consumer.Plan.Warnings)
            {
                output.WriteLine($"      ⚠ {warning.Split('\n')[0]}");
            }
        }

        if (plan.AppHost is { } appHost)
        {
            output.WriteLine($"  ~ {appHost}: se regenera sin el servicio.");
        }

        if (plan.Database is { } database)
        {
            if (dropDatabase)
            {
                var location = ContainerDatabase.Locate(plan.DatabaseProvider!, database, plan.AppHost);
                output.WriteLine(location.Container is { } container
                    ? $"  - Se borra la base de datos {database} del contenedor {container.Name} ({container.RuntimeName}{(container.Running ? string.Empty : ", parado: se arranca un momento")}); el servidor y las demás bases de datos se quedan."
                    : $"  ⚠ La base de datos {database} no se podrá borrar: {location.Problem} SQL: {location.ManualSql}");
            }
            else
            {
                output.WriteLine($"  · La base de datos {database} ({plan.DatabaseProvider}) se conserva. Para borrarla también: --drop-database");
            }
        }

        foreach (var note in plan.Notes)
        {
            output.WriteLine($"  ⚠ {note}");
        }

        if (!yes)
        {
            output.WriteLine();
            output.WriteLine("No se ha tocado nada. Para eliminarlo de verdad, repite el comando con --yes.");
            return 0;
        }

        foreach (var line in ServiceRemoval.Apply(plan, deleteFolder: !keepFiles, dropDatabase: dropDatabase))
        {
            output.WriteLine(line.StartsWith('⚠') ? line : $"✔ {line}");
        }

        return 0;
    }

    private static int WorkspaceCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum workspace list | stratum workspace add <carpeta> | stratum workspace remove <carpeta>  [--path <sistema>]";
        if (args.Length == 0 || args[0] is not ("list" or "add" or "remove"))
        {
            throw new StratumException(usage);
        }

        var root = ".";
        string? target = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--path")
            {
                root = Value(args, ref i, args[i]);
            }
            else if (target is null && args[0] != "list" && !args[i].StartsWith('-'))
            {
                target = args[i];
            }
            else
            {
                throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (args[0] == "list")
        {
            var services = AspireGenerator.Discover(root);
            if (services.Count == 0)
            {
                output.WriteLine("No hay servicios de Stratum en el sistema.");
            }

            foreach (var service in services)
            {
                var full = Path.GetFullPath(Path.Combine(root, service.RelativeDirectory));
                output.WriteLine($"  {service.Name,-20} {full}{(WorkspaceFile.IsInside(root, full) ? string.Empty : "   (stratum.workspace.json)")}");
            }

            return 0;
        }

        var path = target ?? throw new StratumException($"Falta la carpeta del servicio. {usage}");
        if (args[0] == "add")
        {
            output.WriteLine(WorkspaceFile.Add(root, path)
                ? $"✔ {Path.GetFullPath(path)} forma parte del sistema (stratum.workspace.json). Regenera el AppHost con stratum aspire."
                : "Nada que añadir: ya está en el sistema (o dentro de su carpeta, donde Stratum lo encuentra solo).");
        }
        else
        {
            output.WriteLine(WorkspaceFile.Remove(root, path)
                ? $"✔ {path} ya no forma parte del sistema (sus archivos siguen donde estaban). Regenera el AppHost con stratum aspire."
                : "No estaba en stratum.workspace.json.");
        }

        return 0;
    }

    /// <summary>
    /// "stratum migration check --against": the migrations added since the deployed release, and whether that release
    /// still works on the migrated database (a rollback of the code, or both versions at once while deploying).
    /// </summary>
    private static int MigrationCheck(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum migration check --against <rama|etiqueta> [--path <sistema|servicio>]";
        var path = ".";
        string? against = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--against":
                    against = Value(args, ref i, args[i]);
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (against is null)
        {
            throw new StratumException($"Falta --against: la rama o la etiqueta de lo desplegado (origin/main, v1.4.0). {usage}");
        }

        var reports = ReleaseCompatibility.Migrations(path, against);
        if (reports.Count == 0)
        {
            output.WriteLine($"✔ Ninguna migración nueva desde {against}: la versión desplegada funciona con esta base de datos.");
            return 0;
        }

        foreach (var report in reports)
        {
            output.WriteLine(report.Breaks
                ? $"✕ {report.Service}: la versión de {against} no funcionaría con su base de datos migrada"
                : $"✔ {report.Service}: la versión de {against} sigue funcionando con su base de datos migrada");
            foreach (var (migration, risks) in report.Migrations)
            {
                output.WriteLine($"  {MigrationReviewer.ShortName(migration)}{(risks.Count == 0 ? ": solo añade" : string.Empty)}");
                foreach (var risk in risks)
                {
                    output.WriteLine($"    {(risk.Level == FindingLevel.Danger ? "✕" : "!")} {risk.Message}");
                }
            }
        }

        var broken = reports.Count(r => r.Breaks);
        output.WriteLine();
        if (broken > 0)
        {
            output.WriteLine("  Para poder volver atrás, en dos versiones: primero añade (la columna nueva, copiando los datos; la vieja se");
            output.WriteLine("  queda), y cuando ya no haya vuelta a la anterior, quita lo viejo en una migración de la versión siguiente.");
            output.WriteLine($"✕ {broken} servicio(s): volver a {against} sin deshacer sus migraciones (stratum migration undo) no funcionaría.");
            return 1;
        }

        output.WriteLine($"✔ Se puede volver a {against} sin deshacer las migraciones.");
        return 0;
    }

    private static int Migration(string[] args, TextWriter output)
    {
        if (args.Length > 0 && args[0] == "undo")
        {
            return MigrationUndoCommand(args[1..], output);
        }

        if (args.Length > 0 && args[0] == "check")
        {
            return MigrationCheck(args[1..], output);
        }

        if (args.Length == 0 || args[0] != "review")
        {
            throw new StratumException("Uso: stratum migration review [--path <carpeta>] [--dry-run] | check --against <rama|etiqueta> [--path] | undo [--revert] [--offline] [--path <servicio>]");
        }

        var path = ".";
        var dryRun = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'.");
            }
        }

        var review = MigrationReviewer.ReviewLatest(path, apply: !dryRun);
        output.WriteLine($"Migración {review.Name} ({review.Path})");
        if (review.Findings.Count == 0)
        {
            output.WriteLine("  ✔ No borra datos ni cambia columnas existentes.");
        }

        foreach (var finding in review.Findings)
        {
            var symbol = finding.Level switch
            {
                FindingLevel.Danger => "✖ BORRA DATOS:",
                FindingLevel.Warning => "⚠",
                _ => "✔",
            };
            output.WriteLine($"  {symbol} {finding.Message}");
        }

        if (review.Changed)
        {
            output.WriteLine(dryRun
                ? "  (--dry-run: la migración no se ha modificado)"
                : "  La migración se ha corregido; los renombrados ya no están pendientes en stratum.json.");
        }

        if (review.DeletesData)
        {
            output.WriteLine();
            output.WriteLine("Si no quieres perder esos datos, deshaz la migración (stratum migration undo) antes de aplicarla.");
        }

        return 0;
    }

    /// <summary>
    /// "stratum migration undo": the newest migration out, asking the system's database inside its container whether
    /// it's applied ("dotnet ef migrations remove" asks localhost:5432, not the database Aspire runs). Applied: with
    /// --revert its SQL undoes it there first.
    /// </summary>
    private static int MigrationUndoCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum migration undo [--revert] [--offline] [--path <servicio>] [--system <carpeta del sistema>]";
        var path = ".";
        string? system = null;
        var revert = false;
        var offline = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--system":
                    system = Value(args, ref i, args[i]);
                    break;
                case "--revert":
                    revert = true;
                    break;
                case "--offline":
                    offline = true;
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (revert && offline)
        {
            throw new StratumException("--revert necesita la base de datos y --offline no la consulta: usa uno de los dos.");
        }

        path = Path.GetFullPath(path);
        var definition = ServicePlanner.Load(path);
        var (latest, previous) = MigrationUndo.Latest(path, definition) ?? throw new StratumException("El servicio no tiene migraciones.");
        var root = Path.GetFullPath(system ?? Path.GetDirectoryName(path) ?? path);
        var appHost = Directory.Exists(root) ? Directory.EnumerateDirectories(root, "*.AppHost").Select(Path.GetFileName).FirstOrDefault() : null;
        if (!offline)
        {
            var state = MigrationUndo.Check(root, appHost, path);
            if (state.Applied is null && state.Container is not null)
            {
                throw new StratumException($"No se pudo comprobar si {latest} está aplicada: {state.Note} Si sabes que no lo está: stratum migration undo --offline");
            }

            if (state.Applied is null)
            {
                output.WriteLine($"  · No hay base de datos del sistema ({state.Note}): se deshace sin consultarla. Si la aplicaste en otra, usa dotnet ef migrations remove.");
            }
            else if (state.Applied == true)
            {
                if (!revert)
                {
                    output.WriteLine($"{latest} ya está aplicada en {state.Database} ({state.Container?.Name}).");
                    output.WriteLine($"Para deshacerla hay que revertirla allí: se ejecuta su SQL de vuelta (Down), que quita lo que creó " +
                                     $"{(previous is null ? "(todas las tablas del servicio, con sus datos)" : "(tablas, columnas e índices, con sus datos)")}.");
                    output.WriteLine("Con el sistema parado: stratum migration undo --revert");
                    return 1;
                }

                var file = Path.Combine(Path.GetTempPath(), $"stratum-revert-{Guid.NewGuid():N}.sql");
                try
                {
                    var project = MigrationReviewer.MigrationsProject(definition);
                    List<string> script = ["ef", "migrations", "script", latest, previous ?? "0", "--output", file, "--project", project];
                    if (definition.Architecture == Architectures.CleanDdd)
                    {
                        script.AddRange(["--startup-project", $"src/{definition.Service.Name}.Api"]);
                    }

                    output.WriteLine($"  · dotnet {string.Join(' ', script.Take(5))} … (el SQL para revertirla)");
                    var (code, text) = RunDotnet(path, script);
                    if (code != 0 || !File.Exists(file))
                    {
                        throw new StratumException($"No se pudo generar el SQL para revertirla:\n{string.Join('\n', text.Split('\n').TakeLast(15))}");
                    }

                    var (ok, message) = MigrationUndo.RevertInDatabase(state, file);
                    if (!ok)
                    {
                        throw new StratumException(message);
                    }

                    output.WriteLine($"  ✔ {message}");
                }
                finally
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
            }
            else if (state.Note is { } note)
            {
                output.WriteLine($"  · {note}");
            }
        }

        MigrationUndo.RemoveFiles(path, definition);
        output.WriteLine($"✔ {latest} deshecha{(previous is null ? " (era la primera: el servicio se queda sin migraciones)" : $" (el modelo vuelve a {previous})")}.");
        return 0;
    }

    private static (int ExitCode, string Output) RunDotnet(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var info = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        ChildProcesses.Own(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    private static void ListEntities(TextWriter output, ServiceDefinition definition)
    {
        if (definition.Entities.Count == 0)
        {
            output.WriteLine("El servicio no tiene entidades. Añade una con: stratum add entity <Nombre> --props \"...\"");
            return;
        }

        foreach (var entity in definition.Entities)
        {
            var props = PropertyTypes.Spec(entity.Properties);
            output.WriteLine($"{entity.Name} ({entity.Plural}){(entity.IsEditable ? string.Empty : "  [anterior a 0.10: stratum entity convert " + entity.Name + "]")}");
            output.WriteLine($"  --props \"{props}\"");
            foreach (var operation in entity.Operations ?? [])
            {
                var published = IntegrationEvents.Of(definition, entity).FirstOrDefault(e => e.Operation == operation);
                output.WriteLine($"  operación {operation.Name}({PropertyTypes.Spec(operation.Parameters)}) → {operation.Event}" +
                                 (published is not null ? $"  · publicada en {published.Topic}" : operation.Publishes ? "  · marcada para publicar, pero sin mensajería" : string.Empty));
            }

            foreach (var (dependent, property) in ModelRules.Dependents(definition, entity.Name))
            {
                output.WriteLine($"  la usa {dependent.Name}.{property.Name}");
            }
        }

        foreach (var rename in definition.PendingRenames ?? [])
        {
            output.WriteLine($"  renombrado pendiente de migración: {rename.Entity}.{rename.From} → {rename.To}");
        }
    }

    /// <summary>
    /// "stratum spec": the documentation of a service (docs/especificacion.g.md, contexto.md, historias/) or, in the
    /// system folder, of every service plus docs/sistema.g.md. From then on every change keeps it up to date.
    /// </summary>
    /// <summary>One model command of a story and what it does to the model now: nothing (already there), a plan, or an error.</summary>
    /// <param name="Applied">True when the model already has it.</param>
    public sealed record StoryPlanStep(string Command, bool Applied, bool Failed, string Output);

    /// <summary>
    /// "stratum story": spec-driven development (0.85). Each story (docs/historias of a service) goes through four steps:
    /// its rules and scenarios (yours), the model it needs (its "## Modelo" commands → the plan), the tasks (the files of
    /// yours it names, the "## Tareas") and the check (each scenario with its test).
    /// </summary>
    private static int Story(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum story list | show <ID> | new \"<título>\" [--as <rol>] [--want <qué>] [--so <beneficio>] | plan <ID> [--apply] | check [<ID>] [--run] | status <ID> <estado>  [--path <servicio o sistema>]";
        if (args.Length == 0)
        {
            throw new StratumException(usage);
        }

        var path = ".";
        string? role = null, want = null, benefit = null;
        var apply = false;
        var run = false;
        var positional = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--as":
                    role = Value(args, ref i, args[i]);
                    break;
                case "--want":
                    want = Value(args, ref i, args[i]);
                    break;
                case "--so":
                    benefit = Value(args, ref i, args[i]);
                    break;
                case "--apply":
                    apply = true;
                    break;
                case "--run":
                    run = true;
                    break;
                case var flag when flag.StartsWith("--", StringComparison.Ordinal):
                    throw new StratumException($"Argumento inesperado '{flag}'. {usage}");
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        switch (args[0])
        {
            case "list":
            {
                var stories = UserStories.List(path);
                if (stories.Count == 0)
                {
                    output.WriteLine("Ninguna historia todavía. Crea una con stratum story new \"<título>\" --path <servicio> (o stratum spec, que escribe una por entidad, operación y suscripción).");
                    return 0;
                }

                foreach (var group in stories.GroupBy(s => s.Status).OrderBy(g => g.Key))
                {
                    output.WriteLine($"{UserStories.Name(group.Key).ToUpperInvariant()} ({group.Count()})");
                    foreach (var story in group)
                    {
                        var holes = story.Holes.Count > 0 ? $" · {story.Holes.Count} hueco(s)" : string.Empty;
                        var suggested = story.Suggested != story.Status ? $" · Stratum sugiere: {UserStories.Name(story.Suggested)}" : string.Empty;
                        output.WriteLine($"  {story.Id,-8} {story.Title}  [{story.Service} · tareas {story.TasksDone}/{story.Tasks.Count} · escenarios {story.ScenariosCovered}/{story.Scenarios.Count}{holes}{suggested}]");
                    }
                }

                return 0;
            }

            case "show":
                PrintStory(output, UserStories.Find(path, One(positional, "show <ID>")));
                return 0;

            case "new":
            {
                var title = One(positional, "new \"<título>\"");
                var full = Path.GetFullPath(path);
                if (ServiceGenerator.FindDefinition(full) is null)
                {
                    throw new StratumException("Una historia es de un servicio: indica cuál con --path <servicio>.");
                }

                var file = UserStories.Create(full, ServicePlanner.Load(full), title, role, want, benefit);
                output.WriteLine($"✔ {file}");
                output.WriteLine("  Complétala (reglas, escenarios, el modelo que necesita) y mira lo que queda con: stratum story show " + string.Join('-', Path.GetFileName(file).Split('-').Take(2)));
                return 0;
            }

            case "plan":
            {
                var story = UserStories.Find(path, One(positional, "plan <ID>"));
                var steps = PlanStory(story, apply);
                PrintPlanSteps(output, story, steps, apply);
                return steps.Any(s => s.Failed) ? 1 : 0;
            }

            case "check":
            {
                var stories = positional.Count == 0 ? UserStories.List(path) : [UserStories.Find(path, positional[0])];
                var failed = 0;
                foreach (var story in stories)
                {
                    if (!run)
                    {
                        PrintCoverage(output, story);
                        continue;
                    }

                    var check = UserStories.Check(story);
                    output.WriteLine($"{story.Id} · {story.Title}");
                    foreach (var result in check.Results)
                    {
                        output.WriteLine($"  {(result.Passed switch { true => "✔", false => "✕", null => "○" })} {result.Title}{(result.Detail is null ? string.Empty : $"  ({result.Detail})")}");
                    }

                    if (check.Verified)
                    {
                        if (story.Status != StoryStatus.Verified)
                        {
                            UserStories.SetStatus(story, StoryStatus.Verified);
                        }

                        output.WriteLine("  ✔ Verificada: cada escenario comprobado y en verde.");
                    }
                    else
                    {
                        failed++;
                        if (story.Status == StoryStatus.Verified)
                        {
                            UserStories.SetStatus(story, StoryStatus.Implemented);
                            output.WriteLine("  ✕ Estaba verificada y ya no: vuelve a implementada.");
                        }
                        else if (check.Results.Any(r => r.Passed is false) && check.Output.Length > 0)
                        {
                            output.WriteLine("  Salida de dotnet test (lo último):");
                            foreach (var line in check.Output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Distinct().TakeLast(8))
                            {
                                output.WriteLine("    " + line.TrimEnd());
                            }
                        }
                    }

                    output.WriteLine();
                }

                return run && failed > 0 ? 1 : 0;
            }

            case "status":
            {
                if (positional.Count != 2 || UserStories.ParseStatus(positional[1]) is not { } status)
                {
                    throw new StratumException("Uso: stratum story status <ID> borrador|planificada|en-curso|implementada|verificada");
                }

                var story = UserStories.Find(path, positional[0]);
                if (status == StoryStatus.Verified)
                {
                    throw new StratumException($"Una historia se verifica ejecutando sus escenarios: stratum story check {story.Id} --run (la marca verificada si todos pasan).");
                }

                UserStories.SetStatus(story, status);
                output.WriteLine($"✔ {story.Id}: {UserStories.Name(status)}");
                return 0;
            }

            default:
                throw new StratumException(usage);
        }

        static string One(List<string> positional, string what) =>
            positional.Count == 1 ? positional[0] : throw new StratumException($"Uso: stratum story {what}");
    }

    /// <summary>
    /// The plan of a story: each command of its "## Modelo", run on its service with --dry-run (or for real with
    /// <paramref name="apply"/>, only the ones the model doesn't have yet). The same commands as typing them.
    /// </summary>
    public static IReadOnlyList<StoryPlanStep> PlanStory(UserStory story, bool apply)
    {
        ArgumentNullException.ThrowIfNull(story);
        var steps = new List<StoryPlanStep>();
        foreach (var command in story.ModelCommands)
        {
            var words = SplitCommand(command).Skip(1).ToList();   // without "stratum"
            if (!words.Contains("--path"))
            {
                words.AddRange(["--path", story.ServiceDirectory]);
            }

            var preview = Attempt([.. words, "--dry-run"]);
            var applied = preview.Ok && preview.Text.Contains("Nada que cambiar", StringComparison.Ordinal)
                          || !preview.Ok && (preview.Text.Contains("ya existe", StringComparison.OrdinalIgnoreCase) || preview.Text.Contains("ya tiene", StringComparison.OrdinalIgnoreCase));
            if (apply && preview.Ok && !applied)
            {
                var done = Attempt([.. words]);
                steps.Add(new StoryPlanStep(command, done.Ok, !done.Ok, done.Text));
            }
            else
            {
                steps.Add(new StoryPlanStep(command, applied, !preview.Ok && !applied, preview.Text));
            }
        }

        return steps;

        static (bool Ok, string Text) Attempt(string[] words)
        {
            var text = new StringWriter();
            try
            {
                return (Run(words, text) == 0, text.ToString().Trim());
            }
            catch (StratumException ex)
            {
                return (false, (text + ex.Message).Trim());
            }
        }
    }

    /// <summary>
    /// "stratum change": spec-driven changes of the system (0.86, like OpenSpec). A change (docs/cambios/ID-slug) has its
    /// proposal, its requirements with scenarios, its design (the model commands per service) and its tasks; it can touch
    /// several services or create one. Verified, it's archived and its requirements go to the living spec (docs/specs).
    /// </summary>
    private static int Change(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum change list [--all] | show <ID> | new \"<título>\" [--services a,b] [--why <por qué>] | plan <ID> [--apply] | build <ID> [--test] [--fix] | undo <ID> [--apply] [--force] | analyze [<ID>] | check [<ID>] [--run] | task <ID> \"<tarea>\" [--undo] | status <ID> <estado> | archive <ID> [--force] | prompt <ID> | propose <ID> --from <propuesta.json> [--apply] | test <ID> \"<escenario>\" [--from <test.json>] [--apply]  [--path <sistema>]";
        if (args.Length == 0)
        {
            throw new StratumException(usage);
        }

        var path = ".";
        string? services = null, why = null, from = null;
        bool apply = false, run = false, all = false, force = false, undo = false, fix = false;
        var positional = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--services" or "--service":
                    services = Value(args, ref i, args[i]);
                    break;
                case "--why":
                    why = Value(args, ref i, args[i]);
                    break;
                case "--from":
                    from = Value(args, ref i, args[i]);
                    break;
                case "--apply":
                    apply = true;
                    break;
                case "--run":
                    run = true;
                    break;
                case "--test" when args[0] == "build":
                    run = true;
                    break;
                case "--fix" when args[0] == "build":
                    fix = true;
                    break;
                case "--all":
                    all = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--undo":
                    undo = true;
                    break;
                case var flag when flag.StartsWith("--", StringComparison.Ordinal):
                    throw new StratumException($"Argumento inesperado '{flag}'. {usage}");
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        var root = Path.GetFullPath(path);
        switch (args[0])
        {
            case "list":
            {
                var changes = SpecChanges.List(root, all);
                if (changes.Count == 0)
                {
                    output.WriteLine("Ningún cambio todavía. Crea uno con stratum change new \"<título>\" [--services bookings,payments] (vale con el sistema vacío: el diseño puede crear el primer servicio).");
                    return 0;
                }

                foreach (var group in changes.GroupBy(c => c.Archived ? "ARCHIVADOS" : SpecChanges.Name(c.Status).ToUpperInvariant()))
                {
                    output.WriteLine($"{group.Key} ({group.Count()})");
                    foreach (var change in group)
                    {
                        var holes = change.Holes.Count > 0 ? $" · {change.Holes.Count} hueco(s)" : string.Empty;
                        var suggested = !change.Archived && change.Suggested != change.Status ? $" · Stratum sugiere: {SpecChanges.Name(change.Suggested)}" : string.Empty;
                        output.WriteLine($"  {change.Id,-7} {change.Title}  [{string.Join(", ", change.Services)} · requisitos {change.Requirements.Count} · tareas {change.TasksDone}/{change.Tasks.Count} · escenarios con test {change.ScenariosWithTest}/{change.ScenarioCount}{holes}{suggested}]");
                    }
                }

                return 0;
            }

            case "show":
                PrintChange(output, SpecChanges.Find(root, One(positional, "show <ID>")));
                return 0;

            case "new":
            {
                var title = One(positional, "new \"<título>\"");
                var list = services?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
                var folder = SpecChanges.Create(root, title, list, why);
                output.WriteLine($"✔ {folder}/ (propuesta.md, requisitos.md, diseno.md, tareas.md)");
                output.WriteLine($"  Complétalo y mira lo que falta con: stratum change analyze {Path.GetFileName(folder)[..6]}");
                return 0;
            }

            case "plan":
            {
                var change = SpecChanges.Find(root, One(positional, "plan <ID>"));
                var effects = new PlanEffects([], []);
                var steps = apply ? PlanChange(change, apply, out var added) : PlanChange(change, out added, out effects);
                PrintChangePlan(output, change, steps, apply, added);
                PrintBrokenCalls(output, effects.Broken);
                PrintBrokenRules(output, effects.Rules);
                if (apply && !steps.Any(s => s.Failed))
                {
                    output.WriteLine($"  Comprueba que todo compila, también quien escucha sus eventos: stratum change build {change.Id}");
                }

                return steps.Any(s => s.Failed) ? 1 : 0;
            }

            case "build":
                return BuildChange(SpecChanges.Find(root, One(positional, "build <ID> [--test] [--fix]")), run, fix, output);

            case "undo":
                return UndoChange(SpecChanges.Find(root, One(positional, "undo <ID>")), apply, force, output);

            case "propose":
            {
                var change = SpecChanges.Find(root, One(positional, "propose <ID> --from <propuesta.json>"));
                if (from is null)
                {
                    throw new StratumException("Falta --from <propuesta.json>: {\"steps\": [{\"service\": \"payments\", \"command\": \"stratum …\", \"why\": \"R1 · …\"}], \"decisions\": \"…\"}");
                }

                var (steps, decisions) = ReadProposal(File.ReadAllText(Path.GetFullPath(from)));
                var result = ProposeDesign(change, steps, decisions, apply);
                output.WriteLine(result.Text);
                return result.Failed > 0 ? 1 : 0;
            }

            case "test":
            {
                if (positional.Count != 2)
                {
                    throw new StratumException("Uso: stratum change test <ID> \"<escenario>\" [--from <test.json>] [--apply]");
                }

                var change = SpecChanges.Find(root, positional[0]);
                var (requirement, scenario) = change.Requirements.SelectMany(r => r.Scenarios.Select(s => (r, s)))
                    .FirstOrDefault(x => string.Equals(x.s.Title, positional[1].Trim(), StringComparison.OrdinalIgnoreCase));
                if (scenario is null)
                {
                    throw new StratumException($"{change.Id} no tiene el escenario «{positional[1]}». Tiene: {string.Join(", ", change.Requirements.SelectMany(r => r.Scenarios).Select(s => $"«{s.Title}»"))}.");
                }

                var service = requirement.Service is { } name ? SpecChanges.ResolveService(SpecChanges.Services(change.Root), name) : null;
                if (service is null)
                {
                    throw new StratumException($"{requirement.Key} no dice de qué servicio es (**Servicio:**), o ese servicio no existe todavía.");
                }

                var directory = Path.Combine(change.Root, service.RelativeDirectory);
                var spec = from is null ? ScenarioTestWriter.Suggest(directory, service.Definition, scenario) : ReadForm<ScenarioTestSpec>(from);
                return Written(directory, ScenarioTestWriter.Write(directory, service.Definition, change, scenario, spec), apply, force, output);
            }

            case "analyze":
            {
                var changes = positional.Count == 0 ? SpecChanges.List(root) : [SpecChanges.Find(root, positional[0])];
                var warnings = 0;
                foreach (var change in changes)
                {
                    var findings = SpecChanges.Analyze(change);
                    warnings += findings.Count(f => f.Warning);
                    output.WriteLine($"{change.Id} · {change.Title}: {(findings.Count == 0 ? "✔ coherente" : $"{findings.Count(f => f.Warning)} aviso(s), {findings.Count(f => !f.Warning)} nota(s)")}");
                    foreach (var finding in findings)
                    {
                        output.WriteLine($"  {(finding.Warning ? "⚠" : "·")} {finding.Text}");
                    }
                }

                return warnings > 0 ? 1 : 0;
            }

            case "check":
            {
                var changes = positional.Count == 0 ? SpecChanges.List(root) : [SpecChanges.Find(root, positional[0])];
                var failed = 0;
                foreach (var change in changes)
                {
                    output.WriteLine($"{change.Id} · {change.Title}");
                    if (!run)
                    {
                        foreach (var requirement in change.Requirements)
                        {
                            foreach (var scenario in requirement.Scenarios)
                            {
                                output.WriteLine(scenario.Test is { } test
                                    ? $"  ✔ {requirement.Key} · {scenario.Title}  (test {test.Class}.{test.Method})"
                                    : $"  ○ {requirement.Key} · {scenario.Title}  (sin test: [Trait(\"Escenario\", \"{change.Id} · {scenario.Title}\")])");
                            }
                        }

                        output.WriteLine($"  Ejecútalos: stratum change check {change.Id} --run");
                        continue;
                    }

                    var results = SpecChanges.Check(change, out var log);
                    foreach (var (requirement, result) in results)
                    {
                        output.WriteLine($"  {(result.Passed switch { true => "✔", false => "✕", null => "○" })} {requirement.Key} · {result.Title}{(result.Detail is null ? string.Empty : $"  ({result.Detail})")}");
                    }

                    if (SpecChanges.Verifies(change, results))
                    {
                        SpecChanges.SetStatus(change, ChangeStatus.Verified);
                        output.WriteLine($"  ✔ Verificado. Archívalo cuando quieras: stratum change archive {change.Id}");
                    }
                    else
                    {
                        failed++;
                        if (change.Status == ChangeStatus.Verified)
                        {
                            SpecChanges.SetStatus(change, ChangeStatus.Implemented);
                            output.WriteLine("  ✕ Estaba verificado y ya no: vuelve a implementado.");
                        }
                        else if (change.TasksDone < change.Tasks.Count || change.Holes.Count > 0)
                        {
                            output.WriteLine($"  Quedan {change.Tasks.Count - change.TasksDone} tarea(s) y {change.Holes.Count} hueco(s).");
                        }

                        if (results.Any(r => r.Result.Passed is false) && log.Length > 0)
                        {
                            output.WriteLine("  Salida de dotnet test (lo último):");
                            foreach (var line in log.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Distinct().TakeLast(8))
                            {
                                output.WriteLine("    " + line);
                            }
                        }
                    }

                    output.WriteLine();
                }

                return run && failed > 0 ? 1 : 0;
            }

            case "task":
            {
                if (positional.Count != 2)
                {
                    throw new StratumException("Uso: stratum change task <ID> \"<texto de la tarea>\" [--undo]");
                }

                var change = SpecChanges.Find(root, positional[0]);
                if (!SpecChanges.SetTask(change, positional[1], !undo))
                {
                    throw new StratumException($"No hay ninguna tarea «{positional[1]}» en tareas.md de {change.Id}.");
                }

                output.WriteLine($"✔ {(undo ? "Pendiente" : "Hecha")}: {positional[1]}");
                return 0;
            }

            case "status":
            {
                if (positional.Count != 2 || SpecChanges.ParseStatus(positional[1]) is not { } status)
                {
                    throw new StratumException("Uso: stratum change status <ID> borrador|planificado|en-curso|implementado");
                }

                var change = SpecChanges.Find(root, positional[0]);
                if (status == ChangeStatus.Verified)
                {
                    throw new StratumException($"Un cambio se verifica ejecutando sus escenarios: stratum change check {change.Id} --run.");
                }

                SpecChanges.SetStatus(change, status);
                output.WriteLine($"✔ {change.Id}: {SpecChanges.Name(status)}");
                return 0;
            }

            case "archive":
            {
                var change = SpecChanges.Find(root, One(positional, "archive <ID>"));
                if (change.Status != ChangeStatus.Verified && !force)
                {
                    throw new StratumException($"{change.Id} no está verificado. Le falta: {string.Join("; ", SpecChanges.Missing(change))}. (--force para archivarlo igualmente.)");
                }

                var (specs, folder) = SpecChanges.Archive(change, DateOnly.FromDateTime(DateTime.Now));
                output.WriteLine($"✔ {change.Id} archivado en {folder}/");
                foreach (var spec in specs)
                {
                    output.WriteLine($"  spec viva: {spec}");
                }

                return 0;
            }

            case "prompt":
                output.WriteLine(SpecChanges.Prompt(SpecChanges.Find(root, One(positional, "prompt <ID>"))));
                return 0;

            default:
                throw new StratumException(usage);
        }

        static string One(List<string> positional, string what) =>
            positional.Count == 1 ? positional[0] : throw new StratumException($"Uso: stratum change {what}");
    }

    /// <summary>
    /// One model command of a change, with the service it's for (null: the system): <paramref name="Applied"/> (in the
    /// model, before or now), <paramref name="Changed"/> (it changes the model: it was or would be applied now),
    /// <paramref name="Failed"/>.
    /// </summary>
    public sealed record ChangePlanStep(string? Service, string Command, bool Applied, bool Failed, string Output, bool Changed = false);

    /// <summary>
    /// The plan of a change: each command of its design run on its service (or on the system) with --dry-run, or for real
    /// with <paramref name="apply"/>. Applying it adds to its tasks the files of yours it created (<paramref name="added"/>).
    /// </summary>
    public static IReadOnlyList<ChangePlanStep> PlanChange(SpecChange change, bool apply, out int added)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (apply)
        {
            // Already applied: running it again would only undo and redo the steps in between.
            var known = PlanChange(change, out _, out var effects);
            if (known.Count > 0 && known.All(s => s.Applied && !s.Changed))
            {
                added = 0;
                if (change.Status == ChangeStatus.Draft && change.Holes.Count == 0)
                {
                    SpecChanges.SetStatus(change, ChangeStatus.Planned);
                }

                return known;
            }

            // A decision about the architecture isn't undone by accident: the design changes, or the rule does.
            if (effects.Rules.Where(v => !v.Rule.Warning).ToList() is { Count: > 0 } broken)
            {
                throw new StratumException($"El cambio rompe una regla de arquitectura, así que no se aplica:\n{string.Join('\n', broken.GroupBy(v => v.Rule.Id).Select(g => $"  {g.Key} · {ArchitectureRules.Describe(g.First().Rule).Es}\n{string.Join('\n', g.Select(v => $"    ✕ {RulesCommand.Say(v)}"))}{(g.First().Rule.Because is { } why ? $"\n      por qué: {why}" : string.Empty)}"))}\nCambia el diseño o, si la decisión ha cambiado, la regla: stratum rules allow {broken[0].Rule.Id} <servicio> --because \"…\"");
            }

            if (Directory.EnumerateDirectories(change.Root, "*.AppHost").Any())
            {
                AspireGenerator.EnsureGlobalJson(change.Root);   // systems from before 0.98.1
            }

            // How the system was, to be able to undo it (stratum change undo): also when a step fails halfway.
            var before = ChangeUndo.Read(change.Root);
            try
            {
                return ExecuteChange(change, out added);
            }
            finally
            {
                ChangeUndo.Keep(change, before);
            }
        }

        return PlanChange(change, out added, out _);
    }

    /// <summary>What a change does beyond its steps: your files that stop compiling, and the rules it breaks that weren't broken before.</summary>
    public sealed record PlanEffects(IReadOnlyList<BrokenCalls> Broken, IReadOnlyList<RuleViolation> Rules);

    /// <summary>The plan of a change, and its <paramref name="effects"/>. Writes nothing.</summary>
    public static IReadOnlyList<ChangePlanStep> PlanChange(SpecChange change, out int added, out PlanEffects effects)
    {
        ArgumentNullException.ThrowIfNull(change);
        IReadOnlyList<BrokenCalls> calls = [];
        IReadOnlyList<RuleViolation> violations = [];

        // The plan: the same commands, in order, on a copy of the system (without bin, obj, .git…), so a command that
        // needs an earlier one (a lifecycle after its state property, a service created in between) shows what will
        // really happen. The copy is thrown away.
        var tasks = 0;
        var result = OnCopy(change, (copy, simulated) =>
        {
            var start = Models(copy);
            var steps = ExecuteChange(simulated, out tasks);
            // Steps that change a model and others that put it back (the states of an entity, step by step): if a service
            // ends as it is now, none of its steps is pending.
            var end = Models(copy);
            calls = CallFixer.Broken(change.Root, copy);
            if (ArchitectureRules.Load(change.Root) is { Count: > 0 } rules)
            {
                var already = ArchitectureRules.Check(change.Root, rules).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
                violations = [.. ArchitectureRules.Check(copy, rules).Where(v => !already.Contains(v.Key))];
            }

            if (!steps.Any(s => s.Failed))
            {
                steps = [.. steps.Select(s => s.Changed && s.Service is { } name
                    && SpecChanges.ResolveService(SpecChanges.Services(copy), name)?.RelativeDirectory is { } folder
                    && start.TryGetValue(folder, out var before) && end.TryGetValue(folder, out var now) && before == now
                        ? s with { Changed = false, Applied = true }
                        : s)];
            }

            // Paths of the copy, absolute or relative (../stratum-plan-…), read as the system's.
            var name = Path.GetFileName(copy);
            var system = Path.GetFileName(Path.GetFullPath(change.Root).TrimEnd(Path.DirectorySeparatorChar));
            return steps.Select(s => s with { Output = s.Output.Replace(copy, change.Root, StringComparison.Ordinal).Replace(name, system, StringComparison.Ordinal) }).ToList();
        });
        added = tasks;
        effects = new PlanEffects(calls, violations);
        return result;
    }

    private static Dictionary<string, string> Models(string root) => SpecChanges.Services(root).ToDictionary(
        s => s.RelativeDirectory, s => File.ReadAllText(Path.Combine(root, s.RelativeDirectory, ServiceGenerator.DefinitionFileName)), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The services as the change's design leaves them: its commands run in order on a copy of the system, and each
    /// service's stratum.json read there (folder relative to the system → its text). For the Studio's change mode.
    /// </summary>
    public static IReadOnlyDictionary<string, string> SimulateChange(SpecChange change, out IReadOnlyList<ChangePlanStep> steps)
    {
        ArgumentNullException.ThrowIfNull(change);
        IReadOnlyList<ChangePlanStep> ran = [];
        var definitions = OnCopy(change, (copy, simulated) =>
        {
            ran = ExecuteChange(simulated, out _);
            return SpecChanges.Services(copy).ToDictionary(
                s => s.RelativeDirectory.Replace('\\', '/'),
                s => File.ReadAllText(Path.Combine(copy, s.RelativeDirectory, ServiceGenerator.DefinitionFileName)),
                StringComparer.OrdinalIgnoreCase);
        });
        steps = ran;
        return definitions;
    }

    /// <summary>What a design proposal gives: its text (each step in words, ✓ or ✕), and how many steps fail.</summary>
    public sealed record ProposalResult(string Text, int Failed, bool Added);

    /// <summary>A proposal as JSON: {"steps": [{"service", "command", "why"}], "decisions"}.</summary>
    public static (IReadOnlyList<ProposedStep> Steps, string? Decisions) ReadProposal(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json) ?? throw new StratumException("La propuesta está vacía.");
        return (Proposal(node["steps"]), node["decisions"]?.GetValue<string>());
    }

    /// <summary>The steps of a proposal from JSON: an array of {"service", "command", "why"} (service null or "sistema": the system).</summary>
    public static IReadOnlyList<ProposedStep> Proposal(System.Text.Json.Nodes.JsonNode? steps)
    {
        var list = new List<ProposedStep>();
        foreach (var step in steps?.AsArray() ?? [])
        {
            var command = step?["command"]?.GetValue<string>()?.Trim() ?? string.Empty;
            var service = step?["service"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(service) || string.Equals(service, SpecChanges.SystemGroup, StringComparison.OrdinalIgnoreCase))
            {
                service = null;
            }

            list.Add(new ProposedStep(service, command, step?["why"]?.GetValue<string>()?.Trim()));
        }

        return list;
    }

    /// <summary>
    /// A design proposal for a change (from the assistant, Claude Code or a file): its steps go after the design there is,
    /// on a copy of the system with the whole design, so each one says in words what it does and whether it works. With
    /// <paramref name="add"/> and no step failing, they go to diseno.md (and the decisions to ## Decisiones). The system
    /// isn't touched either way: it changes with the change's plan («Aplicar al modelo»).
    /// </summary>
    public static ProposalResult ProposeDesign(SpecChange change, IReadOnlyList<ProposedStep> steps, string? decisions, bool add)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(steps);
        if (change.Archived)
        {
            throw new StratumException($"{change.Id} está archivado: su diseño ya no cambia.");
        }

        if (steps.Count == 0)
        {
            throw new StratumException("La propuesta no tiene pasos.");
        }

        // A step the design already has (same service, same command) isn't added twice.
        var already = steps.Where(p => change.Model.Any(g => string.Equals(g.Service, p.Service, StringComparison.OrdinalIgnoreCase)
                                                             && g.Commands.Any(c => string.Equals(c.Trim(), p.Command.Trim(), StringComparison.Ordinal))))
            .ToList();
        var repeated = already.Count;
        steps = [.. steps.Except(already)];
        if (steps.Count == 0)
        {
            return new ProposalResult($"= Los {repeated} paso(s) de la propuesta ya están en el diseño de {change.Id}: nada que añadir.", 0, false);
        }

        var problems = new Dictionary<int, string>();
        for (var i = 0; i < steps.Count; i++)
        {
            var words = SplitCommand(steps[i].Command).ToList();
            if (words.Count < 2 || words[0] != "stratum")
            {
                problems[i] = "no es un comando de stratum";
            }
            else if (words[1] is "change" or "story" or "aspire" or "deploy" or "github" or "studio" or "mcp")
            {
                problems[i] = $"«stratum {words[1]}» no va en el diseño de un cambio";
            }
            else if (steps[i].Service is null && words[1] != "new")
            {
                problems[i] = "falta el servicio: solo stratum new va en ### sistema";
            }
            else if (steps[i].Service is not null && words[1] == "new")
            {
                problems[i] = "stratum new va sin servicio (### sistema)";
            }
        }

        // Each step's result, on a copy: the design there is, then the proposal (always at the end of ## Modelo).
        var existing = change.Model.Sum(g => g.Commands.Count);
        var valid = steps.Where((_, i) => !problems.ContainsKey(i)).ToList();
        var ran = valid.Count == 0 ? [] : OnCopy(change, (copy, simulated) =>
        {
            AddProposal(simulated, valid);
            var reread = SpecChanges.Find(copy, change.Id) with { Status = ChangeStatus.Planned };
            var name = Path.GetFileName(copy);
            var system = Path.GetFileName(Path.GetFullPath(change.Root).TrimEnd(Path.DirectorySeparatorChar));
            return ExecuteChange(reread, out _)
                .Where(s => !s.Command.StartsWith("stratum aspire (", StringComparison.Ordinal))
                .Select(s => s with { Output = s.Output.Replace(copy, change.Root, StringComparison.Ordinal).Replace(name, system, StringComparison.Ordinal) })
                .ToList();
        });

        var text = new StringBuilder();
        text.AppendLine($"Propuesta de diseño para {change.Id} · {change.Title}: {steps.Count} paso(s){(existing > 0 ? $", después de los {existing} que ya tiene" : string.Empty)}");
        if (repeated > 0)
        {
            text.AppendLine($"  = {repeated} paso(s) ya estaban en el diseño: no se repiten.");
        }

        var failed = 0;
        var simulatedIndex = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var result = !problems.ContainsKey(i) && ran.Count == existing + valid.Count ? ran[existing + simulatedIndex++] : null;
            var error = problems.TryGetValue(i, out var problem) ? problem : result is { Failed: true } ? FirstLine(result.Output) : null;
            if (error is not null)
            {
                failed++;
            }

            var words = ChangeDesign.Describe(step.Command, out _);
            text.AppendLine($"  {(error is null ? "✓" : "✕")} {i + 1}. {words}{(step.Service is null ? string.Empty : $"  [{step.Service}]")}");
            if (!string.IsNullOrWhiteSpace(step.Why))
            {
                text.AppendLine($"       por qué: {step.Why}");
            }

            text.AppendLine($"       {step.Command}");
            if (error is not null)
            {
                text.AppendLine($"       ✕ {error}");
            }
        }

        if (valid.Count > 0 && ran.Count != existing + valid.Count)
        {
            failed = Math.Max(failed, 1);
            text.AppendLine("  ✕ La simulación no dio un resultado por paso: revisa el diseño que ya tiene el cambio (stratum change plan).");
        }

        if (!string.IsNullOrWhiteSpace(decisions))
        {
            text.AppendLine().AppendLine("Decisiones:").AppendLine(decisions.Trim());
        }

        var added = false;
        if (failed > 0)
        {
            text.AppendLine().Append($"✕ {failed} paso(s) fallan: corrígelos antes de añadirla{(add ? " (no se ha añadido nada)" : string.Empty)}.");
        }
        else if (add)
        {
            AddProposal(change, steps);
            ChangeDesign.AddDecisions(change, Reasons(steps, decisions));
            added = true;
            text.AppendLine().Append($"✔ Añadidos {steps.Count} paso(s) al diseño de {change.Id}. Tu sistema no ha cambiado: se aplica con «Aplicar al modelo» (stratum change plan {change.Id} --apply).");
        }
        else
        {
            text.AppendLine().Append($"✓ Los {steps.Count} paso(s) funcionan sobre una copia. Nada se ha escrito: añádelos con --apply (en el Studio, «Aplicar»).");
        }

        return new ProposalResult(text.ToString(), failed, added);

        static string FirstLine(string output) =>
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => l.Contains('✕') || l.Contains("rror", StringComparison.Ordinal))
            ?? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "falla";
    }

    /// <summary>The proposal's steps at the end of ## Modelo, consecutive steps of a service in one block.</summary>
    private static void AddProposal(SpecChange change, IReadOnlyList<ProposedStep> steps)
    {
        var i = 0;
        while (i < steps.Count)
        {
            var service = steps[i].Service;
            var commands = new List<string>();
            while (i < steps.Count && string.Equals(steps[i].Service, service, StringComparison.OrdinalIgnoreCase))
            {
                commands.Add(steps[i].Command);
                i++;
            }

            ChangeDesign.Add(change, service, commands);
        }
    }

    /// <summary>The decisions, then why each step is there (those that say it), for ## Decisiones.</summary>
    private static string Reasons(IReadOnlyList<ProposedStep> steps, string? decisions)
    {
        var why = steps.Where(s => !string.IsNullOrWhiteSpace(s.Why))
            .Select(s => $"- {ChangeDesign.Describe(s.Command, out _)}: {s.Why}")
            .ToList();
        return string.Join("\n\n", new[] { decisions?.Trim() ?? string.Empty, why.Count > 0 ? "Por qué cada paso:\n" + string.Join("\n", why) : string.Empty }.Where(t => t.Length > 0));
    }

    private static T OnCopy<T>(SpecChange change, Func<string, SpecChange, T> run)
    {
        var copy = Path.Combine(Path.GetTempPath(), "stratum-plan-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            CopyForPlan(change.Root, copy);
            var simulated = change with
            {
                Root = copy,
                Folder = Path.Combine(copy, Path.GetRelativePath(change.Root, change.Folder)),
                Status = ChangeStatus.Planned,   // not to write a status in the copy for nothing
            };
            return run(copy, simulated);
        }
        finally
        {
            try
            {
                Directory.Delete(copy, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a temporary folder: the system cleans it
            }
        }
    }

    /// <summary>
    /// "stratum model apply --from &lt;stratum.json&gt;": the service becomes that whole definition, with the same plan as the
    /// Studio's «Revisar y aplicar» (generated files, your new files, the services that listen to it). What the Studio's
    /// change mode saves in a change (docs/cambios/ID/modelo/servicio.json) and its design applies.
    /// </summary>
    private static int Model(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum model apply --from <stratum.json> [--path <servicio>] [--dry-run]";
        if (args.Length == 0 || args[0] != "apply")
        {
            throw new StratumException(usage);
        }

        string? from = null;
        var path = ".";
        var dryRun = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--from":
                    from = Value(args, ref i, args[i]);
                    break;
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        if (from is null)
        {
            throw new StratumException(usage);
        }

        var directory = Path.GetFullPath(path);
        if (!File.Exists(Path.Combine(directory, ServiceGenerator.DefinitionFileName)))
        {
            throw new StratumException($"{directory} no es un servicio de Stratum (no tiene {ServiceGenerator.DefinitionFileName}).");
        }

        if (!File.Exists(from))
        {
            throw new StratumException($"No existe {from}.");
        }

        var current = ServicePlanner.Load(directory);
        var updated = ServiceGenerator.Deserialize(File.ReadAllText(from));
        var system = Path.GetDirectoryName(directory) is { } parent && Directory.Exists(parent)
            ? AspireGenerator.Discover(parent).Select(s => s.Definition)
            : [];
        var plan = ServicePlanner.Plan(directory, current, updated, new GenerationOptions { Team = TeamTemplates.Find(directory) }, system: system);
        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        return 0;
    }

    private static readonly HashSet<string> NotCopiedForPlan = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".idea", "node_modules", "TestResults", "dist",
    };

    private static void CopyForPlan(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(from).Where(d => !NotCopiedForPlan.Contains(Path.GetFileName(d))))
        {
            CopyForPlan(directory, Path.Combine(to, Path.GetFileName(directory)));
        }
    }

    // Runs the design's commands in order on change.Root: each one checked first (--dry-run) and applied if it changes
    // something. A service created by a "new" goes into the AppHost; the files of yours it creates become tasks.
    private static List<ChangePlanStep> ExecuteChange(SpecChange change, out int added)
    {
        added = 0;
        var created = false;
        var before = SpecChanges.Skeletons(change.Root);
        var steps = new List<ChangePlanStep>();
        foreach (var group in change.Model)
        {
            var service = group.Service is null ? null : SpecChanges.ResolveService(SpecChanges.Services(change.Root), group.Service);
            foreach (var command in group.Commands)
            {
                var words = SplitCommand(command).Skip(1).ToList();   // without "stratum"
                if (group.Service is not null && service is null)
                {
                    var createdHere = change.Model.Where(g => g.Service is null).SelectMany(g => g.Commands)
                        .Select(c => SplitCommand(c).ToArray())
                        .Any(w => w.Length > 2 && w[1] == "new" && (string.Equals(SpecChanges.OutputOf(w), group.Service, StringComparison.OrdinalIgnoreCase)
                                                                    || string.Equals(w[2], group.Service, StringComparison.OrdinalIgnoreCase)));
                    steps.Add(createdHere
                        ? new ChangePlanStep(group.Service, command, false, false, "Se aplica después de crear el servicio.")
                        : new ChangePlanStep(group.Service, command, false, true,
                            $"El servicio {group.Service} no existe todavía: créalo antes (stratum new … bajo ### {SpecChanges.SystemGroup})."));
                    continue;
                }

                // The other service's folder (subscribe <carpeta>, replica add <carpeta>) is relative to the system, not to
                // wherever the command runs from (the Studio, a copy of the system for the plan).
                var other = words.FirstOrDefault() switch
                {
                    "subscribe" when words.Count > 1 && !words[1].StartsWith("--", StringComparison.Ordinal) => 1,
                    "replica" when words.Count > 2 && words[1] is "add" or "fields" => 2,
                    _ => -1,
                };
                if (other > 0 && !Path.IsPathRooted(words[other]))
                {
                    words[other] = Path.Combine(change.Root, words[other]);
                }

                // model apply / new --from <file>: the file is the change's (docs/cambios/…), relative to the system too.
                if (words.FirstOrDefault() is "model" or "new" && words.IndexOf("--from") is >= 0 and var fromAt && fromAt + 1 < words.Count
                    && !Path.IsPathRooted(words[fromAt + 1]))
                {
                    words[fromAt + 1] = Path.Combine(change.Root, words[fromAt + 1]);
                }

                bool? already = null;
                if (words.FirstOrDefault() == "new")
                {
                    var target = SpecChanges.OutputOf([.. words]);
                    if (target is null && words.Count > 1)
                    {
#pragma warning disable CA1308 // a folder name, in lower case
                        target = words[1].ToLowerInvariant();
#pragma warning restore CA1308
                        words.AddRange(["-o", target]);
                    }

                    if (target is not null && !Path.IsPathRooted(target))
                    {
                        var index = words.FindIndex(w => w is "-o" or "--output");
                        words[index + 1] = Path.Combine(change.Root, target);
                        already = File.Exists(Path.Combine(change.Root, target, ServiceGenerator.DefinitionFileName));
                    }
                }
                else if (!words.Contains("--path"))
                {
                    words.AddRange(["--path", service is null ? change.Root : Path.GetFullPath(Path.Combine(change.Root, service.RelativeDirectory))]);
                }

                if (already is true)
                {
                    steps.Add(new ChangePlanStep(group.Service, command, true, false, "El servicio ya existe."));
                    continue;
                }

                var preview = Attempt([.. words, "--dry-run"]);
                var applied = preview.Ok && preview.Text.Contains("Nada que cambiar", StringComparison.Ordinal)
                              || !preview.Ok && (preview.Text.Contains("ya existe", StringComparison.OrdinalIgnoreCase) || preview.Text.Contains("ya tiene", StringComparison.OrdinalIgnoreCase));
                if (preview.Ok && !applied)
                {
                    var done = Attempt([.. words]);
                    steps.Add(new ChangePlanStep(group.Service, command, done.Ok, !done.Ok, done.Text, Changed: done.Ok));
                    created |= done.Ok && words.FirstOrDefault() == "new";
                }
                else
                {
                    steps.Add(new ChangePlanStep(group.Service, command, applied, !preview.Ok && !applied, preview.Text));
                }
            }
        }

        // A service created by the change joins the system: its AppHost (Aspire) is generated again with it, keeping the
        // system's name (or, the first time, the folder's: stratum aspire --name to change it).
        if (created)
        {
            var aspire = Attempt(["aspire", "--path", change.Root]);
            steps.Add(new ChangePlanStep(null, "stratum aspire (el servicio nuevo, en el AppHost del sistema)", aspire.Ok, !aspire.Ok, aspire.Text, Changed: aspire.Ok));
        }

        var after = SpecChanges.Skeletons(change.Root);
        added = SpecChanges.AddPlanTasks(change, after.Where(f => !before.Contains(f)));
        if (!steps.Any(s => s.Failed) && change.Status == ChangeStatus.Draft && change.Holes.Count == 0)
        {
            SpecChanges.SetStatus(change, ChangeStatus.Planned);
        }

        return steps;

        static (bool Ok, string Text) Attempt(string[] words)
        {
            var text = new StringWriter();
            try
            {
                return (Run(words, text) == 0, text.ToString().Trim());
            }
            catch (StratumException ex)
            {
                return (false, (text + ex.Message).Trim());
            }
        }
    }

    /// <summary>
    /// Undoes an applied change: without <paramref name="apply"/>, what it would do. With code of yours in the way, only
    /// with <paramref name="force"/>, which keeps a copy of it in the change's folder.
    /// </summary>
    private static int UndoChange(SpecChange change, bool apply, bool force, TextWriter output)
    {
        var plan = ChangeUndo.Plan(change);
        string? copies = null;
        if (apply)
        {
            (plan, copies) = ChangeUndo.Undo(change, force);
        }

        output.WriteLine($"{change.Id} · {change.Title}: {(apply ? "deshecho" : "deshacer")}");
        output.WriteLine($"  Aplicado el {string.Join(" y el ", plan.Applied.Select(a => a.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)))}");
        foreach (var service in plan.Services)
        {
            output.WriteLine($"  - servicio {service} (lo creó este cambio)");
        }

        List("-", plan.Deleted.Where(p => !plan.Services.Any(s => p.StartsWith(s + "/", StringComparison.OrdinalIgnoreCase))).ToList());
        List("~", plan.Restored);
        if (plan.Own.Count > 0)
        {
            output.WriteLine($"  Con código tuyo ({plan.Own.Count}){(copies is null ? ": se guarda una copia en la carpeta del cambio" : $", copiado en {copies}/")}");
            foreach (var own in plan.Own)
            {
                output.WriteLine($"    {(own.Deleted ? "-" : "~")} {own.Path}");
            }
        }

        foreach (var note in plan.Notes)
        {
            output.WriteLine($"  · {note}");
        }

        if (apply)
        {
            if (plan.Regenerate)
            {
                Run(["aspire", "--path", change.Root], TextWriter.Null);
                output.WriteLine("  El AppHost se ha vuelto a generar con los servicios que quedan.");
            }

            output.WriteLine();
            output.WriteLine($"✔ El sistema está como antes de {change.Id}. El cambio sigue ahí, con su diseño: corrígelo y aplícalo otra vez cuando quieras.");
            return 0;
        }

        output.WriteLine();
        if (plan.Blocked.Count > 0)
        {
            foreach (var reason in plan.Blocked)
            {
                output.WriteLine($"✕ {reason}");
            }

            return 1;
        }

        output.WriteLine($"Nada se ha tocado: stratum change undo {change.Id} --apply{(plan.Own.Count > 0 ? " --force" : string.Empty)}");
        return 0;

        void List(string mark, IReadOnlyList<string> paths)
        {
            foreach (var path in paths.Take(20))
            {
                output.WriteLine($"  {mark} {path}");
            }

            if (paths.Count > 20)
            {
                output.WriteLine($"  {mark} … y {paths.Count - 20} más");
            }
        }
    }

    private static void PrintChangePlan(TextWriter output, SpecChange change, IReadOnlyList<ChangePlanStep> steps, bool apply, int added)
    {
        output.WriteLine($"{change.Id} · {change.Title}: el modelo que necesita");
        if (steps.Count == 0)
        {
            output.WriteLine("  El diseño no pide cambios en el modelo (## Modelo de diseno.md vacío).");
            return;
        }

        foreach (var group in steps.GroupBy(s => s.Service ?? SpecChanges.SystemGroup))
        {
            output.WriteLine($"  {group.Key}");
            foreach (var step in group)
            {
                output.WriteLine($"    {(step.Failed ? "✕" : step.Changed && !apply ? "+" : "✔")} {step.Command}");
                if (step.Changed || step.Failed)
                {
                    foreach (var line in step.Output.Split('\n').Where(l => l.Trim().Length > 0).Take(12))
                    {
                        output.WriteLine("        " + line.TrimEnd());
                    }
                }
            }
        }

        var pending = steps.Count(s => s.Changed);
        var failed = steps.Count(s => s.Failed);
        output.WriteLine();
        output.WriteLine(apply
            ? failed > 0 ? $"✕ {failed} comando(s) fallaron: arréglalos en diseno.md y repite (lo demás ya está aplicado)." : "✔ El modelo tiene lo que pide el cambio. Si cambian tablas, crea la migración (stratum migration review)."
            : failed > 0 ? $"✕ {failed} comando(s) fallarían (mira arriba por qué): arréglalos en diseno.md antes de aplicar.{(pending > 0 ? $" Los otros {pending} se pueden aplicar." : string.Empty)}"
            : pending == 0 ? "✔ El modelo ya tiene todo lo que pide el cambio."
            : $"{pending} cambio(s) por aplicar: stratum change plan {change.Id} --apply");
        if (added > 0)
        {
            output.WriteLine(apply
                ? $"  {added} tarea(s) nueva(s) en tareas.md (## Del plan): los archivos que hay que escribir."
                : $"  Al aplicarlo, añadirá {added} tarea(s) a tareas.md (## Del plan): los archivos que habrá que escribir.");
        }
    }

    private static void PrintBrokenCalls(TextWriter output, IReadOnlyList<BrokenCalls> broken)
    {
        if (broken.Count == 0)
        {
            return;
        }

        output.WriteLine();
        output.WriteLine("  Código tuyo que dejará de compilar hasta que le des los datos nuevos:");
        foreach (var call in broken)
        {
            output.WriteLine($"    {call.Service}: {call.Type} añade {string.Join(", ", call.Added.Select(p => p.Name))}, y lo crea{(call.Files.Count == 1 ? string.Empty : "n")} {string.Join(", ", call.Files.Select(f => f[(call.Service.Length + 1)..]))}");
        }

        if (broken.All(b => b.Added.All(p => p.Optional)))
        {
            output.WriteLine("    Son opcionales: después de aplicar, Stratum te ofrece añadirlos como null.");
        }
    }

    /// <summary>"stratum check": one verdict on the system (code 1 when something has to be fixed).</summary>
    private static int Check(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum check [--build | --test] [--markdown] [--path <sistema>]";
        var path = ".";
        bool build = false, tests = false, markdown = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--build": build = true; break;
                case "--test": tests = true; break;
                case "--markdown": markdown = true; break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default: throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var verdict = SystemCheck.Run(path, build, tests, markdown ? null : service => output.WriteLine($"… {(tests ? "compilando y pasando los tests de" : "compilando")} {service}"));
        output.Write(markdown ? SystemCheck.Markdown(verdict) : SystemCheck.Text(verdict));
        return verdict.Ready ? 0 : 1;
    }

    /// <summary>"stratum eject": a copy of the system that doesn't need Stratum. The system stays as it is.</summary>
    private static int Eject(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum eject --output <carpeta nueva> [--build] [--path <sistema>]";
        var path = ".";
        string? to = null;
        var build = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--output" or "-o": to = Value(args, ref i, args[i]); break;
                case "--build": build = true; break;
                case "-h" or "--help": output.WriteLine(usage); return 0;
                default: throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
            }
        }

        var result = SystemEject.Run(ArchitectureRules.SystemOf(path), to ?? throw new StratumException(usage));
        output.WriteLine($"✔ {result.Output}: el sistema sin Stratum. El original no se ha tocado.");
        output.WriteLine($"  Servicios: {string.Join(", ", result.Services)}");
        output.WriteLine($"  Los paquetes de Stratum son ahora código tuyo: {string.Join(", ", result.Libraries)}");
        output.WriteLine($"  {result.Renamed} archivo(s) generados (.g.cs) son ahora archivos normales (.Generated.cs)");
        output.WriteLine($"  Fuera: {string.Join(", ", result.Removed)}, y los pasos de Stratum en el CI");
        if (result.ToFix.Count > 0)
        {
            output.WriteLine("  Todavía usan Stratum; cámbialos a mano:");
            foreach (var file in result.ToFix)
            {
                output.WriteLine($"    {file}");
            }
        }

        if (result.Mentions.Count > 0)
        {
            output.WriteLine($"  Textos que aún hablan de Stratum (no rompen nada): {string.Join(", ", result.Mentions)}");
        }

        var ok = result.ToFix.Count == 0;
        if (build)
        {
            foreach (var target in result.Services.Concat(Directory.EnumerateDirectories(result.Output, "*.AppHost").Select(d => Path.GetFileName(d))))
            {
                output.WriteLine($"… compilando {target}");
                var run = Stratum.Core.GitHub.GitHubTools.Run("dotnet", Path.Combine(result.Output, target), ChangeBuild.Arguments(tests: false), null, TimeSpan.FromMinutes(20), ChangeBuild.Environment);
                output.WriteLine(run.ExitCode == 0 ? $"  ✔ {target} compila" : $"  ✕ {target} no compila:\n{string.Join('\n', BuildDiagnostics.Errors(run.Output + "\n" + run.Error, 10).Select(e => "      " + e))}");
                ok &= run.ExitCode == 0;
            }
        }
        else
        {
            output.WriteLine("  Compruébalo: dotnet build en cada servicio y en el AppHost (o repite con --build en otra carpeta).");
        }

        return ok ? 0 : 1;
    }

    /// <summary>"stratum clean": bin and obj of every project, and the system's global.json if it lacks it.</summary>
    private static int Clean(string[] args, TextWriter output)
    {
        var root = args switch
        {
            [] => ".",
            ["--path", var path] => path,
            _ => throw new StratumException("Uso: stratum clean [--path <sistema>]"),
        };
        var full = Path.GetFullPath(root);
        if (!Directory.EnumerateDirectories(full, "*.AppHost").Any() && ServiceGenerator.FindDefinition(full) is null && SpecChanges.Services(full).Count == 0)
        {
            throw new StratumException($"{full} no es un sistema ni un servicio de Stratum.");   // never somebody else's folder
        }

        if (Directory.EnumerateDirectories(full, "*.AppHost").Any() && AspireGenerator.EnsureGlobalJson(full))
        {
            output.WriteLine("  + global.json (el mismo .NET para todo el sistema)");
        }

        output.WriteLine($"✔ {SystemClean.Run(full)} proyecto(s) limpios (bin y obj). Se vuelven a crear al compilar.");
        return 0;
    }

    private static void PrintBrokenRules(TextWriter output, IReadOnlyList<RuleViolation> violations)
    {
        foreach (var rule in violations.GroupBy(v => v.Rule.Id))
        {
            var broken = rule.First().Rule;
            output.WriteLine();
            output.WriteLine($"  {(broken.Warning ? "Avisa una regla" : "Rompe una regla")} de arquitectura: {broken.Id} · {ArchitectureRules.Describe(broken).Es}");
            RulesCommand.PrintViolations(output, [.. rule]);
            if (broken.Because is { } why)
            {
                output.WriteLine($"      por qué: {why}");
            }

            if (!broken.Warning)
            {
                output.WriteLine($"    No se podrá aplicar: cambia el diseño o, si la decisión ha cambiado, la regla (stratum rules allow {broken.Id} …).");
            }
        }
    }

    /// <summary>"stratum change build": whether what the change touches, and who listens to it, still builds (and its tests).</summary>
    private static int BuildChange(SpecChange change, bool tests, bool fix, TextWriter output)
    {
        output.WriteLine($"{change.Id} · {change.Title}: {(tests ? "compilar y pasar los tests" : "compilar")}");
        var builds = new List<ServiceBuild>();
        foreach (var target in ChangeBuild.Targets(change))
        {
            var build = ChangeBuild.Run(change, target, tests);
            if (fix && build.Problems.Any(p => p.Fix is not null))
            {
                foreach (var done in build.Problems.Select(p => p.Fix).OfType<CallFix>())
                {
                    output.WriteLine($"  ~ {done.File}({done.Line}): {done.After}");
                }

                ChangeBuild.Fix(change.Root, [build]);
                build = ChangeBuild.Run(change, target, tests);
            }

            builds.Add(build);
            output.WriteLine($"  {(build.Outcome == BuildOutcome.Ok ? "✔" : "✕")} {target.Directory}{(target.ListensTo is null ? string.Empty : $" (escucha a {target.ListensTo})")}: {(build.Outcome == BuildOutcome.Ok && tests ? "compila y sus tests pasan." : ChangeBuild.Say(build).Es)}");
            foreach (var problem in build.Problems)
            {
                output.WriteLine($"      {problem.File}({problem.Line},{problem.Column}): {problem.Code} · {problem.Text}");
                if (problem.Fix is { } offered)
                {
                    output.WriteLine($"        antes:   {offered.Before}");
                    output.WriteLine($"        después: {offered.After}");
                }
            }

            foreach (var failure in build.Failures)
            {
                output.WriteLine($"      ✕ {failure}");
                if (build.Reasons.TryGetValue(failure, out var reason) && reason.Length > 0)
                {
                    output.WriteLine($"          {reason}");
                }
            }
        }

        if (builds.SelectMany(b => b.Problems).Any(p => p.Fix is not null))
        {
            output.WriteLine($"  Para escribir esos cambios: stratum change build {change.Id} --fix");
        }

        return builds.All(b => b.Outcome == BuildOutcome.Ok) ? 0 : 1;
    }

    private static void PrintChange(TextWriter output, SpecChange change)
    {
        output.WriteLine($"{change.Id} · {change.Title}   ({change.RelativeFolder})");
        output.WriteLine($"Estado: {(change.Archived ? "archivado" : SpecChanges.Name(change.Status))}{(!change.Archived && change.Suggested != change.Status ? $"   (Stratum sugiere: {SpecChanges.Name(change.Suggested)})" : string.Empty)}");
        output.WriteLine($"Servicios: {(change.Services.Count == 0 ? "—" : string.Join(", ", change.Services))}");
        if (ChangeNext.Of(change) is { } next)
        {
            output.WriteLine($"Ahora: {next.Text}{(next.Path is null ? string.Empty : $" ({next.Path})")}");
        }

        if (change.Holes.Count > 0)
        {
            output.WriteLine();
            output.WriteLine($"Huecos por completar: {change.Holes.Count}");
            foreach (var hole in change.Holes.Take(8))
            {
                output.WriteLine($"  · {hole}");
            }
        }

        output.WriteLine();
        output.WriteLine($"Requisitos: {change.Requirements.Count}");
        foreach (var requirement in change.Requirements)
        {
            output.WriteLine($"  {requirement.Key} · {requirement.Title}{(requirement.Service is null ? string.Empty : $"  [{requirement.Service}]")}");
            foreach (var scenario in requirement.Scenarios)
            {
                output.WriteLine($"     {(scenario.Test is null ? "○" : "✔")} {scenario.Title}{(scenario.Test is { } t ? $"  ({t.Class}.{t.Method})" : string.Empty)}");
            }
        }

        output.WriteLine();
        output.WriteLine($"Diseño: {change.Model.Sum(g => g.Commands.Count)} paso(s) → stratum change plan {change.Id}");
        foreach (var group in ChangeDesign.Steps(change).GroupBy(st => st.Service ?? SpecChanges.SystemGroup))
        {
            output.WriteLine($"  {group.Key}");
            foreach (var step in group)
            {
                output.WriteLine($"    {step.Index + 1}. {step.Text}");
                foreach (var detail in step.Details)
                {
                    output.WriteLine($"       · {detail.Text}");
                }

                output.WriteLine($"       {step.Command}");
            }
        }

        output.WriteLine();
        output.WriteLine($"Tareas: {change.TasksDone} de {change.Tasks.Count} hechas");
        foreach (var task in change.Tasks)
        {
            output.WriteLine($"  {(task.Done ? "✔" : "○")} {task.Text}{(task.FromPlan ? "  (del plan)" : string.Empty)}");
        }
    }

    /// <summary>A command line as typed: words, with "…" or '…' keeping their spaces.</summary>
    private static IEnumerable<string> SplitCommand(string line)
    {
        var word = new System.Text.StringBuilder();
        char? quote = null;
        var started = false;
        foreach (var c in line)
        {
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    word.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                started = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (started)
                {
                    yield return word.ToString();
                    word.Clear();
                    started = false;
                }
            }
            else
            {
                word.Append(c);
                started = true;
            }
        }

        if (started)
        {
            yield return word.ToString();
        }
    }

    private static void PrintPlanSteps(TextWriter output, UserStory story, IReadOnlyList<StoryPlanStep> steps, bool apply)
    {
        output.WriteLine($"{story.Id} · {story.Title}: el modelo que necesita");
        if (steps.Count == 0)
        {
            output.WriteLine("  La historia no pide cambios en el modelo (sección ## Modelo vacía). Si necesita un dato, una operación o un evento, añade allí su comando de stratum.");
            return;
        }

        foreach (var step in steps)
        {
            output.WriteLine($"  {(step.Failed ? "✕" : step.Applied ? "✔" : "+")} {step.Command}");
            if (!step.Applied || step.Failed)
            {
                foreach (var line in step.Output.Split('\n').Where(l => l.Trim().Length > 0).Take(14))
                {
                    output.WriteLine("      " + line.TrimEnd());
                }
            }
        }

        var pending = steps.Count(s => !s.Applied && !s.Failed);
        output.WriteLine();
        output.WriteLine(apply
            ? steps.Any(s => s.Failed) ? "✕ Algún comando falló: arréglalo en la historia y repite." : "✔ El modelo tiene lo que pide la historia. Si cambian tablas, crea la migración (stratum migration review después)."
            : pending == 0 ? "✔ El modelo ya tiene todo lo que pide la historia."
            : $"{pending} cambio(s) por aplicar: stratum story plan {story.Id} --apply");
        if (apply && !steps.Any(s => s.Failed) && story.Status == StoryStatus.Draft && story.Holes.Count == 0)
        {
            UserStories.SetStatus(story, StoryStatus.Planned);   // the model has what it asks for: ready to write
        }
    }

    private static void PrintStory(TextWriter output, UserStory story)
    {
        output.WriteLine($"{story.Id} · {story.Title}   ({story.Service} · {Path.GetRelativePath(story.ServiceDirectory, story.File).Replace('\\', '/')})");
        output.WriteLine($"Estado: {UserStories.Name(story.Status)}{(story.Suggested != story.Status ? $"   (Stratum sugiere: {UserStories.Name(story.Suggested)})" : string.Empty)}");
        if (story.Narrative is not null)
        {
            output.WriteLine(story.Narrative.Replace("**", string.Empty, StringComparison.Ordinal));
        }

        if (story.Holes.Count > 0)
        {
            output.WriteLine();
            output.WriteLine($"1 · Huecos por completar: {story.Holes.Count}");
            foreach (var hole in story.Holes.Take(8))
            {
                output.WriteLine($"  · {hole}");
            }
        }

        output.WriteLine();
        output.WriteLine($"1 · Reglas: {story.Rules.Count(r => r.Done)} de {story.Rules.Count} hechas");
        foreach (var rule in story.Rules)
        {
            output.WriteLine($"  {(rule.Done ? "✔" : "○")} {rule.Text}");
        }

        output.WriteLine();
        output.WriteLine(story.ModelCommands.Count == 0
            ? "2 · Modelo: no pide cambios (o los hizo Stratum al crearla desde el modelo)"
            : $"2 · Modelo: {story.ModelCommands.Count} comando(s) → stratum story plan {story.Id}");
        foreach (var command in story.ModelCommands)
        {
            output.WriteLine($"  · {command}");
        }

        output.WriteLine();
        output.WriteLine($"3 · Tareas: {story.TasksDone} de {story.Tasks.Count} hechas");
        foreach (var task in story.Tasks)
        {
            output.WriteLine($"  {(task.Done ? "✔" : "○")} {task.Text}{(task.Path is null ? string.Empty : $"  ({task.Path})")}");
        }

        output.WriteLine();
        PrintCoverage(output, story, heading: "4 · ");
    }

    private static void PrintCoverage(TextWriter output, UserStory story, string heading = "")
    {
        output.WriteLine($"{heading}{(heading.Length == 0 ? $"{story.Id} · {story.Title}: e" : "E")}scenarios comprobados: {story.ScenariosCovered} de {story.Scenarios.Count}");
        foreach (var scenario in story.Scenarios)
        {
            output.WriteLine(scenario.Coverage switch
            {
                ScenarioCoverage.Test => $"  ✔ {scenario.Title}  (test {scenario.Test!.Class}.{scenario.Test.Method})",
                ScenarioCoverage.Generated => $"  ✔ {scenario.Title}  (tests del código generado)",
                _ => $"  ○ {scenario.Title}  (sin test: [Trait(\"Escenario\", \"{story.Id} · {scenario.Title}\")])",
            });
        }

        if (heading.Length > 0 && story.Scenarios.Count > 0)
        {
            output.WriteLine($"  Ejecútalos: stratum story check {story.Id} --run");
        }
    }

    private static int Spec(string[] args, TextWriter output)
    {
        var path = ".";
        var dryRun = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    throw new StratumException($"Argumento inesperado '{args[i]}'. Uso: stratum spec [--path <servicio o sistema>] [--dry-run]");
            }
        }

        var full = Path.GetFullPath(path);
        var plans = new List<(string Title, ChangePlan Plan)>();
        if (File.Exists(Path.Combine(full, ServiceGenerator.DefinitionFileName)))
        {
            var definition = ServicePlanner.Load(full);
            plans.Add((definition.Service.Name, SpecGenerator.Plan(full, definition)));
        }
        else
        {
            var services = AspireGenerator.Discover(full);
            if (services.Count == 0)
            {
                throw new StratumException($"No hay servicios de Stratum en '{full}'.");
            }

            foreach (var service in services)
            {
                var directory = Path.GetFullPath(Path.Combine(full, service.RelativeDirectory));
                plans.Add((service.Definition.Service.Name, SpecGenerator.Plan(directory, service.Definition)));
            }

            var system = SpecGenerator.ForSystem(AspireGenerator.DefaultSystemName(full), [.. services.Select(s => (s.RelativeDirectory, s.Definition))]);
            plans.Add(("Sistema", new ChangePlan(full, SpecGenerator.Changes(full, [system]), [])));
        }

        output.WriteLine(dryRun ? "Documentación (--dry-run, no se escribe nada):" : "✔ Documentación:");
        foreach (var (title, plan) in plans)
        {
            if (!dryRun)
            {
                plan.Apply();
            }

            output.WriteLine(plan.Changes.Count == 0 ? $"  {title}: al día" : $"  {title}:");
            foreach (var change in plan.Changes)
            {
                output.WriteLine($"    {(change.Kind == ChangeKind.Create ? "+" : "~")} {Path.GetRelativePath(full, Path.Combine(plan.Directory, change.Path)).Replace('\\', '/')}");
            }
        }

        output.WriteLine();
        output.WriteLine("La especificación (especificacion.g.md) es de Stratum y se actualiza sola con cada cambio del modelo.");
        output.WriteLine("Completa contexto.md (para qué sirve, roles, glosario) y lo marcado «por completar» en las historias:");
        output.WriteLine("son tuyas y Stratum no las vuelve a tocar; las operaciones y suscripciones nuevas tendrán la suya.");
        return 0;
    }

    /// <summary>"stratum relation": 1–N and 1–1 relations (references) and compositions (item types) of a service.</summary>
    private static int RelationCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum relation list | add <Entidad>[.<Propiedad>] <Destino> [--one-to-one | --many] [--optional] [--on-delete restrict|cascade|set-null] " +
                             "| update <Entidad>.<Propiedad> [--one-to-one|--one-to-many] [--optional|--required] [--on-delete ...] " +
                             "| compose <Entidad>.<Propiedad> <TipoDeElemento> [--list] [--optional] | remove <Entidad>.<Propiedad>  [--path <servicio>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("list" or "add" or "update" or "compose" or "remove"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        var positional = new List<string>();
        var path = ".";
        bool dryRun = false, list = false, many = false;
        bool? oneToOne = null, optional = null;
        string? onDelete = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": dryRun = true; break;
                case "--one-to-one": oneToOne = true; break;
                case "--one-to-many": oneToOne = false; break;
                case "--optional": optional = true; break;
                case "--required": optional = false; break;
                case "--list": list = true; break;
                case "--many": many = true; break;
                case "--on-delete": onDelete = Value(args, ref i, args[i]); break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var current = ServicePlanner.Load(path);
        if (action == "list")
        {
            var relations = Relations.Of(current);
            var compositions = Relations.CompositionsOf(current);
            if (relations.Count == 0 && compositions.Count == 0)
            {
                output.WriteLine($"{current.Service.Name} no tiene relaciones. Crea una: stratum relation add Address Customer   (Address.CustomerId → Customer, 1–N)");
                return 0;
            }

            foreach (var r in relations)
            {
                output.WriteLine(r.Many
                    ? $"{r.Entity}.{r.Property} → {r.Target}[]   N–M, al borrar {r.Target}: {(r.OnDelete == DeleteBehaviors.Cascade ? "se quita de la lista" : r.OnDelete)}"
                    : $"{r.Entity}.{r.Property} → {r.Target}   {(r.OneToOne ? "1–1" : "1–N")}{(r.Optional ? ", opcional" : string.Empty)}, al borrar {r.Target}: {r.OnDelete}");
            }

            foreach (var c in compositions)
            {
                output.WriteLine($"{c.Entity}.{c.Property} ◆ {c.Type}{(c.List ? "[]" : string.Empty)}   composición{(c.List ? " (tabla propia)" : " (columnas en la tabla de " + c.Entity + ")")}{(c.Optional ? ", opcional" : string.Empty)}");
            }

            return 0;
        }

        (string Entity, string? Property) Target(string value)
        {
            var dot = value.IndexOf('.', StringComparison.Ordinal);
            return dot < 0 ? (value, null) : (value[..dot], value[(dot + 1)..]);
        }

        if (positional.Count == 0)
        {
            throw new StratumException(usage);
        }

        var (entity, property) = Target(positional[0]);
        ServiceDefinition updated = action switch
        {
            "add" => Relations.Add(current, entity, property, positional.Count > 1 ? positional[1] : throw new StratumException($"Falta la entidad destino. {usage}"),
                oneToOne ?? false, optional ?? false, onDelete, many),
            "update" => Relations.Update(current, entity, property ?? throw new StratumException($"Indica la propiedad: {entity}.<Propiedad>. {usage}"), oneToOne, optional, onDelete),
            "compose" => Relations.AddComposition(current, entity, property ?? throw new StratumException($"Indica la propiedad: {entity}.<Propiedad>. {usage}"),
                positional.Count > 1 ? positional[1] : throw new StratumException($"Falta el tipo de elemento. {usage}"), list, optional ?? false),
            _ => Relations.Remove(current, entity, property ?? throw new StratumException($"Indica la propiedad: {entity}.<Propiedad>. {usage}")),
        };

        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Count > 0)
        {
            output.WriteLine();
            output.WriteLine(updated.UsesMongo ? "MongoDB no tiene migraciones: al arrancar, el servicio crea las colecciones y los índices que falten." : "Siguiente: crea la migración (en el Studio: Datos y migraciones; o dotnet ef migrations add … y stratum migration review).");
        }

        return 0;
    }

    private static int RuleCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum rule list | set <Entidad|Tipo>.<Propiedad> [--min-length N] [--max-length N] [--format email|url|phone|none] " +
                             "[--pattern <regex>] [--example <valor>] [--min N] [--max N] [--unique | --no-unique] [--requires \"Dato = Valor\" [--requires-message <texto>]] | clear <Entidad|Tipo>.<Propiedad>  [--path <servicio>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("list" or "set" or "clear"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        var positional = new List<string>();
        var path = ".";
        var dryRun = false;
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": dryRun = true; break;
                case "--unique" or "--no-unique":
                    given["--unique"] = args[i] == "--unique" ? "yes" : "no";
                    break;
                case "--min-length" or "--max-length" or "--format" or "--pattern" or "--example" or "--min" or "--max" or "--requires" or "--requires-message":
                    given[args[i]] = Value(args, ref i, args[i]);
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var current = ServicePlanner.Load(path);
        if (action == "list")
        {
            var rows = current.Entities.SelectMany(e => e.Properties.Select(p => (Owner: e.Name, Property: p)))
                .Concat((current.Types ?? []).SelectMany(t => t.Properties.Select(p => (Owner: t.Name, Property: p))))
                .Where(x => x.Property.Rules is not null)
                .ToList();
            if (rows.Count == 0)
            {
                output.WriteLine($"{current.Service.Name} no tiene reglas de validación (los textos: hasta {PropertyTypes.DefaultStringLength} caracteres). " +
                                 "Añade una: stratum rule set Customer.Email --format email --max-length 100");
                return 0;
            }

            foreach (var (owner, p) in rows)
            {
                output.WriteLine($"{owner}.{p.Name}   {ValueRules.Describe(p.Rules, p)}");
            }

            return 0;
        }

        var target = positional.Count == 1 && positional[0].Contains('.', StringComparison.Ordinal)
            ? positional[0]
            : throw new StratumException($"Indica la propiedad: <Entidad>.<Propiedad>. {usage}");
        var dot = target.IndexOf('.', StringComparison.Ordinal);
        var (owner2, property) = (target[..dot], target[(dot + 1)..]);

        PropertyRules? rules = null;
        if (action == "set")
        {
            if (given.Count == 0)
            {
                throw new StratumException($"Indica al menos una regla. {usage}");
            }

            var existing = current.Entities.FirstOrDefault(e => e.Name.Equals(owner2, StringComparison.OrdinalIgnoreCase))?.Properties
                .Concat((current.Types ?? []).FirstOrDefault(t => t.Name.Equals(owner2, StringComparison.OrdinalIgnoreCase))?.Properties ?? [])
                .FirstOrDefault(p => p.Name.Equals(property, StringComparison.OrdinalIgnoreCase))?.Rules ?? new PropertyRules();
            int? Int(string key) => given.TryGetValue(key, out var v)
                ? int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : throw new StratumException($"{key}: '{v}' no es un número entero.")
                : null;
            decimal? Dec(string key) => given.TryGetValue(key, out var v)
                ? decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : throw new StratumException($"{key}: '{v}' no es un número (usa el punto decimal).")
                : null;
            string? Text(string key, string? keep) => given.TryGetValue(key, out var v) ? (v is "none" or "" ? null : v) : keep;

            // Given options replace those rules; the rest stay ("none" or "" removes one).
            rules = existing with
            {
                MinLength = given.ContainsKey("--min-length") ? Int("--min-length") is { } a and > 0 ? a : null : existing.MinLength,
                MaxLength = given.ContainsKey("--max-length") ? Int("--max-length") : existing.MaxLength,
                Format = given.ContainsKey("--format") ? Text("--format", null)?.ToLowerInvariant() : existing.Format,
                Pattern = Text("--pattern", existing.Pattern),
                Example = Text("--example", existing.Example),
                Requires = Text("--requires", existing.Requires),
                RequiresMessage = given.ContainsKey("--requires") && Text("--requires", null) is null ? null : Text("--requires-message", existing.RequiresMessage),
                Min = given.ContainsKey("--min") ? given["--min"] is "none" ? null : Dec("--min") : existing.Min,
                Max = given.ContainsKey("--max") ? given["--max"] is "none" ? null : Dec("--max") : existing.Max,
                Unique = given.TryGetValue("--unique", out var one) ? one == "yes" ? true : null : existing.Unique,
            };
        }

        var updated = ServicePlanner.SetRules(current, owner2, property, rules);
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Any(c => c.Path.EndsWith("Configuration.g.cs", StringComparison.Ordinal)))
        {
            output.WriteLine();
            output.WriteLine(updated.UsesMongo ? "MongoDB no tiene migraciones: al arrancar, el servicio crea las colecciones y los índices que falten." : "Cambia la columna o su índice: crea la migración (en el Studio: Datos y migraciones; o dotnet ef migrations add … y stratum migration review).");
        }

        return 0;
    }

    private static int JobCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum job list | add <Nombre> --every 1h | remove <Nombre> [--delete-own-files]  [--path <servicio>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("list" or "add" or "remove"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        var positional = new List<string>();
        var path = ".";
        var dryRun = false;
        var deleteOwnFiles = false;
        string? every = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": dryRun = true; break;
                case "--every": every = Value(args, ref i, args[i]); break;
                case "--delete-own-files": deleteOwnFiles = true; break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var current = ServicePlanner.Load(path);
        if (action == "list")
        {
            if (current.Jobs is not { Count: > 0 } jobs)
            {
                output.WriteLine($"{current.Service.Name} no tiene tareas programadas. Añade una: stratum job add SendDigest --every 1h");
                return 0;
            }

            foreach (var job in jobs)
            {
                output.WriteLine($"{job.Name}  cada {job.Every}  (src/{current.Service.Name}.Api/Jobs/{job.Name}Job.cs)");
            }

            return 0;
        }

        if (positional.Count != 1)
        {
            throw new StratumException(usage);
        }

        var updated = action == "add"
            ? Jobs.Set(current, positional[0], every ?? throw new StratumException($"Indica cada cuánto: --every 1h (30s, 5m, 1h, 1d, 1h30m). {usage}"))
            : Jobs.Remove(current, positional[0]);
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) }, deleteOwnFiles);
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        PrintPlan(output, plan, dryRun);
        if (!dryRun && action == "add" && plan.Changes.Count > 0)
        {
            var name = updated.Jobs!.First(j => j.Name.Equals(positional[0].Trim(), StringComparison.OrdinalIgnoreCase) || (j.Name + "Job").Equals(positional[0].Trim(), StringComparison.OrdinalIgnoreCase));
            output.WriteLine();
            output.WriteLine($"Escribe lo que hace en src/{current.Service.Name}.Api/Jobs/{name.Name}Job.cs (RunAsync). Corre cada {name.Every}; en ejecución, Jobs:{name.Name}:Every y Jobs:{name.Name}:Enabled.");
        }

        return 0;
    }

    private static int ReplicaCommand(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum replica list | add <carpeta del publicador> <Entidad> [--fields \"Name, Email\"] | " +
                             "fields <carpeta del publicador> <Entidad> --fields \"Name\" | remove <Publicador>.<Entidad>  [--path <servicio>] [--dry-run]";
        if (args.Length == 0 || args[0] is not ("list" or "add" or "fields" or "remove"))
        {
            throw new StratumException(usage);
        }

        var action = args[0];
        var positional = new List<string>();
        var path = ".";
        var dryRun = false;
        string? fields = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--dry-run": dryRun = true; break;
                case "--fields": fields = Value(args, ref i, args[i]); break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var current = ServicePlanner.Load(path);
        if (action == "list")
        {
            if (current.Replicas is not { Count: > 0 } replicas)
            {
                output.WriteLine($"{current.Service.Name} no tiene réplicas. Añade una: stratum replica add ../Customers Customer --fields \"Name, Email\"");
                return 0;
            }

            foreach (var r in replicas)
            {
                output.WriteLine($"{r.Service}.{r.Entity}  →  {r.Name} (tabla replica_…): Id{string.Concat(r.Properties.Select(p => ", " + p.Name))}");
            }

            return 0;
        }

        IReadOnlyList<string>? chosen = fields is null ? null
            : [.. fields.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        ServiceDefinition updated;
        if (action == "remove")
        {
            var target = positional.Count == 1 && positional[0].Contains('.', StringComparison.Ordinal)
                ? positional[0].Split('.', 2)
                : throw new StratumException($"Indica la réplica: <Publicador>.<Entidad>. {usage}");
            updated = Replicas.Remove(current, target[0], target[1]);
        }
        else
        {
            if (positional.Count != 2)
            {
                throw new StratumException(usage);
            }

            var publisher = ServicePlanner.Load(positional[0]);
            if (action == "add")
            {
                var withMessaging = ServicePlanner.EnsureMessaging(path, current, publisher.Messaging?.Broker, out var note);
                if (note is not null)
                {
                    output.WriteLine("ℹ " + note);
                }

                updated = Replicas.Add(withMessaging, publisher, positional[1], chosen);
            }
            else
            {
                updated = Replicas.SetFields(current, publisher, positional[1], chosen ?? throw new StratumException($"Indica los datos: --fields \"Name, Email\". {usage}"));
            }
        }

        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        PrintPlan(output, plan, dryRun);
        if (!dryRun && plan.Changes.Any(c => c.Path.Contains("/Replicas/", StringComparison.Ordinal)))
        {
            output.WriteLine();
            output.WriteLine(updated.UsesMongo ? "MongoDB no tiene migraciones: al arrancar, el servicio crea las colecciones y los índices que falten." : "La tabla de la réplica cambia: crea la migración (en el Studio: Datos y migraciones; o dotnet ef migrations add … y stratum migration review).");
            if (action == "add")
            {
                output.WriteLine("Carga inicial: al arrancar con la réplica vacía, copia lo que ya existía leyendo la API del publicador (GET /api/v1/…).");
                output.WriteLine("Regenera el AppHost (stratum aspire) para que sepa dónde está; con «stratum identity keycloak», también le da un cliente propio para leer del publicador si este pide iniciar sesión.");
            }
        }

        return 0;
    }

    private static void PrintPlan(TextWriter output, ChangePlan plan, bool dryRun)
    {
        if (plan.Changes.Count == 0)
        {
            output.WriteLine("Nada que cambiar: el código ya coincide con stratum.json.");
            return;
        }

        output.WriteLine(dryRun ? "Cambios (--dry-run, no se escribe nada):" : "✔ Cambios aplicados:");
        foreach (var change in plan.Changes)
        {
            var symbol = change.Kind switch
            {
                ChangeKind.Create => "+",
                ChangeKind.Regenerate or ChangeKind.Merge => "~",
                ChangeKind.Replace => "!",
                _ => "-",
            };
            var note = change.TouchesUserCode ? "   (archivo tuyo)" : string.Empty;
            output.WriteLine($"  {symbol} {change.Path}{note}");
        }

        foreach (var consumer in plan.Consumers)
        {
            output.WriteLine();
            output.WriteLine(dryRun ? $"También en {consumer.Service} (escucha estos eventos):" : $"✔ También en {consumer.Service} (escucha estos eventos):");
            foreach (var line in consumer.Summary)
            {
                output.WriteLine($"  · {line}");
            }

            foreach (var change in consumer.Plan.Changes)
            {
                output.WriteLine($"  {(change.Kind == ChangeKind.Create ? "+" : change.Kind == ChangeKind.Delete ? "-" : "~")} {Path.GetFileName(consumer.Directory)}/{change.Path}");
            }

            if (consumer.NeedsMigration)
            {
                output.WriteLine($"  → La tabla de su réplica cambia: crea su migración (Studio: {consumer.Service} → Migraciones; o dotnet ef migrations add … y stratum migration review). " +
                                 "Al arrancar, la réplica se recarga sola desde el publicador.");
            }
        }

        if (plan.BreaksConsumers)
        {
            output.WriteLine();
            output.WriteLine($"✕ ESTE CAMBIO ROMPE EVENTOS QUE ESCUCHAN {string.Join(", ", plan.Impacts.Where(i => i.Breaking).Select(i => i.Consumer).Distinct()).ToUpperInvariant()} (detalle abajo; comprueba el sistema con: stratum events check)");
        }

        foreach (var warning in plan.Warnings)
        {
            output.WriteLine();
            output.WriteLine($"⚠ {warning}");
        }
    }

    private static string ResolveFeature(string input, string arg) =>
        FeatureSet.Names.FirstOrDefault(n => n.Equals(input, StringComparison.OrdinalIgnoreCase))
        ?? throw new StratumException($"Opción desconocida '{arg}'. Usa 'stratum --help'.");

    private static string Value(string[] args, ref int i, string option)
    {
        if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
        {
            throw new StratumException($"La opción {option} necesita un valor.");
        }

        return args[++i];
    }

    private static void PrintSummary(TextWriter output, ServiceDefinition definition, int fileCount, string outputDir)
    {
        var name = definition.Service.Name;
        var features = definition.Features;
        var on = FeatureSet.Names.Where(features.IsEnabled).DefaultIfEmpty("(solo la base común)");
        var off = FeatureSet.Names.Where(f => !features.IsEnabled(f)).ToList();

        output.WriteLine($"✔ Servicio {name} creado en {Path.GetFullPath(outputDir)} ({fileCount} archivos)");
        output.WriteLine(definition.IsWorker
            ? $"  tipo: worker (sin API pública; base de datos {definition.Persistence?.Provider} para su inbox, outbox y réplicas)"
            : $"  arquitectura: {definition.Architecture}");
        output.WriteLine($"  features: {string.Join(", ", on)}");
        if (off.Count > 0)
        {
            output.WriteLine($"  desactivadas: {string.Join(", ", off)}");
        }

        output.WriteLine();
        output.WriteLine("Siguientes pasos:");
        output.WriteLine($"  cd {outputDir}");
        if (definition.IsWorker)
        {
            output.WriteLine($"  stratum subscribe ../<Publicador> <Entidad>.Created --path {outputDir}   # reaccionar a eventos de otro servicio");
            output.WriteLine($"  stratum job add <Tarea> --every 1h --path {outputDir}                    # tarea programada");
            output.WriteLine($"  dotnet run --project {outputDir}/src/{name}.Api   (o en el AppHost: stratum aspire)");
        }
        else
        {
            output.WriteLine($"  dotnet run --project src/{name}.Api");
            output.WriteLine($"  curl http://localhost:{ServiceName.DevPort(name)}/api/v1/ping");
        }

        var system = Path.GetDirectoryName(Path.GetFullPath(outputDir));
        if (system is not null && Directory.Exists(system) && Directory.EnumerateDirectories(system, "*.AppHost").Any())
        {
            output.WriteLine($"  stratum aspire --path {Path.GetRelativePath(Directory.GetCurrentDirectory(), system)}   # añádelo al AppHost del sistema");
        }
    }
}
