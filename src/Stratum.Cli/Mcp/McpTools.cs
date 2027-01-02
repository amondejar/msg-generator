using System.Text;
using System.Text.Json.Nodes;
using Stratum.Core;
using Stratum.Core.Adopt;
using Stratum.Core.Generation;
using Stratum.Core.Model;

namespace Stratum.Cli.Mcp;

/// <summary>The tools of "stratum mcp". Each one maps to a CLI command; tools that change files plan unless "apply" is true.</summary>
internal sealed class McpTools(string root, string? packageSource)
{
    private sealed record Tool(string Name, string Title, string Description, JsonObject Properties, string[] Required, bool ReadOnly, bool Destructive = false)
    {
        /// <summary>It only leaves a note that somebody has to accept: the Studio's assistant does it without a plan.</summary>
        public bool Note { get; init; }
    }

    internal const string PlanNote = "Sin \"apply\": true solo devuelve el plan (no escribe nada). Enséñaselo al usuario y repite con \"apply\": true cuando lo apruebe.";

    private static readonly Tool[] All =
    [
        new("list_services", "Servicios del sistema",
            "Lista los servicios Stratum del sistema (esta carpeta y stratum.workspace.json): arquitectura, base de datos, broker, features, entidades con sus propiedades, eventos que publican y que escuchan. Llama a esta primero.",
            [], [], ReadOnly: true),
        new("get_service", "Definición de un servicio",
            "Devuelve el stratum.json de un servicio: la fuente de verdad de lo que Stratum genera.",
            new JsonObject { ["service"] = Service() }, ["service"], ReadOnly: true),
        new("event_map", "Mapa de eventos",
            "Quién publica y quién escucha cada evento de integración, con avisos (contratos desactualizados, brokers distintos, eventos que nadie publica).",
            [], [], ReadOnly: true),
        new("check_event_contracts", "¿Se rompe algún evento?",
            "Comprueba el sistema entero: lo que cada servicio que escucha un evento espera recibir (su copia del contrato) contra lo que su publicador publica ahora. Dice qué se rompe (campos que ya no llegan, que cambian de tipo o pasan a ser opcionales, eventos que ya no se publican), con los archivos del consumidor que los usan, y qué es compatible (datos nuevos que aún no recoge). Úsala después de cambiar un agregado que publica eventos. Cada cambio que rompe se avisa también en el plan del cambio (impacts).",
            [], [], ReadOnly: true),
        new("verify_generated", "Comprobar el código generado",
            "¿El código generado (*.g.cs del servicio; StratumServices.g.cs, gateway y backoffice del sistema) es exactamente el que generan los modelos (stratum.json)? Lista lo editado a mano, lo que no se regeneró tras cambiar un modelo y lo que sobra. Solo lee. Úsalo antes de un commit o para explicar un fallo del CI.",
            [], [], ReadOnly: true),
        new("change_plan", "Plan del cambio de una rama",
            "Qué cambia la rama actual en los modelos (stratum.json) de cada servicio respecto a la rama base de git (por defecto origin/main), como lo lee quien revisa el pull request: entidades, propiedades, operaciones, enumerados, ciclo de vida, features...; qué rompe la API (💥) o los eventos que escuchan otros servicios, qué cambia la base de datos y si falta la migración, y quién revisa cada servicio (responsables). Incluye lo no confirmado. Solo lee. Es lo que el CI comenta en cada pull request.",
            new JsonObject
            {
                ["base"] = Text("Rama o commit base (origin/main, main, un sha). Por defecto, la rama principal del remoto."),
            }, [], ReadOnly: true),
        new("set_owners", "Responsables de un servicio",
            "Quién es responsable de un servicio (o del sistema: AppHost, gateway, backoffice): @usuario, @organización/equipo o un email. Stratum lo guarda (stratum.json o stratum.workspace.json) y escribe .github/CODEOWNERS (el del servicio y el del sistema), así GitHub les pide revisar los pull requests que lo tocan. Sin owners ni clear, lista los responsables. Sin apply, solo dice qué haría.",
            new JsonObject
            {
                ["service"] = Text("Servicio (nombre o carpeta). Sin él y sin system, lista los de todo el sistema."),
                ["system"] = Bool("Los responsables del sistema en lugar de los de un servicio."),
                ["owners"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Responsables (@ana, @acme/pedidos, ana@acme.com). Sustituyen a los que tenga." },
                ["clear"] = Bool("Quitar sus responsables."),
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("resolve_merge", "Resolver una fusión de git",
            "Después de un git merge, rebase o cherry-pick con conflictos: fusiona los stratum.json de las dos ramas por significado (entidades, propiedades, enumerados, operaciones... por nombre; los renombrados de una rama se respetan en la otra), regenera el código generado de los servicios y el sistema (AppHost, .slnx, gateway, backoffice) y rehace el ModelSnapshot de EF si las dos ramas traen migraciones. Lo resuelto se añade a git; dice qué queda (código del usuario) y qué cambios del modelo chocan: entonces pregunta al usuario y repite con \"prefer\". " + PlanNote,
            new JsonObject
            {
                ["prefer"] = Enum("Donde las dos ramas cambian lo mismo del modelo de forma distinta: ours (lo de HEAD) o theirs (lo que entra). Sin él, se para y lo cuenta.", "ours", "theirs"),
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("get_specification", "Especificación e historias de usuario",
            "Especificación funcional en Markdown (en español) generada del modelo: entidades con sus reglas, API con respuestas, ejemplos, operaciones, eventos que publica y escucha, y dónde va cada cosa. Sin \"service\", la del sistema (servicios y eventos entre ellos, con diagrama). Con \"story\" (p. ej. \"ORD-06\") devuelve esa historia de usuario: criterios de aceptación en Gherkin y reglas por completar. Úsala antes de implementar reglas o handlers.",
            new JsonObject
            {
                ["service"] = Service("Servicio: su nombre o su carpeta. Vacío: el sistema."),
                ["story"] = Text("Id de una historia (\"ORD-06\") para leerla entera."),
            }, [], ReadOnly: true),
        new("generate_docs", "Generar la documentación",
            "Crea o actualiza docs/ del servicio (o de todos y docs/sistema.g.md si no se indica servicio): especificacion.g.md (de Stratum), contexto.md e historias de usuario (del usuario: se crean una vez, nunca se sobrescriben). Desde entonces cada cambio del modelo mantiene la especificación al día. " + PlanNote,
            new JsonObject { ["service"] = Service("Servicio: su nombre o su carpeta. Vacío: todo el sistema."), ["apply"] = Apply() },
            [], ReadOnly: false),
        new("story_list", "Historias de usuario",
            "Las historias de usuario del sistema (spec-driven development), por estado: borrador, planificada, en curso, implementada, verificada. De cada una: servicio, tareas hechas, escenarios comprobados, huecos «por completar» y el estado que sugiere Stratum. Empieza por aquí para saber qué falta.",
            new JsonObject { ["service"] = Service("Servicio: su nombre o su carpeta. Vacío: todo el sistema.") },
            [], ReadOnly: true),
        new("story_get", "Una historia, con sus cuatro pasos",
            "Una historia por su id (\"BOO-07\"): 1) reglas y escenarios, con los huecos por completar; 2) los comandos de modelo que pide (## Modelo); 3) las tareas (archivos tuyos aún sin escribir y ## Tareas); 4) qué escenarios tienen test ([Trait(\"Escenario\", \"ID · título\")]) y cuáles no. Devuelve también el Markdown de la historia (es del usuario: puedes editarlo con permiso).",
            new JsonObject { ["story"] = Text("Id de la historia: \"BOO-07\".") },
            ["story"], ReadOnly: true),
        new("story_new", "Nueva historia de usuario",
            "Crea una historia en docs/historias del servicio, con su narrativa (como/quiero/para) y las secciones por completar: escenarios Gherkin, reglas, ## Modelo (comandos de stratum que necesita), ## Tareas. Pregunta al usuario lo que no sepas en vez de inventarlo.",
            new JsonObject
            {
                ["service"] = Service(),
                ["title"] = Text("Título: \"Reservar una pista sin solapes\"."),
                ["as"] = Text("Rol (Como…)."),
                ["want"] = Text("Qué quiere (quiero…)."),
                ["so"] = Text("Para qué (para…)."),
            }, ["service", "title"], ReadOnly: false),
        new("story_plan", "Plan del modelo de una historia",
            "Ejecuta los comandos de ## Modelo de la historia sobre su servicio: sin apply, el plan de cada uno (✔ ya en el modelo, + por aplicar); con apply, aplica los que faltan y la pasa a planificada. Para cambiar lo que pide, edita la sección ## Modelo de la historia (un comando de stratum por línea, sin --path). " + PlanNote,
            new JsonObject { ["story"] = Text("Id de la historia: \"BOO-07\"."), ["apply"] = Apply() },
            ["story"], ReadOnly: false),
        new("story_check", "Comprobar una historia",
            "Qué escenarios de la historia tienen test. Con run: true ejecuta sus tests (dotnet test con filtro) y, si todos pasan y no quedan tareas ni huecos, la marca verificada. Sin story, todas.",
            new JsonObject { ["story"] = Text("Id de la historia. Vacío: todas."), ["run"] = Bool("Ejecutar los tests (tarda lo que tarde compilar el servicio).") },
            [], ReadOnly: false),
        new("story_status", "Cambiar el estado de una historia",
            "Pone el estado de la historia: borrador, planificada, en-curso o implementada. «verificada» solo la pone story_check con run.",
            new JsonObject
            {
                ["story"] = Text("Id de la historia."),
                ["status"] = Enum("Estado.", "borrador", "planificada", "en-curso", "implementada"),
            }, ["story", "status"], ReadOnly: false),
        new("spec_change_list", "Cambios del sistema (spec-driven)",
            "Los cambios del sistema (docs/cambios, como OpenSpec), por estado: borrador, planificado, en curso, implementado, verificado (y con all, los archivados). De cada uno: servicios, requisitos, tareas hechas, escenarios con test y huecos. Un cambio puede tocar varios servicios o crear uno nuevo. Empieza por aquí.",
            new JsonObject { ["all"] = Bool("Incluir los archivados.") },
            [], ReadOnly: true),
        new("spec_change_get", "Un cambio, entero",
            "Un cambio por su id (\"CAM-03\"): resumen (requisitos con sus escenarios y si tienen test, comandos del diseño por servicio, tareas) y el Markdown de sus cuatro archivos: propuesta.md, requisitos.md, diseno.md y tareas.md (son del usuario: puedes editarlos con permiso).",
            new JsonObject { ["change"] = Text("Id del cambio: \"CAM-03\".") },
            ["change"], ReadOnly: true),
        new("spec_change_new", "Nuevo cambio",
            "Crea un cambio en docs/cambios/ID-slug/ con propuesta.md, requisitos.md (## R1 · título, **Servicio:**, CUANDO …, EL SISTEMA DEBE …, escenarios Gherkin), diseno.md (## Modelo con un ### por servicio y comandos de stratum; ### sistema para stratum new) y tareas.md. Vale con el sistema vacío. Pregunta al usuario lo que no sepas en vez de inventarlo.",
            new JsonObject
            {
                ["title"] = Text("Título: \"Reservar y pagar una pista\"."),
                ["services"] = Text("Servicios que toca, separados por comas (carpeta o nombre). Uno que no existe es uno que el cambio crea."),
                ["why"] = Text("Por qué (una frase)."),
            }, ["title"], ReadOnly: false),
        new("spec_change_plan", "Plan del modelo de un cambio",
            "Ejecuta los comandos de ## Modelo de diseno.md, cada uno en su servicio: sin apply, el plan (✔ ya en el modelo, + por aplicar); con apply, aplica los que faltan, añade a tareas.md (## Del plan) los archivos que hay que escribir y lo pasa a planificado. " + PlanNote,
            new JsonObject { ["change"] = Text("Id del cambio."), ["apply"] = Apply() },
            ["change"], ReadOnly: false),
        new("spec_change_build", "Comprobar que un cambio compila",
            "Compila los servicios que toca el cambio y los que escuchan sus eventos, con sus tests (úsalo después de aplicar el plan o de escribir código). Dice cada error con su archivo y su línea; si a una llamada le faltan datos nuevos que son opcionales, enseña cómo quedaría con null. Con tests, además los ejecuta. Con apply, escribe esos null en el código del usuario: enséñaselo antes y espera su visto bueno.",
            new JsonObject { ["change"] = Text("Id del cambio."), ["tests"] = new JsonObject { ["type"] = "boolean", ["description"] = "Pasa también los tests." }, ["apply"] = Apply() },
            ["change"], ReadOnly: false),
        new("architecture_rules", "Reglas de arquitectura",
            "Las reglas de arquitectura del sistema (stratum.rules.json), por qué se decidió cada una y lo que las rompe ahora. Léelas antes de proponer un diseño o escribir código. No las cambies ni añadas excepciones: es una decisión del usuario.",
            new JsonObject(), [], ReadOnly: true),
        new("system_check", "Veredicto del sistema",
            "Dice si el sistema está bien: el código generado es el de sus modelos, se cumplen las reglas de arquitectura, los contratos de eventos casan y cada requisito tiene su test. Con tests, además compila todos los servicios y los pasa (tarda). Úsalo al terminar un trabajo, y no digas que está listo si aquí no lo está.",
            new JsonObject { ["tests"] = new JsonObject { ["type"] = "boolean", ["description"] = "Compila y pasa los tests de todos los servicios." } },
            [], ReadOnly: true),
        new("adopt_system", "Un sistema existente que se ha leído",
            "Lo que Stratum leyó de un sistema .NET que no se hizo con él (el usuario lo lee con «stratum adopt <carpeta> --save» o en el Studio): servicios, API, entidades, eventos, llamadas, lo que no cuadra y lo que no ha entendido, con archivo y línea. Sin system, los que hay. Es solo lectura: no cambies nada en ese sistema.",
            new JsonObject { ["system"] = Text("Nombre del sistema leído. Sin él, la lista."), ["service"] = Text("El detalle de uno de sus servicios.") },
            [], ReadOnly: true),
        new("adopt_copy", "Copiar a Stratum un servicio de un sistema existente",
            "Cómo quedaría en Stratum un servicio de un sistema leído (adopt_system): entidades, API, lo que cambia y lo que habría que pasar a mano. Con apply lo crea como servicio nuevo del sistema de Stratum; en el original no se escribe nada." + PlanNote,
            new JsonObject
            {
                ["system"] = Text("Nombre del sistema leído."), ["service"] = Text("Servicio que se copia."), ["name"] = Text("Nombre en Stratum. Sin él, el suyo."),
                ["database"] = Enum("Base de datos. Sin ella, la del original si vale.", "postgres", "sqlserver", "mongodb"),
                ["broker"] = Enum("Por dónde van los eventos.", "kafka", "azureServiceBus"),
                ["architecture"] = Enum("Arquitectura.", "clean-ddd", "vertical-slice"), ["apply"] = Apply(),
            },
            ["system", "service"], ReadOnly: false),
        new("adopt_tasks", "Lo que falta por pasar a mano de una copia",
            "Las tareas de la copia de un servicio (adopt_copy): qué falta, dónde está su código en el original (archivo y línea; ábrelo si tienes acceso) y dónde iría en la copia. No escribas en el original ni en los *.g.cs. Las marca como hechas el usuario.",
            new JsonObject { ["system"] = Text("Nombre del sistema leído."), ["service"] = Text("Servicio copiado."), ["task"] = Text("Una tarea (T3).") },
            ["system", "service"], ReadOnly: true),
        new("adopt_suggest", "Proponer qué es una línea que Stratum no entendió",
            "Para las líneas que adopt_system da por no entendidas: di qué son, citando el archivo, la línea y el código tal como está escrito (Stratum comprueba que está). Se queda como propuesta tuya hasta que el usuario la acepte. Si el código no lo dice, no lo adivines: no propongas nada.",
            new JsonObject
            {
                ["system"] = Text("Nombre del sistema leído."),
                ["service"] = Text("Servicio al que pertenece la línea."),
                ["kind"] = Enum("Qué es: endpoint, publishes (publica un evento), listens (lo escucha), call (llama a otro servicio) o entity (un dato que guarda).", "endpoint", "publishes", "listens", "call", "entity"),
                ["name"] = Text("endpoint y call: «GET /orders/{id}». Evento o entidad: su nombre."),
                ["detail"] = Text("call: el servicio que responde. entity: sus datos, «Name:string, Total:decimal»."),
                ["file"] = Text("Archivo, relativo al sistema."),
                ["line"] = new JsonObject { ["type"] = "integer", ["description"] = "Línea." },
                ["code"] = Text("La línea citada, tal como está escrita."),
                ["why"] = Text("Por qué lo dices, en una frase."),
            },
            ["system", "service", "kind", "name", "file", "line", "code", "why"], ReadOnly: false) { Note = true },
        new("spec_change_undo", "Deshacer un cambio aplicado",
            "Deja el sistema como estaba antes de aplicar el cambio (solo en el equipo donde se aplicó, y si nada posterior depende de él). Sin apply, dice qué quitaría, qué archivos tienen código del usuario y por qué no se puede, si no se puede. Con código del usuario hace falta force: guarda una copia en la carpeta del cambio. Enséñale siempre el resultado sin apply y espera su visto bueno. Las bases de datos no se tocan. " + PlanNote,
            new JsonObject { ["change"] = Text("Id del cambio."), ["force"] = new JsonObject { ["type"] = "boolean", ["description"] = "Quita también los archivos con código del usuario, guardando una copia." }, ["apply"] = Apply() },
            ["change"], ReadOnly: false),
        new("spec_change_model", "El modelo que deja un cambio",
            "Ejecuta el diseño del cambio sobre una copia del sistema (no toca nada) y devuelve, en JSON, el stratum.json de cada servicio tal como queda (carpeta → definición), y los pasos que fallarían. Lo usa el modo cambio del Studio.",
            new JsonObject { ["change"] = Text("Id del cambio.") },
            ["change"], ReadOnly: true),
        new("spec_change_design", "Proponer el diseño de un cambio",
            "Propone pasos para ## Modelo de diseno.md (a partir de los requisitos del cambio) y los comprueba sobre una copia del sistema con todo el diseño: cada paso en palabras, ✓ o ✕ con su error. Sin apply no escribe nada; con apply, si ninguno falla, los añade al final del diseño (agrupados por servicio) y las decisiones y el porqué de cada paso a ## Decisiones. Nunca toca el sistema: se aplica con spec_change_plan. Los pasos que ya están en el diseño no se repiten.\n\n" + ChangeDesign.Reference + "\n\n" + PlanNote,
            new JsonObject
            {
                ["change"] = Text("Id del cambio."),
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["description"] = "Los pasos, en el orden en que se aplican.",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["service"] = Text("Carpeta del servicio al que va el paso (p. ej. payments). Vacío o \"sistema\": solo para stratum new."),
                            ["command"] = Text("El comando, una línea: stratum …"),
                            ["why"] = Text("Por qué: el requisito que lo pide (R1 · …) y para qué."),
                        },
                        ["required"] = new JsonArray("command"),
                    },
                },
                ["decisions"] = Text("Lo que el modelo no dice: qué hace cada handler, qué se descartó y por qué. Va a ## Decisiones."),
                ["apply"] = Apply(),
            },
            ["change", "steps"], ReadOnly: false),
        new("spec_change_analyze", "Coherencia de un cambio",
            "Comprueba el cambio sin IA: huecos por completar, requisitos sin escenario o sin servicio, escenarios sin test, servicios que no existen y que el diseño no crea, tareas que nombran un requisito que no está. Sin change, todos.",
            new JsonObject { ["change"] = Text("Id del cambio. Vacío: todos.") },
            [], ReadOnly: true),
        new("spec_change_check", "Verificar un cambio",
            "Qué escenarios del cambio tienen test ([Trait(\"Escenario\", \"CAM-03 · título\")]). Con run: true ejecuta sus tests en cada servicio y, si todos pasan y no quedan tareas ni huecos, lo marca verificado.",
            new JsonObject { ["change"] = Text("Id del cambio. Vacío: todos."), ["run"] = Bool("Ejecutar los tests (tarda lo que tarde compilar).") },
            [], ReadOnly: false),
        new("spec_change_task", "Marcar una tarea de un cambio",
            "Marca como hecha (o pendiente con undo) una tarea de tareas.md, por su texto exacto. Las de ## Del plan se dan por hechas solas cuando su archivo deja de ser el esqueleto.",
            new JsonObject { ["change"] = Text("Id del cambio."), ["task"] = Text("Texto de la tarea, tal cual."), ["undo"] = Bool("Dejarla pendiente.") },
            ["change", "task"], ReadOnly: false),
        new("spec_change_archive", "Archivar un cambio verificado",
            "Lleva los requisitos del cambio a la spec viva de cada servicio (docs/specs/servicio.md; uno con el mismo título sustituye al anterior) y mueve la carpeta a docs/cambios/archivo. Solo si está verificado.",
            new JsonObject { ["change"] = Text("Id del cambio.") },
            ["change"], ReadOnly: false),
        new("get_asyncapi", "AsyncAPI del sistema",
            "Especificación AsyncAPI 3.1 (YAML) de los eventos del sistema. Con \"save\": true la guarda en asyncapi.yaml en la carpeta del sistema.",
            new JsonObject { ["save"] = Bool("Guardar asyncapi.yaml en la carpeta del sistema.") }, [], ReadOnly: false),
        new("create_service", "Crear un servicio",
            "Crea un servicio .NET nuevo (minimal API, health checks, ProblemDetails, tests...). " + PlanNote,
            new JsonObject
            {
                ["name"] = Text("Nombre en PascalCase, p. ej. \"Orders\"."),
                ["architecture"] = Enum("vertical-slice (por defecto, simple) o clean-ddd (agregados, comandos, capas).", "vertical-slice", "clean-ddd"),
                ["kind"] = Enum("api (por defecto): servicio con la API de sus entidades. worker: sin API pública ni entidades; reacciona a eventos de otros servicios (subscribe), guarda réplicas (add_replica) y ejecuta tareas programadas (set_job); tiene base de datos para su inbox, outbox y réplicas.", "api", "worker"),
                ["database"] = Enum("Solo con kind worker: base de datos (postgres por defecto).", "postgres", "sqlserver", "mongodb"),
                ["folder"] = Text("Carpeta, relativa al sistema o absoluta (por defecto: el nombre en kebab-case). Si queda fuera del sistema se añade a stratum.workspace.json."),
                ["disable"] = Features("Features que NO quieres (todas activas por defecto salvo auth)."),
                ["enable"] = Features("Features a activar además de las de por defecto (p. ej. auth)."),
                ["apply"] = Apply(),
            }, ["name"], ReadOnly: false),
        new("import_openapi", "Importar una especificación OpenAPI",
            "Crea un servicio (o añade entidades a uno existente) desde una especificación OpenAPI 3.x o Swagger 2.0, en JSON o YAML: recursos CRUD → entidades, propiedades que apuntan a otro recurso → referencias, POST /x/{id}/accion → operaciones (clean-ddd). Informa de lo que no puede traducir y de los endpoints que hay que escribir a mano. " + PlanNote,
            new JsonObject
            {
                ["spec"] = Text("Ruta del fichero (relativa al sistema o absoluta), URL, o el contenido de la especificación."),
                ["service"] = Service("Servicio existente al que añadir las entidades. Sin él se crea un servicio nuevo."),
                ["name"] = Text("Nombre del servicio nuevo (por defecto, el título de la especificación)."),
                ["architecture"] = Enum("Para un servicio nuevo.", "vertical-slice", "clean-ddd"),
                ["folder"] = Text("Carpeta del servicio nuevo, relativa al sistema o absoluta."),
                ["apply"] = Apply(),
            }, ["spec"], ReadOnly: false),
        new("add_entity", "Añadir una entidad",
            "Añade una entidad con su CRUD, configuración de EF Core y tests. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Nombre en singular y PascalCase, p. ej. \"Product\"."),
                ["properties"] = Props(),
                ["plural"] = Text("Plural si no es el regular en inglés (Category → Categories ya lo hace solo)."),
                ["database"] = Enum("Solo para la primera entidad del servicio: decide su base de datos.", "postgres", "sqlserver", "mongodb"),
                ["apply"] = Apply(),
            }, ["service", "name", "properties"], ReadOnly: false),
        new("update_entity", "Cambiar una entidad",
            "Sustituye las propiedades de una entidad: las que no aparezcan se eliminan. Para renombrar sin perder datos usa \"renames\" (la migración tendrá RenameColumn). " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Entidad."),
                ["properties"] = Props(),
                ["renames"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Renombrados \"Viejo=Nuevo\" (el nuevo nombre debe estar en properties)." },
                ["apply"] = Apply(),
            }, ["service", "name", "properties"], ReadOnly: false),
        new("remove_entity", "Eliminar una entidad",
            "Elimina una entidad y su código generado. Los archivos del usuario se conservan salvo con deleteOwnFiles. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Entidad."),
                ["deleteOwnFiles"] = Bool("Borrar también los archivos del usuario de esa entidad (partial classes, endpoints propios)."),
                ["apply"] = Apply(),
            }, ["service", "name"], ReadOnly: false, Destructive: true),
        new("add_relation", "Relacionar dos entidades",
            "Añade a una entidad una referencia a otra del mismo servicio (clave ajena): 1–N por defecto (muchos Order para un Customer), 1–1 con oneToOne (índice único) o N–M con many (una lista de ids: Customer.TagIds, un cliente con varias etiquetas y una etiqueta en varios clientes). onDelete decide qué pasa al borrar el destino: restrict (por defecto, no deja borrarlo mientras se use), cascade (borra los dependientes; en N–M, lo quita de las listas) o setNull (solo con optional). El listado gana el filtro ?<propiedad>= (en N–M, ?tagId=). Necesita una migración después. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad que lleva la clave ajena, p. ej. Order."),
                ["target"] = Text("Entidad a la que apunta, p. ej. Customer."),
                ["property"] = Text("Nombre de la propiedad (por defecto <Destino>Id, p. ej. CustomerId)."),
                ["oneToOne"] = Bool("1–1: como mucho una entidad por cada destino."),
                ["many"] = Bool("N–M: una lista de ids del destino (por defecto la propiedad es <Destino>Ids)."),
                ["optional"] = Bool("La referencia admite null."),
                ["onDelete"] = Enum("Qué pasa al borrar el destino.", "restrict", "cascade", "setNull"),
                ["apply"] = Apply(),
            }, ["service", "entity", "target"], ReadOnly: false),
        new("update_relation", "Cambiar una relación",
            "Cambia una referencia existente: 1–1 o 1–N, opcional u obligatoria, y qué pasa al borrar el destino. Lo que no se indique se queda como está. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad."),
                ["property"] = Text("Propiedad de la referencia, p. ej. CustomerId."),
                ["oneToOne"] = Bool("true: 1–1; false: 1–N."),
                ["optional"] = Bool("true: admite null; false: obligatoria."),
                ["onDelete"] = Enum("Qué pasa al borrar el destino.", "restrict", "cascade", "setNull"),
                ["apply"] = Apply(),
            }, ["service", "entity", "property"], ReadOnly: false),
        new("add_composition", "Componer un tipo de elemento en una entidad",
            "Mete un tipo de elemento dentro de una entidad: un solo elemento (columnas en la misma tabla, OwnsOne), opcional o no, o una lista (tabla propia, OwnsMany). El tipo se crea antes con set_type. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad, p. ej. Customer."),
                ["property"] = Text("Propiedad, p. ej. Address."),
                ["type"] = Text("Tipo de elemento, p. ej. PostalAddress."),
                ["list"] = Bool("Una lista de elementos en lugar de uno."),
                ["optional"] = Bool("Un solo elemento que puede faltar (no vale para listas)."),
                ["apply"] = Apply(),
            }, ["service", "entity", "property", "type"], ReadOnly: false),
        new("remove_relation", "Quitar una relación o composición",
            "Quita de una entidad una referencia o un elemento compuesto (sus columnas o su tabla se borran en la migración). " + PlanNote,
            new JsonObject { ["service"] = Service(), ["entity"] = Text("Entidad."), ["property"] = Text("Propiedad."), ["apply"] = Apply() },
            ["service", "entity", "property"], ReadOnly: false, Destructive: true),
        new("set_rules", "Reglas de validación de una propiedad",
            "Valida una propiedad de una entidad (o un campo de un tipo de elemento). Textos: minLength, maxLength (también la longitud de la columna; por defecto 200), format (email, url, phone), pattern (expresión regular; requiere example, un valor válido que usan los tests y el .http). Números (int, long, decimal): min y max. La API responde 400 con el error por campo; en clean-ddd el dominio también lo comprueba. Lo que no se indique se queda como está; clear quita todas. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["owner"] = Text("Entidad o tipo de elemento, p. ej. Customer."),
                ["property"] = Text("Propiedad, p. ej. Email."),
                ["minLength"] = new JsonObject { ["type"] = "integer", ["description"] = "Textos: longitud mínima." },
                ["maxLength"] = new JsonObject { ["type"] = "integer", ["description"] = "Textos: longitud máxima (y de la columna)." },
                ["format"] = Enum("Textos: formato.", "email", "url", "phone", "none"),
                ["pattern"] = Text("Textos: expresión regular que debe cumplir el valor completo, p. ej. ^\\d{5}$."),
                ["example"] = Text("Textos: un valor válido (obligatorio con pattern)."),
                ["min"] = new JsonObject { ["type"] = "number", ["description"] = "Números: valor mínimo." },
                ["max"] = new JsonObject { ["type"] = "number", ["description"] = "Números: valor máximo." },
                ["unique"] = new JsonObject { ["type"] = "boolean", ["description"] = "Textos y enteros: no puede haber dos filas con el mismo valor (índice único; un email se guarda en minúsculas)." },
                ["requires"] = Text("Propiedad que apunta a una copia (réplica) de otro servicio: qué tiene que cumplir esa fila para poder elegirla, sobre los datos de la copia: \"Status = Active\", \"Status = Active|Trial\", \"Level >= 3 and Status != Blocked\". Se comprueba al crear, y al cambiar solo si cambia la referencia. \"none\" la quita."),
                ["requiresMessage"] = Text("Lo que lee el cliente si no la cumple, p. ej. \"El jugador no está activo: no puede reservar.\"."),
                ["clear"] = Bool("Quita todas las reglas de la propiedad."),
                ["apply"] = Apply(),
            }, ["service", "owner", "property"], ReadOnly: false),
        new("set_enum", "Crear o cambiar un enumerado",
            "Crea un enumerado del servicio (p. ej. OrderStatus: Draft, Confirmed, Shipped) o sustituye sus valores. Se usa como tipo de propiedad (\"Status:OrderStatus\"); se guarda como texto. Quitar un valor que ya esté en la base de datos rompe esas filas: el plan lo avisa. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Nombre en PascalCase, p. ej. OrderStatus."),
                ["values"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["minItems"] = 1, ["description"] = "Valores en PascalCase, en orden (el primero es el de por defecto)." },
                ["apply"] = Apply(),
            }, ["service", "name", "values"], ReadOnly: false),
        new("remove_enum", "Eliminar un enumerado",
            "Elimina un enumerado que no use ninguna propiedad. " + PlanNote,
            new JsonObject { ["service"] = Service(), ["name"] = Text("Enumerado."), ["apply"] = Apply() },
            ["service", "name"], ReadOnly: false, Destructive: true),
        new("set_type", "Crear o cambiar un tipo de elemento",
            "Crea un tipo de elemento para listas de objetos (p. ej. OrderItem: ProductId:guid, Quantity:int, UnitPrice:decimal) o sustituye sus propiedades (la lista completa). Se usa en una entidad como lista: \"Items:OrderItem[]\"; cada elemento se guarda en una tabla propia y la lista se reemplaza entera en el PUT. Sus propiedades: tipos básicos y enumerados (sin referencias ni listas). " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Nombre en PascalCase, p. ej. OrderItem."),
                ["properties"] = Text("Propiedades \"Nombre:tipo, ...\" (tipos básicos o enumerados; ? para opcional). Lista completa: las que falten se eliminan."),
                ["apply"] = Apply(),
            }, ["service", "name", "properties"], ReadOnly: false),
        new("remove_type", "Eliminar un tipo de elemento",
            "Elimina un tipo de elemento que no use ninguna lista. " + PlanNote,
            new JsonObject { ["service"] = Service(), ["name"] = Text("Tipo."), ["apply"] = Apply() },
            ["service", "name"], ReadOnly: false, Destructive: true),
        new("set_value_object", "Crear o cambiar un value object",
            "Crea un value object (p. ej. Money: Currency:string, Value:decimal) o sustituye sus campos (la lista completa). Es un valor sin identidad: un record igual por valor, válido desde su constructor (sus reglas: stratum rule set Money.Currency …; si no, 422) y que no cambia; su comportamiento y sus reglas propias van en ValueObjects/<Nombre>.cs, que es del usuario. Se usa en una entidad o en una operación como \"Price:Money\", \"Discount:Money?\" o \"Prices:Money[]\": sus columnas van en la tabla de la entidad (una lista, en una columna JSON). Con un solo campo (Email: \"Value:string\") es ese valor: una columna, y en la API y en los eventos solo el valor. Sus campos: tipos básicos y enumerados (sin referencias ni listas). " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Nombre en PascalCase, p. ej. Money o Email."),
                ["properties"] = Text("Campos \"Nombre:tipo, ...\" (tipos básicos o enumerados; ? para opcional). Lista completa: los que falten se eliminan."),
                ["apply"] = Apply(),
            }, ["service", "name", "properties"], ReadOnly: false),
        new("remove_value_object", "Eliminar un value object",
            "Elimina un value object que no use ninguna entidad ni operación (su archivo ValueObjects/<Nombre>.cs se borra si no se ha tocado). " + PlanNote,
            new JsonObject { ["service"] = Service(), ["name"] = Text("Value object."), ["apply"] = Apply() },
            ["service", "name"], ReadOnly: false, Destructive: true),
        new("add_operation", "Añadir una operación al agregado",
            "Operación de negocio de un agregado (solo clean-ddd), p. ej. Order.Confirm o Order.Cancel(Reason): genera el evento de dominio, el comando, su handler y POST /<entidades>/{id}/<operación>, y un archivo del usuario <Entidad>.<Operación>.cs donde va la regla. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad (agregado)."),
                ["name"] = Text("Verbo en PascalCase: Confirm, Cancel, Ship..."),
                ["parameters"] = Text("Datos que necesita, con el formato de properties (\"Reason:string, Amount:decimal?\"). Vacío si no necesita."),
                ["event"] = Text("Nombre del evento de dominio. Por defecto: entidad + pasado (OrderConfirmed)."),
                ["publish"] = Bool("Publicarla también como evento de integración propio para otros servicios (OrderShipped en orders.order-shipped), con los datos de la entidad y los parámetros. Requiere mensajería."),
                ["apply"] = Apply(),
            }, ["service", "entity", "name"], ReadOnly: false),
        new("set_lifecycle", "Ciclo de vida del agregado",
            "Máquina de estados de un agregado (solo clean-ddd): una propiedad enumerada es su estado (empieza en el primer valor del enumerado) y cada transición dice desde qué estados se puede hacer una operación y en cuál lo deja. Genera la comprobación (fuera de sus estados, DomainException → 422), el cambio de estado tras la operación, CanX, y que una actualización no cambie el estado; el backoffice solo ofrece las operaciones posibles. Sin transitions ni off, muestra el ciclo actual. Las operaciones tienen que existir (add_operation). " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad (agregado)."),
                ["state"] = Text("Propiedad enumerada que es el estado (p. ej. Status). Por defecto, la que ya tiene."),
                ["transitions"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Transiciones \"Operación: Origen, Origen -> Destino\" (Confirm: Draft -> Confirmed). Sustituyen a las que tenga." },
                ["off"] = Bool("Quitar el ciclo de vida."),
                ["apply"] = Apply(),
            }, ["service", "entity"], ReadOnly: false),
        new("set_audit", "Historial de cambios de una entidad",
            "Activa (o desactiva con off) el historial de una entidad: cada alta, cambio y baja guarda quién (el usuario autenticado), cuándo, la traza y cada campo antes y después, en la tabla audit_entries del servicio y en la misma transacción. Lo devuelve GET /api/v1/<entidades>/{id}/history y el backoffice lo muestra en el detalle. La primera vez hace falta una migración. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad."),
                ["off"] = Bool("Dejar de guardar su historial (lo guardado se queda)."),
                ["apply"] = Apply(),
            }, ["service", "entity"], ReadOnly: false),
        new("publish_operation", "Publicar una operación para otros servicios",
            "Publica (o deja de publicar) una operación del agregado como evento de integración propio (OrderShipped), que otros servicios pueden escuchar con subscribe. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad (agregado)."),
                ["name"] = Text("Operación."),
                ["publish"] = Bool("true para publicarla, false para dejar de publicarla."),
                ["apply"] = Apply(),
            }, ["service", "entity", "name", "publish"], ReadOnly: false),
        new("remove_operation", "Quitar una operación del agregado",
            "Quita una operación (su comando, endpoint y evento generados). El archivo del usuario con la regla se conserva. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad (agregado)."),
                ["name"] = Text("Operación."),
                ["apply"] = Apply(),
            }, ["service", "entity", "name"], ReadOnly: false),
        new("set_features", "Activar o desactivar features",
            "Activa o desactiva features en un servicio existente (observability, openApi, resilience, auth, tests, docker, ci, mcp: servidor MCP del propio servicio en /mcp). " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["enable"] = Features("Features a activar."),
                ["disable"] = Features("Features a desactivar."),
                ["apply"] = Apply(),
            }, ["service"], ReadOnly: false),
        new("set_messaging", "Mensajería del servicio",
            "Activa la mensajería entre servicios (outbox, inbox, reintentos, dead-letter) con un broker, o la quita con \"off\". Después hay que crear la migración (tablas msg_outbox/msg_inbox) y regenerar el AppHost. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["broker"] = Enum("kafka, azureServiceBus, inMemory (solo dentro del proceso) u off.", "kafka", "azureServiceBus", "inMemory", "off"),
                ["apply"] = Apply(),
            }, ["service", "broker"], ReadOnly: false),
        new("set_event_publishing", "Publicar eventos de entidades",
            "Hace que entidades publiquen <Entidad>Created/Updated/Deleted para otros servicios (o deja de hacerlo). El servicio necesita mensajería. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entities"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["minItems"] = 1, ["description"] = "Entidades." },
                ["publish"] = Bool("true para publicar, false para dejar de hacerlo."),
                ["apply"] = Apply(),
            }, ["service", "entities", "publish"], ReadOnly: false),
        new("subscribe", "Escuchar eventos de otro servicio",
            "El servicio escucha eventos de otro: copia el contrato y crea un handler que es del usuario (se ejecuta una vez por evento, con reintentos). " + PlanNote,
            new JsonObject
            {
                ["service"] = Service("Servicio que escucha."),
                ["publisher"] = Service("Servicio que publica."),
                ["event"] = Text("\"Order\" (Created, Updated y Deleted) o \"Order.Created\"."),
                ["apply"] = Apply(),
            }, ["service", "publisher", "event"], ReadOnly: false),
        new("add_replica", "Réplica de una entidad de otro servicio",
            "Crea en el servicio una copia local (tabla replica_<entidades>) de una entidad de otro servicio, al día con sus eventos Created, Updated y Deleted: un handler generado inserta, actualiza o borra la fila (un evento antiguo que llega tarde se ignora). Sirve para comprobar que existe o mostrar sus datos sin llamar al otro servicio. El publicador tiene que publicar los tres eventos; el servicio necesita base de datos (y se le activa la mensajería). Carga inicial: al arrancar con la réplica vacía, el servicio copia lo que ya existía leyendo la API del publicador (el AppHost generado le da la dirección; si pide iniciar sesión, con el Keycloak del sistema se identifica con un cliente suyo). Necesita una migración. Si ya hay una réplica de esa entidad, fields cambia los datos que copia. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service("Servicio que guarda la copia."),
                ["publisher"] = Service("Servicio dueño de la entidad."),
                ["entity"] = Text("Entidad del publicador, p. ej. Customer."),
                ["fields"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Datos que se copian (además del Id), p. ej. [\"Name\", \"Email\"]. Por defecto, todos los datos simples del evento." },
                ["apply"] = Apply(),
            }, ["service", "publisher", "entity"], ReadOnly: false),
        new("set_job", "Tarea programada",
            "Crea (o cambia el intervalo de) una tarea programada del servicio: una clase Jobs/<Nombre>Job.cs (tuya, se crea una vez) cuyo RunAsync se ejecuta en segundo plano cada intervalo, en su propio scope de inyección de dependencias; si falla se registra y la siguiente llega a su hora. En ejecución, Jobs:<Nombre>:Every y Jobs:<Nombre>:Enabled en appsettings. Vale para cualquier servicio, y es lo propio de un worker. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Nombre en PascalCase, p. ej. SendDigest (la clase es SendDigestJob)."),
                ["every"] = Text("Intervalo: 30s, 5m, 1h, 1d o combinados (1h30m). Mínimo 5s."),
                ["apply"] = Apply(),
            }, ["service", "name", "every"], ReadOnly: false),
        new("set_process", "Proceso entre servicios",
            "Crea (o cambia) un proceso de varios pasos con tiempos límite, normalmente entre servicios («reservar, pagar, confirmar; si no se paga en 15 minutos, cancelar»). Es de una entidad de un servicio clean-ddd con mensajería: empieza al crearla y lo mueven sus operaciones, las haga quien las haga. Con un evento delante, Stratum escribe el handler que hace la operación. Si el servicio ya tiene un handler tuyo que la hace, pon solo la operación. Deshacer es otra operación (publicada, para que los otros servicios deshagan lo suyo). El primero necesita una migración. Sustituye al que hubiera con ese nombre: da siempre todos los pasos. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service("Servicio de la entidad (el que coordina)."),
                ["name"] = Text("Nombre en PascalCase, p. ej. BookingPayment."),
                ["entity"] = Text("Entidad del proceso, p. ej. Booking."),
                ["starts"] = Text("Operación que lo empieza. Sin ella, empieza al crear la entidad."),
                ["steps"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Lo que espera, en orden: \"Payment: 15m -> Cancel(Reason=No se ha pagado a tiempo)\" (al acabarse el tiempo hace Cancel y se cancela; \" -> Otro\" al final para seguir en otro paso), \"Payment: 15m\" (se marca como atascado) o \"Payment\" (sin límite)." },
                ["moves"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Qué lo mueve: \"Payment: Confirm -> completed\", o con el evento que lo hace \"Payment: Payments.PaymentFailed / Cancel(Reason=Pago fallido: {Reason}) -> cancelled\". El destino es completed, cancelled u otro paso." },
                ["apply"] = Apply(),
            }, ["service", "name", "entity", "steps"], ReadOnly: false),
        new("list_access", "Permisos",
            "Quién puede hacer qué con cada entidad: roles, quién solo con lo suyo (y qué campo dice de quién es) y qué se ve sin iniciar sesión. También quién entra en el backoffice.",
            new JsonObject { ["service"] = Service("Un servicio; sin él, todo el sistema.") }, [], ReadOnly: true),
        new("set_access", "Permisos de una entidad",
            "Dice quién puede hacer una o varias acciones de una entidad; las demás se quedan como estén (la primera vez, cualquiera con sesión). El servicio lo comprueba antes de su código: 401, 403, y 404 para lo que es de otro. "
            + "Para que un rol pueda solo con lo suyo hay que decir de quién es cada una (owner). Activa la Autenticación si no estaba. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["entity"] = Text("Entidad, p. ej. Booking."),
                ["actions"] = Text("read, create, update, delete, una operación (Cancel) o all; varias separadas por comas. Vacío: solo cambia de quién es."),
                ["roles"] = Text("Roles que pueden con todas, separados por comas (employee); signed-in: cualquiera con sesión."),
                ["own"] = Text("Roles que pueden solo con las suyas (customer)."),
                ["public"] = new JsonObject { ["type"] = "boolean", ["description"] = "Sin iniciar sesión (solo read)." },
                ["owner"] = Text("El campo que dice de quién es: PlayerId.Email (el correo de su jugador), CustomerEmail o UserId."),
                ["off"] = new JsonObject { ["type"] = "boolean", ["description"] = "Quita los permisos de la entidad: cualquiera con sesión puede todo." },
                ["apply"] = Apply(),
            }, ["service", "entity"], ReadOnly: false),
        new("set_backoffice_roles", "Quién entra en el backoffice",
            "Los roles que entran en /backoffice/ (vacío: cualquiera con sesión). Necesita el gateway en modo BFF. " + PlanNote,
            new JsonObject { ["roles"] = Text("Roles separados por comas; vacío: cualquiera con sesión."), ["apply"] = Apply() }, [], ReadOnly: false),
        new("remove_process", "Quitar un proceso",
            "Quita el proceso, su código generado y las suscripciones que solo él usaba. Los que estén en marcha se quedan como estén. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Nombre del proceso."),
                ["apply"] = Apply(),
            }, ["service", "name"], ReadOnly: false, Destructive: true),
        new("running_processes", "Procesos en marcha",
            "Qué está esperando cada proceso y cuáles se han atascado, con lo que le ha pasado a cada uno. Se lo pregunta a los servicios arrancados en local (Development).",
            new JsonObject
            {
                ["service"] = Text("Solo los de este servicio."),
                ["stuck"] = Bool("Solo los atascados."),
                ["id"] = Text("Solo el de esta entidad (su identificador, o el principio)."),
            }, [], ReadOnly: true),
        new("remove_job", "Quitar una tarea programada",
            "Quita la tarea del registro; su archivo Jobs/<Nombre>Job.cs se queda salvo con delete_own_files. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["name"] = Text("Nombre de la tarea."),
                ["delete_own_files"] = new JsonObject { ["type"] = "boolean", ["description"] = "Borra también Jobs/<Nombre>Job.cs (tu código)." },
                ["apply"] = Apply(),
            }, ["service", "name"], ReadOnly: false, Destructive: true),
        new("remove_replica", "Quitar una réplica",
            "Quita la réplica (clase, tabla en el modelo y handler) y las suscripciones que solo ella usaba; tus handlers de esos eventos se quedan. Necesita una migración que borre la tabla. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["publisher"] = Text("Nombre del servicio publicador, p. ej. Customers."),
                ["entity"] = Text("Entidad, p. ej. Customer."),
                ["apply"] = Apply(),
            }, ["service", "publisher", "entity"], ReadOnly: false, Destructive: true),
        new("unsubscribe", "Dejar de escuchar eventos",
            "Quita una suscripción (el handler del usuario se conserva). " + PlanNote,
            new JsonObject
            {
                ["service"] = Service("Servicio que escucha."),
                ["publisher"] = Text("Nombre del servicio que publica, p. ej. \"Orders\"."),
                ["event"] = Text("\"Order\" o \"Order.Created\"."),
                ["apply"] = Apply(),
            }, ["service", "publisher", "event"], ReadOnly: false),
        new("sync_subscriptions", "Actualizar contratos copiados",
            "Vuelve a copiar los contratos de los eventos que escucha un servicio si los publicadores cambiaron sus datos. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["prune"] = Bool("Quitar las suscripciones a eventos que ya nadie publica."),
                ["apply"] = Apply(),
            }, ["service"], ReadOnly: false),
        new("review_migration", "Revisar la última migración",
            "Revisa la última migración de EF Core del servicio: convierte los renombrados en RenameColumn y avisa de lo que borra datos. " + PlanNote,
            new JsonObject { ["service"] = Service(), ["apply"] = Apply() }, ["service"], ReadOnly: false),
        new("generate_apphost", "Generar el AppHost de Aspire",
            "Genera o actualiza el AppHost de Aspire con todos los servicios, sus bases de datos y el broker (Kafka o emulador de Service Bus con topics y suscripciones). " + PlanNote,
            new JsonObject { ["name"] = Text("Nombre del sistema (AppHost <name>.AppHost). Por defecto el que ya tenga o el de la carpeta."), ["apply"] = Apply() },
            [], ReadOnly: false),
        new("set_deploy", "Destinos de despliegue del sistema",
            "Activa o desactiva dónde puede desplegarse el sistema con \"aspire deploy\": docker (Docker Compose en un servidor con Docker) o azure (Azure Container Apps, con Azure Database for PostgreSQL o Azure SQL y Service Bus). Se pueden tener los dos; entonces la variable STRATUM_DEPLOY elige al desplegar. Docker no admite Azure Service Bus. public_url (https://<nombre>, por ejemplo https://1-2-3-4.sslip.io) lo despliega en un servidor tuyo con Docker: Caddy con HTTPS (Let's Encrypt) delante del gateway, Keycloak en /auth y el resto de puertos cerrados; \"none\" la quita. monitoring (true/false) pone o quita Grafana en ese servidor (/grafana): métricas, logs y trazas de todos los servicios guardados 15 días. Sin apply muestra los destinos actuales. " + PlanNote,
            new JsonObject
            {
                ["add"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("docker", "azure") }, ["description"] = "Destinos que se activan." },
                ["remove"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("docker", "azure") }, ["description"] = "Destinos que se quitan." },
                ["public_url"] = Text("Dirección pública del servidor con Docker (https://<nombre>, sin ruta), o none para quitarla."),
                ["monitoring"] = new JsonObject { ["type"] = "boolean", ["description"] = "Grafana en el servidor (necesita public_url)." },
                ["backups"] = new JsonObject { ["type"] = "boolean", ["description"] = "Copias de seguridad de PostgreSQL y de los usuarios de Keycloak en el servidor: cada noche y antes de cada despliegue, comprobadas restaurándolas (necesita public_url)." },
                ["github"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("auto", "manual", "off"), ["description"] = "Desplegar en ese servidor desde GitHub (necesita docker y el sistema en un solo repositorio): auto (con cada cambio de main que pase los tests), manual (solo cuando el usuario lo pide) u off. Escribe el workflow; la llave SSH la guarda el usuario en GitHub: no se la pidas." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("set_gateway", "Gateway del sistema (BFF)",
            "Activa, cambia o quita el gateway único (YARP) delante de los servicios: la puerta del frontend. /api/v1/<entidades> llega al servicio que las tiene, /services/<servicio>/... a cualquier endpoint, y el resto es el frontend (wwwroot o su servidor de desarrollo). Modos: proxy (el frontend manda su propio token y el gateway lo pasa) o bff (el gateway inicia la sesión con OpenID Connect, guarda los tokens en su cookie y manda el access token a los servicios; el frontend usa /bff/login, /bff/logout, /bff/user y la cabecera X-CSRF). mode none lo quita del AppHost (la carpeta se conserva). Sin apply muestra el estado y las rutas. " + PlanNote,
            new JsonObject
            {
                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("proxy", "bff", "none"), ["description"] = "proxy, bff, o none para quitarlo." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("set_backoffice", "Backoffice del sistema",
            "Activa o quita el backoffice del sistema: una aplicación React + TypeScript + Vite (<Sistema>.Backoffice) generada de los stratum.json de los servicios y servida por el gateway en /backoffice/. Cada entidad tiene listado (paginado, con orden, búsqueda y filtros por referencia), detalle (con sus referencias como enlaces y pestañas con lo relacionado), formulario de alta y edición (con las mismas reglas que la API, selectores con búsqueda para las referencias, value objects y listas de elementos) y un botón por operación del agregado. Inicia sesión a través del gateway en modo BFF cuando hay proveedor de identidad (lo activa si hace falta). En aspire run, Aspire instala sus paquetes (npm) y arranca Vite; desplegado, npm run build lo deja en wwwroot/backoffice del gateway. Lo regenera stratum aspire; src/custom es del usuario. Sin apply muestra el estado. " + PlanNote,
            new JsonObject
            {
                ["on"] = new JsonObject { ["type"] = "boolean", ["description"] = "true: lo añade; false: lo quita del AppHost (la carpeta se conserva)." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("set_backoffice_entity", "Cómo se ve una entidad en el backoffice",
            "Cambia cómo muestra el backoffice una entidad (se guarda en su stratum.json, sección backoffice): display (la propiedad que nombra cada fila, p. ej. Number), columns (las columnas del listado, en orden; admite Id, CreatedAt, UpdatedAt), hidden (propiedades que no se muestran; solo opcionales), labels (\"Propiedad=Texto\"; con el nombre de la entidad o su plural, su título) y groups (secciones del formulario: \"Título: A, B; Otro: C\"). Una lista vacía (\"\") lo vuelve al valor por defecto; reset lo borra todo. Sin apply muestra cómo se ve ahora. " + PlanNote,
            new JsonObject
            {
                ["entity"] = Text("La entidad: Order, o servicio.Entidad si hay varias con ese nombre."),
                ["display"] = Text("Propiedad que nombra cada fila."),
                ["columns"] = Text("Columnas del listado: \"Number, CustomerId, Total\"."),
                ["hidden"] = Text("Propiedades ocultas: \"Notes\"."),
                ["labels"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Etiquetas \"Propiedad=Texto\" (Texto vacío: quita la etiqueta)." },
                ["groups"] = Text("Secciones del formulario: \"Datos: Number, CustomerId; Importes: Total\"."),
                ["reset"] = new JsonObject { ["type"] = "boolean", ["description"] = "Vuelve a mostrarla toda por defecto." },
                ["apply"] = Apply(),
            }, ["entity"], ReadOnly: false),
        new("set_monolith", "Monolito modular",
            "Ejecuta el sistema como un monolito modular (on) o como microservicios (off). En monolito, el gateway ejecuta cada servicio como un módulo de su proceso: cada uno con su propio Program (el código del usuario, sus migraciones) y su base de datos en el mismo servidor; los eventos van de un módulo a otro dentro del proceso (sin Kafka, con el outbox y el inbox de cada uno). Los servicios no cambian: se puede volver a microservicios cuando se quiera. Activa el gateway (proxy) si no lo había. Con extract / include (y el monolito ya activo) saca un solo servicio del monolito a su propio microservicio, con su base de datos, o lo vuelve a meter; si un servicio de fuera usa mensajería, los eventos de todos pasan por el broker del sistema. Sin apply muestra el estado. " + PlanNote,
            new JsonObject
            {
                ["on"] = new JsonObject { ["type"] = "boolean", ["description"] = "true: monolito modular; false: microservicios. Con extract / include se ignora (el monolito sigue activo)." },
                ["extract"] = new JsonObject { ["type"] = "string", ["description"] = "Servicio que sale del monolito y pasa a microservicio junto a él (con move_data: su esquema va de la base compartida a la suya)." },
                ["include"] = new JsonObject { ["type"] = "string", ["description"] = "Servicio de fuera que vuelve al monolito como módulo (con move_data: su esquema vuelve a la base compartida)." },
                ["move_data"] = new JsonObject { ["type"] = "boolean", ["description"] = "Lleva los datos: el esquema de cada servicio (PostgreSQL) pasa de su base propia a la compartida del monolito (on) o al revés (off), con su historial de migraciones. Lo que el destino tuviera en ese esquema se sustituye. Con el sistema parado." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("github_status", "Estado en GitHub",
            "Cómo está el sistema en GitHub (stratum github): por repositorio, la rama, los cambios sin subir, los commits por subir y por bajar y sus pull requests abiertos; por servicio, sus cambios y su último CI (con el enlace si falló). Necesita git y gh con sesión iniciada.",
            new JsonObject(), [], ReadOnly: true),
        new("github_repos", "Repositorios de la cuenta de GitHub",
            "Los repositorios de la cuenta de GitHub con la que gh tiene la sesión iniciada (o de una de sus organizaciones: owner), los más recientes primero: privado o público, vacío o no y su descripción. Para elegir uno con el que trabajar (stratum github link) o traerlo a otra carpeta (stratum github clone).",
            new JsonObject
            {
                ["owner"] = new JsonObject { ["type"] = "string", ["description"] = "Usuario u organización (por defecto, la cuenta con la sesión iniciada)." },
            }, [], ReadOnly: true),
        new("github_connect", "Trabajar con el repositorio que ya hay",
            "Si la carpeta del sistema (o la de algún servicio) ya es un repositorio con su remoto en GitHub, Stratum trabaja con él tal como está: lo anota en stratum.workspace.json y nada más (no crea repositorios, ni hace commits, ni sube, ni añade workflows). Sin apply muestra qué ha encontrado. " + PlanNote,
            new JsonObject { ["apply"] = Apply() }, [], ReadOnly: false),
        new("github_save", "Subir cambios a GitHub",
            "Sube los cambios del sistema a GitHub: en cada repositorio con cambios, una rama con su commit y su pull request (si tocan varios repositorios, los pull requests van enlazados), o directo a la rama actual (direct). El sistema tiene que trabajar ya con GitHub (github_connect si ya tiene repositorio, o stratum github publish). Sin apply muestra el estado. " + PlanNote,
            new JsonObject
            {
                ["message"] = new JsonObject { ["type"] = "string", ["description"] = "Qué se ha cambiado: el mensaje del commit y el título del pull request." },
                ["services"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Solo los cambios de estos servicios (por defecto, todos)." },
                ["direct"] = new JsonObject { ["type"] = "boolean", ["description"] = "Sin pull request: commit y push a la rama actual." },
                ["apply"] = Apply(),
            }, ["message"], ReadOnly: false),
        new("scenario_list", "Escenarios del sistema",
            "Los escenarios del sistema (scenarios/*.scenario.json): flujos de negocio de punta a punta que se ejecutan contra el sistema arrancado (aspire run). Cada uno con sus pasos y los problemas que tenga frente al modelo (un servicio, un topic o un usuario que no existe…). " + ScenarioFormat,
            [], [], ReadOnly: true),
        new("scenario_run", "Ejecutar escenarios",
            "Ejecuta escenarios contra el sistema arrancado (aspire run, en Development) y devuelve el resultado de cada paso: qué respondió la API, qué eventos se publicaron y quién los procesó, y por qué falla (un handler que hace dead-letter, un servicio parado, un campo distinto…), con el trace id de cada ejecución para verlo en las trazas. Hace peticiones de verdad: crea datos en las bases de datos locales. Sin apply solo comprueba los escenarios frente al modelo. " + PlanNote,
            new JsonObject
            {
                ["names"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Los escenarios (su id o su nombre); por defecto, todos." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("scenario_write", "Escribir un escenario",
            "Crea o reemplaza scenarios/<id>.scenario.json (el id sale del nombre) con el JSON que se le pasa, y lo comprueba frente al modelo del sistema. Sin apply solo lo comprueba. " + ScenarioFormat + " " + PlanNote,
            new JsonObject
            {
                ["name"] = Text("Nombre del escenario (\"Pedido pagado\") o su id (pedido-pagado)."),
                ["content"] = Text("El escenario completo, en JSON: { \"name\": …, \"description\": …, \"steps\": [ … ] }."),
                ["apply"] = Apply(),
            }, ["name", "content"], ReadOnly: false),
        new("set_identity", "Proveedor de identidad local",
            "Añade o quita Keycloak al AppHost, solo para aspire run: un realm del sistema (cliente del gateway BFF, cliente público para un frontend, audiencia de cada servicio y el usuario demo / demo) y la configuración ya puesta en el gateway BFF (Gateway:Oidc) y en los servicios con Autenticación (Auth:Authority). El archivo del realm es del usuario; Stratum solo mantiene sus audiencias. Desplegado en un servidor propio (set_deploy con public_url) Keycloak va con el sistema en /auth; en otro sitio se configura el proveedor real. Sin apply muestra el estado. " + PlanNote,
            new JsonObject
            {
                ["provider"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("keycloak", "none"), ["description"] = "keycloak, o none para quitarlo." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("set_web", "Web pública del sistema",
            "Crea o quita la web pública del sistema (<Sistema>.Web): se diseña con Lienzo, un editor visual aparte, y la sirve el gateway en /. Stratum le da los datos de los servicios (diseno/datos.json: entidades, reglas, operaciones y permisos) y la mantiene al día. Lienzo tiene su propio servidor MCP para diseñar las páginas; aquí no se diseñan, y no hay que editar a mano <Sistema>.Web/Lienzo ni datos.json. Necesita Lienzo instalado (dotnet tool update -g Lienzo.Cli). Sin apply muestra el estado. " + PlanNote,
            new JsonObject
            {
                ["on"] = new JsonObject { ["type"] = "boolean", ["description"] = "true: la crea; false: la quita del sistema (la carpeta se conserva)." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("web_pages", "Páginas de la web",
            "Dice qué páginas tiene la web pública, qué le falta a cada una y cuáles propone Stratum según los permisos de los servicios (lo que ve cualquiera y lo que cada cliente hace con lo suyo). Con add hace las páginas: lista, página de cada elemento y formulario de crear, enlazadas en el menú y con nombres en español, que guarda como etiquetas de cada entidad en su stratum.json. Para corregir esos nombres, set_backoffice_entity con labels. " + PlanNote,
            new JsonObject
            {
                ["add"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Las entidades cuyas páginas se hacen; vacío: todas las propuestas. Sin add solo informa." },
                ["home_title"] = Text("Título de la portada: qué ofrece, en una frase."),
                ["home_text"] = Text("Texto de la portada, en una o dos frases."),
                ["keep_names"] = new JsonObject { ["type"] = "boolean", ["description"] = "true: no propone nombres en español; deja los que hay." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("set_registration", "Registro de clientes",
            "Abre o cierra el registro en el Keycloak del sistema: cada cliente crea su cuenta, confirma su correo y recibe un rol que solo ve lo suyo. No se abre mientras haya entidades sin permisos, ni con un rol que pueda con lo de todos. En el servidor sigue cerrado hasta que el usuario configure el correo de salida en la consola de Keycloak. Sin apply muestra el estado. " + PlanNote,
            new JsonObject
            {
                ["open"] = new JsonObject { ["type"] = "boolean", ["description"] = "true: lo abre; false: lo cierra." },
                ["role"] = Text("El rol de quien se registra (cliente). Hace falta solo si los permisos tienen varios que solo ven lo suyo."),
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("databases", "Bases de datos del sistema",
            "Lista las bases de datos de los contenedores de Postgres y SQL Server del sistema (Docker o Podman), con su tamaño y el servicio que la usa; las que no usa ningún servicio (de uno eliminado) se pueden borrar con drop (y apply). Las de servicios vivos no se borran aquí. " + PlanNote,
            new JsonObject
            {
                ["drop"] = new JsonObject { ["type"] = "string", ["description"] = "Nombre de la base de datos a borrar (solo si no la usa ningún servicio)." },
                ["apply"] = Apply(),
            }, [], ReadOnly: false),
        new("remove_service", "Eliminar un servicio",
            "Elimina un servicio y lo que cuelga de él: suscripciones de otros servicios, AppHost, stratum.workspace.json y su carpeta (salvo keepFiles). Con dropDatabase borra también su base de datos del contenedor del servidor (Docker o Podman; el servidor y las demás bases de datos se quedan). Irreversible fuera de git. " + PlanNote,
            new JsonObject
            {
                ["service"] = Service(),
                ["keepFiles"] = Bool("Conservar la carpeta del servicio en disco."),
                ["dropDatabase"] = Bool("Borrar también su base de datos (DROP DATABASE en el contenedor de PostgreSQL o SQL Server). Irreversible."),
                ["apply"] = Apply(),
            }, ["service"], ReadOnly: false, Destructive: true),
    ];

    public static bool Exists(string name) => All.Any(t => t.Name == name);

    public static JsonArray Definitions() => new([.. All.Select(t => (JsonNode)new JsonObject
    {
        ["name"] = t.Name,
        ["title"] = t.Title,
        ["description"] = t.Description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = t.Properties.DeepClone(),
            ["required"] = new JsonArray([.. t.Required.Select(r => (JsonNode)r)]),
            ["additionalProperties"] = false,
        },
        ["annotations"] = new JsonObject
        {
            ["title"] = t.Title,
            ["readOnlyHint"] = t.ReadOnly,
            ["destructiveHint"] = t.Destructive,
            ["idempotentHint"] = t.ReadOnly,
            ["openWorldHint"] = false,
        },
        ["_meta"] = new JsonObject { ["stratum/note"] = t.Note },
    })]);

    public ToolOutcome Call(string name, JsonObject args)
    {
        var apply = args["apply"]?.GetValue<bool>() ?? false;
        return name switch
        {
            "list_services" => ListServices(),
            "get_service" => new(File.ReadAllText(ServiceGenerator.FindDefinition(Folder(args, "service"))!)),
            "event_map" => EventMapOutcome(),
            "check_event_contracts" => EventContractsOutcome(),
            "resolve_merge" => ResolveMerge(args, apply),
            "verify_generated" => VerifyGenerated(),
            "change_plan" => ChangePlan(args),
            "set_owners" => SetOwners(args, apply),
            "story_list" => Run(["story", "list", "--path", string.IsNullOrWhiteSpace(args["service"]?.GetValue<string>()) ? root : Folder(args, "service")]),
            "story_get" => StoryGet(Str(args, "story")),
            "story_new" => Run(["story", "new", Str(args, "title"), "--path", Folder(args, "service"),
                .. Optional(args, "as", "--as"), .. Optional(args, "want", "--want"), .. Optional(args, "so", "--so")]),
            "story_plan" => Run(["story", "plan", Str(args, "story"), "--path", root, .. (apply ? new[] { "--apply" } : [])]),
            "story_check" => StoryCheck(args),
            "story_status" => Run(["story", "status", Str(args, "story"), Str(args, "status"), "--path", root]),
            "spec_change_list" => Run(["change", "list", "--path", root, .. Flag(args, "all", "--all")]),
            "spec_change_get" => SpecChangeGet(Str(args, "change")),
            "spec_change_model" => SpecChangeModel(Str(args, "change")),
            "spec_change_design" => SpecChangeDesign(Str(args, "change"), args["steps"], args["decisions"]?.GetValue<string>(), apply),
            "spec_change_new" => Run(["change", "new", Str(args, "title"), "--path", root,
                .. Optional(args, "services", "--services"), .. Optional(args, "why", "--why")]),
            "spec_change_plan" => Run(["change", "plan", Str(args, "change"), "--path", root, .. (apply ? new[] { "--apply" } : [])]),
            "architecture_rules" => Answer(["rules", "--path", root]),
            "system_check" => Answer(["check", "--path", root, .. Flag(args, "tests", "--test")]),
            "adopt_system" => Answer([.. (string.IsNullOrWhiteSpace(args["system"]?.GetValue<string>()) ? ["adopt", "list"] : new[] { "adopt", "show", Str(args, "system"), "--no-code" }), .. Optional(args, "service", "--service"), "--path", root]),
            "adopt_suggest" => AdoptSuggest(args),
            "adopt_copy" => Answer(["adopt", "copy", Str(args, "system"), Str(args, "service"), .. Optional(args, "name", "--name"), .. Optional(args, "database", "--db"), .. Optional(args, "broker", "--broker"),
                .. Optional(args, "architecture", "--architecture"), .. (apply ? new[] { "--apply" } : []), .. (packageSource is null ? [] : new[] { "--package-source", packageSource }), "--path", root]),
            "adopt_tasks" => Answer(["adopt", "tasks", Str(args, "system"), Str(args, "service"), .. Optional(args, "task", "--task"), "--no-code", "--path", root]),
            "spec_change_build" => Answer(["change", "build", Str(args, "change"), "--path", root, .. Flag(args, "tests", "--test"), .. (apply ? new[] { "--fix" } : [])]),
            "spec_change_undo" => Answer(["change", "undo", Str(args, "change"), "--path", root, .. Flag(args, "force", "--force"), .. (apply ? new[] { "--apply" } : [])]),
            "spec_change_analyze" => Answer(["change", "analyze", .. Positional(args, "change"), "--path", root]),
            "spec_change_check" => Answer(["change", "check", .. Positional(args, "change"), "--path", root, .. Flag(args, "run", "--run")]),
            "spec_change_task" => Run(["change", "task", Str(args, "change"), Str(args, "task"), "--path", root, .. Flag(args, "undo", "--undo")]),
            "spec_change_archive" => Run(["change", "archive", Str(args, "change"), "--path", root]),
            "get_asyncapi" => AsyncApi(args["save"]?.GetValue<bool>() ?? false),
            "get_specification" => Specification(args),
            "generate_docs" => Cli(apply, ["spec", "--path", string.IsNullOrWhiteSpace(args["service"]?.GetValue<string>()) ? root : Folder(args, "service")]),
            "create_service" => CreateService(args, apply),
            "add_entity" => Cli(apply, ["add", "entity", Str(args, "name"), "--props", Str(args, "properties"), "--path", Folder(args, "service"),
                .. Optional(args, "plural", "--plural"), .. Optional(args, "database", "--db")]),
            "update_entity" => Cli(apply, ["entity", "update", Str(args, "name"), "--props", Str(args, "properties"), "--path", Folder(args, "service"),
                .. (args["renames"] as JsonArray ?? []).SelectMany(r => new[] { "--rename", r!.GetValue<string>() })]),
            "remove_entity" => Cli(apply, ["entity", "remove", Str(args, "name"), "--path", Folder(args, "service"),
                .. Flag(args, "deleteOwnFiles", "--delete-own-files")]),
            "import_openapi" => ImportOpenApi(args, apply),
            "add_relation" => Cli(apply, ["relation", "add", Optional(args, "property", "") is [_, var property] ? $"{Str(args, "entity")}.{property}" : Str(args, "entity"),
                Str(args, "target"), "--path", Folder(args, "service"), .. Flag(args, "oneToOne", "--one-to-one"), .. Flag(args, "many", "--many"), .. Flag(args, "optional", "--optional"),
                .. Optional(args, "onDelete", "--on-delete")]),
            "update_relation" => Cli(apply, ["relation", "update", $"{Str(args, "entity")}.{Str(args, "property")}", "--path", Folder(args, "service"),
                .. Choice(args, "oneToOne", "--one-to-one", "--one-to-many"), .. Choice(args, "optional", "--optional", "--required"),
                .. Optional(args, "onDelete", "--on-delete")]),
            "add_composition" => Cli(apply, ["relation", "compose", $"{Str(args, "entity")}.{Str(args, "property")}", Str(args, "type"),
                "--path", Folder(args, "service"), .. Flag(args, "list", "--list"), .. Flag(args, "optional", "--optional")]),
            "remove_relation" => Cli(apply, ["relation", "remove", $"{Str(args, "entity")}.{Str(args, "property")}", "--path", Folder(args, "service")]),
            "set_rules" => args["clear"]?.GetValue<bool>() == true
                ? Cli(apply, ["rule", "clear", $"{Str(args, "owner")}.{Str(args, "property")}", "--path", Folder(args, "service")])
                : Cli(apply, ["rule", "set", $"{Str(args, "owner")}.{Str(args, "property")}", "--path", Folder(args, "service"),
                    .. args["unique"] is JsonValue u && u.TryGetValue<bool>(out var one) ? new[] { one ? "--unique" : "--no-unique" } : [], .. Number(args, "minLength", "--min-length"), .. Number(args, "maxLength", "--max-length"), .. Optional(args, "format", "--format"),
                    .. Optional(args, "pattern", "--pattern"), .. Optional(args, "example", "--example"), .. Number(args, "min", "--min"), .. Number(args, "max", "--max"),
                    .. Optional(args, "requires", "--requires"), .. Optional(args, "requiresMessage", "--requires-message")]),
            "set_enum" => SetEnum(args, apply),
            "remove_enum" => Cli(apply, ["enum", "remove", Str(args, "name"), "--path", Folder(args, "service")]),
            "set_type" => SetType(args, apply),
            "set_value_object" => SetType(args, apply, valueObject: true),
            "remove_value_object" => Cli(apply, ["valueobject", "remove", Str(args, "name"), "--path", Folder(args, "service")]),
            "remove_type" => Cli(apply, ["type", "remove", Str(args, "name"), "--path", Folder(args, "service")]),
            "set_lifecycle" => SetLifecycle(args, apply),
            "set_audit" => Cli(apply, ["entity", "audit", Str(args, "entity"), "--path", Folder(args, "service"), .. Flag(args, "off", "--off")]),
            "add_operation" => Cli(apply, ["entity", "operation", "add", Str(args, "entity"), Str(args, "name"), "--path", Folder(args, "service"),
                .. Optional(args, "parameters", "--params"), .. Optional(args, "event", "--event"), .. Flag(args, "publish", "--publish")]),
            "publish_operation" => Cli(apply, ["entity", "operation", "publish", Str(args, "entity"), Str(args, "name"), "--path", Folder(args, "service"),
                .. (Bool(args, "publish") ? Array.Empty<string>() : ["--off"])]),
            "remove_operation" => Cli(apply, ["entity", "operation", "remove", Str(args, "entity"), Str(args, "name"), "--path", Folder(args, "service")]),
            "set_features" => SetFeatures(args, apply),
            "set_messaging" => Str(args, "broker") == "off"
                ? Cli(apply, ["messaging", "off", "--path", Folder(args, "service")])
                : Cli(apply, ["messaging", "on", "--broker", Str(args, "broker"), "--path", Folder(args, "service")]),
            "set_event_publishing" => Cli(apply, ["events", Bool(args, "publish") ? "on" : "off",
                .. (args["entities"] as JsonArray ?? []).Select(e => e!.GetValue<string>()), "--path", Folder(args, "service")]),
            "subscribe" => Cli(apply, ["subscribe", Folder(args, "publisher"), Str(args, "event"), "--path", Folder(args, "service")]),
            "unsubscribe" => Cli(apply, ["unsubscribe", Str(args, "publisher"), Str(args, "event"), "--path", Folder(args, "service")]),
            "add_replica" => AddReplica(args, apply),
            "remove_replica" => Cli(apply, ["replica", "remove", $"{Str(args, "publisher")}.{Str(args, "entity")}", "--path", Folder(args, "service")]),
            "set_job" => Cli(apply, ["job", "add", Str(args, "name"), "--every", Str(args, "every"), "--path", Folder(args, "service")]),
            "set_process" => Cli(apply, ["process", "set", Str(args, "name"), "--entity", Str(args, "entity"), "--path", Folder(args, "service"), .. Optional(args, "starts", "--starts"),
                .. Each(args, "steps", "--step"), .. Each(args, "moves", "--on")]),
            "list_access" => Run(["access", "list", "--path", args["service"] is null ? root : Folder(args, "service")]),
            "set_access" => SetAccess(args, apply),
            "set_backoffice_roles" => apply
                ? Run(["access", "backoffice", args["roles"]?.GetValue<string>() is { Length: > 0 } entering ? entering : "off", "--path", root])
                : new ToolOutcome($"(Plan: no se ha escrito nada. En el backoffice entraría {(args["roles"]?.GetValue<string>() is { Length: > 0 } wanted ? "solo " + wanted : "cualquiera con sesión")}. Repite con \"apply\": true.)"),
            "remove_process" => Cli(apply, ["process", "remove", Str(args, "name"), "--path", Folder(args, "service")]),
            "running_processes" => Run(["process", "running", "--path", root, .. Optional(args, "service", "--service"), .. Optional(args, "id", "--id"), .. Flag(args, "stuck", "--stuck")]),
            "remove_job" => Cli(apply, ["job", "remove", Str(args, "name"), "--path", Folder(args, "service"), .. args["delete_own_files"]?.GetValue<bool>() == true ? new[] { "--delete-own-files" } : []]),
            "sync_subscriptions" => Cli(apply, ["subscribe", "--sync", .. Flag(args, "prune", "--prune"), "--path", Folder(args, "service")]),
            "review_migration" => Cli(apply, ["migration", "review", "--path", Folder(args, "service")]),
            "generate_apphost" => AppHost(args, apply),
            "set_deploy" => SetDeploy(args, apply),
            "set_gateway" => SetGateway(args, apply),
            "set_monolith" => SetMonolith(args, apply),
            "set_backoffice" => SetBackoffice(args, apply),
            "set_backoffice_entity" => SetBackofficeEntity(args, apply),
            "set_web" => Switch(args, "on", apply, ["web"], [], "Se crearía la web (y el gateway, si no lo hay)", "Se quitaría la web del sistema (la carpeta se conserva)"),
            "web_pages" => WebPagesTool(args, apply),
            "set_registration" => Switch(args, "open", apply, ["identity", "registration"], Optional(args, "role", "--role"), "Se abriría el registro de clientes", "Se cerraría el registro de clientes"),
            "github_status" => Run(["github", "status", "--path", root]),
            "github_repos" => Run(["github", "repos", .. args["owner"] is JsonValue who && who.GetValue<string>() is { Length: > 0 } login ? new[] { "--owner", login } : []]),
            "github_connect" => apply
                ? Run(["github", "connect", "--path", root])
                : new ToolOutcome(Run(["github", "detect", "--path", root]).Text + "\n\n(Plan: no se ha anotado nada. Repite con \"apply\": true para trabajar con eso.)"),
            "github_save" => apply
                ? Run(["github", "save", Str(args, "message"), .. Flag(args, "direct", "--direct"),
                    .. args["services"] is JsonArray services && services.Count > 0 ? new[] { "--services", string.Join(",", services.Select(n => n!.GetValue<string>())) } : [],
                    "--path", root])
                : new ToolOutcome(Run(["github", "status", "--path", root]).Text + "\n\n(Plan: no se ha subido nada. Repite con \"apply\": true para subirlo.)"),
            "scenario_list" => Scenarios(["list"]),
            "scenario_run" => Scenarios([apply ? "run" : "check",
                .. args["names"] is JsonArray chosen ? chosen.Select(n => n!.GetValue<string>()) : []], plan: !apply),
            "scenario_write" => WriteScenario(args, apply),
            "set_identity" => SetIdentity(args, apply),
            "databases" => Databases(args, apply),
            "remove_service" => RemoveService(args, apply),
            _ => throw new StratumException($"Herramienta desconocida '{name}'."),
        };
    }

    internal const string ScenarioFormat =
        "Formato: { \"name\", \"description\", \"steps\": [ … ] }, un paso por objeto: " +
        "{ \"request\": \"POST orders /api/v1/orders\" (MÉTODO servicio|gateway ruta), \"body\", \"headers\", \"as\": usuario del realm de Keycloak, \"expect\": 201 (por defecto 2xx), \"response\": cuerpo esperado (basta un subconjunto), \"capture\": { \"orderId\": \"$.id\" } }; " +
        "{ \"publish\": topic, \"from\"?, \"payload\" } (un evento de prueba); " +
        "{ \"event\": topic o clase, \"payload\"? (subconjunto), \"handledBy\": [servicios] (por defecto, los que lo escuchan), \"within\": \"10s\" }; " +
        "{ \"noEvent\": topic, \"within\": \"5s\" }; { \"wait\": \"2s\" }. " +
        "Variables {{nombre}} de capture, y {{$guid}}, {{$now}}, {{$today}}, {{$run}}, {{$random}}. Un valor que es solo \"{{x}}\" conserva su tipo.";

    /// <summary>"stratum scenario …" whose exit code says whether they pass: the text is the answer either way.</summary>
    private ToolOutcome Scenarios(string[] args, bool plan = false)
    {
        var output = new StringWriter();
        var code = global::Stratum.Cli.Cli.Run(["scenario", .. args, "--path", root], output);
        var text = output.ToString().TrimEnd();
        if (code != 0 && text.Length == 0)
        {
            throw new StratumException("stratum scenario ha fallado.");
        }

        return new(plan ? text + "\n\n(Plan: solo se han comprobado. Repite con \"apply\": true para ejecutarlos contra el sistema arrancado.)" : text);
    }

    /// <summary>scenario_write: checks the JSON against the system; with apply, writes it.</summary>
    private ToolOutcome WriteScenario(JsonObject args, bool apply)
    {
        var id = Stratum.Core.Scenarios.ScenarioFiles.IdOf(Str(args, "name"));
        var content = args["content"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var text) => text,
            JsonObject o => o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            _ => throw new StratumException("Falta el argumento \"content\"."),
        };
        var (scenario, problems) = Stratum.Core.Scenarios.ScenarioFiles.Parse(id, content, Stratum.Core.Scenarios.ScenarioSystem.Of(root));
        var file = $"{Stratum.Core.Scenarios.ScenarioFiles.Folder}/{id}{Stratum.Core.Scenarios.ScenarioFiles.Extension}";
        var exists = File.Exists(Stratum.Core.Scenarios.ScenarioFiles.PathOf(root, id));
        var check = problems.Count == 0
            ? $"✔ {scenario?.Name ?? id}: {scenario?.Steps.Count ?? 0} paso(s), sin problemas."
            : $"✕ {problems.Count} problema(s):\n" + string.Join("\n", problems.Select(p => "  " + p));
        if (!apply)
        {
            return new($"{(exists ? "Reemplazaría" : "Crearía")} {file}.\n{check}\n\n(Plan: no se ha escrito nada. Repite con \"apply\": true para escribirlo.)");
        }

        Stratum.Core.Scenarios.ScenarioFiles.Save(root, id, content);
        return new($"✔ {(exists ? "Reemplazado" : "Creado")} {file}.\n{check}\nPara ejecutarlo (con el sistema arrancado): scenario_run con names [\"{id}\"] y apply.");
    }

    /// <summary>add_replica: adds it, or changes its fields when the service has one of that entity already.</summary>
    private ToolOutcome AddReplica(JsonObject args, bool apply)
    {
        var directory = Folder(args, "service");
        var entity = Str(args, "entity");
        var fields = args["fields"] is JsonArray list ? string.Join(", ", list.Select(f => f!.GetValue<string>())) : null;
        var exists = (ServicePlanner.Load(directory).Replicas ?? []).Any(r => r.Entity.Equals(entity, StringComparison.OrdinalIgnoreCase));
        return Cli(apply, ["replica", exists ? "fields" : "add", Folder(args, "publisher"), entity, "--path", directory,
            .. fields is null ? Array.Empty<string>() : ["--fields", fields]]);
    }

    /// <summary>The specification (generated now from the model, so it's never stale) or one user story.</summary>
    private ToolOutcome Specification(JsonObject args)
    {
        if (string.IsNullOrWhiteSpace(args["service"]?.GetValue<string>()))
        {
            var services = AspireGenerator.Discover(root);
            return new(SpecGenerator.ForSystem(AspireGenerator.DefaultSystemName(root), [.. services.Select(s => (s.RelativeDirectory, s.Definition))]).Content);
        }

        var directory = Folder(args, "service");
        var files = SpecGenerator.ForService(directory, ServicePlanner.Load(directory));
        if (args["story"]?.GetValue<string>() is { Length: > 0 } story)
        {
            var file = files.FirstOrDefault(f => Path.GetFileName(f.Path).StartsWith(story.Trim() + "-", StringComparison.OrdinalIgnoreCase))
                ?? throw new StratumException($"No hay ninguna historia {story}. Las del servicio: {string.Join(", ", files.Where(f => f.Path.StartsWith(SpecGenerator.StoriesFolder, StringComparison.Ordinal)).Select(f => Path.GetFileNameWithoutExtension(f.Path)))}.");
            var onDisk = Path.Combine(directory, file.Path);
            return new(File.Exists(onDisk) ? File.ReadAllText(onDisk) : file.Content + "\n\n(Aún no está en disco: generate_docs la crea.)");
        }

        var text = new StringBuilder(files[0].Content);
        text.AppendLine();
        text.AppendLine("## Historias de usuario");
        text.AppendLine();
        foreach (var file in files.Where(f => f.Path.StartsWith(SpecGenerator.StoriesFolder, StringComparison.Ordinal)))
        {
            var exists = File.Exists(Path.Combine(directory, file.Path));
            text.AppendLine($"- {file.Path}{(exists ? string.Empty : " (aún no está en disco)")}");
        }

        var context = Path.Combine(directory, SpecGenerator.ContextPath);
        if (File.Exists(context))
        {
            text.AppendLine();
            text.AppendLine(File.ReadAllText(context));
        }

        return new(text.ToString());
    }

    private ToolOutcome ListServices()
    {
        var services = AspireGenerator.Discover(root);
        var list = new JsonArray();
        var text = new StringBuilder();
        if (services.Count == 0)
        {
            text.AppendLine($"No hay servicios Stratum en {root}. Crea uno con create_service.");
        }

        foreach (var service in services)
        {
            var d = service.Definition;
            var features = FeatureSet.Names.Where(d.Features.IsEnabled).ToList();
            var entities = d.Entities.Select(e => new JsonObject
            {
                ["name"] = e.Name,
                ["plural"] = e.Plural,
                ["properties"] = PropertyTypes.Spec(e.Properties),
                ["publishesEvents"] = e.Publishes,
                ["operations"] = new JsonArray([.. (e.Operations ?? []).Select(o => (JsonNode)$"{o.Name}({PropertyTypes.Spec(o.Parameters)}) → {o.Event}")]),
                ["editable"] = e.IsEditable,
            }).ToList();
            var subscriptions = (d.Subscriptions ?? []).Select(s => s.Topic).ToList();
            list.Add(new JsonObject
            {
                ["name"] = d.Service.Name,
                ["folder"] = Path.GetFullPath(Path.Combine(root, service.RelativeDirectory)),
                ["architecture"] = d.Architecture,
                ["kind"] = d.Kind ?? ServiceKinds.Api,
                ["jobs"] = new JsonArray([.. (d.Jobs ?? []).Select(j => (JsonNode)$"{j.Name} cada {j.Every}")]),
                ["processes"] = new JsonArray([.. (d.Processes ?? []).Select(p => (JsonNode)$"{p.Name} ({p.Entity}): {string.Join("; ", p.Steps.Select(Flows.Format))}")]),
                ["database"] = d.Persistence?.Provider,
                ["broker"] = d.Messaging?.Broker,
                ["features"] = new JsonArray([.. features.Select(f => (JsonNode)f)]),
                ["entities"] = new JsonArray([.. entities.Cast<JsonNode>()]),
                ["subscribesTo"] = new JsonArray([.. subscriptions.Select(s => (JsonNode)s)]),
                ["enums"] = new JsonArray([.. (d.Enums ?? []).Select(e => (JsonNode)$"{e.Name}: {string.Join(", ", e.Values)}")]),
                ["types"] = new JsonArray([.. (d.Types ?? []).Where(t => !t.IsValueObject).Select(t => (JsonNode)$"{t.Name}: {PropertyTypes.Spec(t.Properties)}")]),
                ["valueObjects"] = new JsonArray([.. d.ValueObjects.Select(t => (JsonNode)$"{t.Name}: {PropertyTypes.Spec(t.Properties)}")]),
            });

            text.AppendLine($"{d.Service.Name} ({(d.IsWorker ? "worker" : d.Architecture)}{(d.Persistence is { } p ? ", " + p.Provider : "")}{(d.Messaging is { } m ? ", " + m.Broker : "")}) en {service.RelativeDirectory}");
            text.AppendLine($"  features: {string.Join(", ", features)}");
            foreach (var j in d.Jobs ?? [])
            {
                text.AppendLine($"  tarea {j.Name}: cada {j.Every}");
            }

            foreach (var flow in d.Processes ?? [])
            {
                text.AppendLine($"  proceso {flow.Name} de {flow.Entity}: {string.Join(" · ", flow.Steps.SelectMany(x => x.Moves.Select(m => Flows.Format(x.Name, m)).Prepend(Flows.Format(x))))}");
            }

            foreach (var e in d.Enums ?? [])
            {
                text.AppendLine($"  enum {e.Name}: {string.Join(", ", e.Values)}");
            }
            foreach (var t in d.Types ?? [])
            {
                text.AppendLine($"  {(t.IsValueObject ? "value object" : "tipo")} {t.Name}: {PropertyTypes.Spec(t.Properties)}");
            }
            foreach (var e in d.Entities)
            {
                text.AppendLine($"  {e.Name}: {PropertyTypes.Spec(e.Properties)}{(e.Publishes ? "  [publica eventos]" : "")}{(e.IsEditable ? "" : "  [anterior a 0.10: entity convert]")}");
                foreach (var o in e.Operations ?? [])
                {
                    text.AppendLine($"    operación {o.Name}({PropertyTypes.Spec(o.Parameters)}) → {o.Event}");
                }
            }

            foreach (var s in subscriptions)
            {
                text.AppendLine($"  escucha {s}");
            }
        }

        return new(text.ToString().TrimEnd(), new JsonObject { ["root"] = root, ["services"] = list });
    }

    private ToolOutcome EventContractsOutcome()
    {
        var impacts = ContractChanges.WithUses(ContractChanges.Check(AspireGenerator.Discover(root).Select(s => s.Definition)), root);
        var output = new StringWriter();
        global::Stratum.Cli.Cli.Run(["events", "check", "--path", root], output);
        return new(output.ToString().TrimEnd(), new JsonObject
        {
            ["breaking"] = impacts.Any(i => i.Breaking),
            ["impacts"] = new JsonArray([.. impacts.Select(i => (JsonNode)new JsonObject
            {
                ["consumer"] = i.Consumer,
                ["event"] = i.EventClass,
                ["field"] = i.Field,
                ["breaking"] = i.Breaking,
                ["gone"] = i.Gone,
                ["detail"] = i.Detail,
                ["uses"] = new JsonArray([.. i.Uses.Select(u => (JsonNode)u)]),
            })]),
        });
    }

    private ToolOutcome EventMapOutcome()
    {
        var routes = EventMap.Build(AspireGenerator.Discover(root).Select(s => s.Definition));
        var output = new StringWriter();
        global::Stratum.Cli.Cli.Run(["events", "map", "--path", root], output);
        var structured = new JsonArray([.. routes.Select(r => (JsonNode)new JsonObject
        {
            ["topic"] = r.Topic,
            ["event"] = r.EventClass,
            ["publisher"] = r.Publisher,
            ["consumers"] = new JsonArray([.. r.Consumers.Select(c => (JsonNode)c)]),
            ["problem"] = r.Problem,
            ["outdated"] = new JsonArray([.. r.Outdated.Select(c => (JsonNode)c)]),
        })]);
        return new(output.ToString().TrimEnd(), new JsonObject { ["events"] = structured });
    }

    private ToolOutcome AsyncApi(bool save)
    {
        if (save)
        {
            var output = new StringWriter();
            global::Stratum.Cli.Cli.Run(["events", "asyncapi", "--path", root], output);
            return new(output.ToString().TrimEnd() + "\n\n" + File.ReadAllText(Path.Combine(root, "asyncapi.yaml")));
        }

        return new(AsyncApiDocument.ToYaml(AsyncApiDocument.Build(AspireGenerator.Discover(root).Select(s => s.Definition), $"{new DirectoryInfo(root).Name} events")));
    }

    private ToolOutcome SetMonolith(JsonObject args, bool apply)
    {
        var extract = args["extract"]?.GetValue<string>() is { Length: > 0 } e ? e : null;
        var include = args["include"]?.GetValue<string>() is { Length: > 0 } i ? i : null;
        string[] action = extract is not null ? ["extract", extract]
            : include is not null ? ["include", include]
            : args["on"] is null ? throw new StratumException("Falta \"on\" (true / false), o \"extract\" / \"include\" con un servicio.")
            : [args["on"]!.GetValue<bool>() ? "on" : "off"];
        var moveData = args["move_data"]?.GetValue<bool>() == true;
        if (apply)
        {
            return Run(["monolith", .. action, .. moveData ? new[] { "--move-data", "--yes" } : [], "--path", root]);
        }

        var status = Run(["monolith", "status", "--path", root]).Text;
        var plan = moveData ? "\n\n" + Run(["monolith", .. action, "--move-data", "--path", root]).Text : string.Empty;
        return new ToolOutcome(status + plan + "\n\n(Plan: no se ha escrito nada. Repite con \"apply\": true para aplicarlo.)");
    }

    private ToolOutcome CreateService(JsonObject args, bool apply)
    {
        var name = Str(args, "name");
        var folder = args["folder"]?.GetValue<string>() is { Length: > 0 } f ? Path.GetFullPath(Path.Combine(root, f)) : Path.Combine(root, ServiceName.ToKebab(name));
        List<string> cli = ["new", name, "-o", folder, .. Optional(args, "architecture", "--architecture")];
        if (args["kind"]?.GetValue<string>() == ServiceKinds.Worker)
        {
            cli.AddRange(["--worker", .. Optional(args, "database", "--db")]);
        }

        cli.AddRange((args["disable"] as JsonArray ?? []).Select(x => "--no-" + x!.GetValue<string>().ToLowerInvariant()));
        cli.AddRange((args["enable"] as JsonArray ?? []).Select(x => "--" + x!.GetValue<string>().ToLowerInvariant()));
        if (packageSource is not null)
        {
            cli.AddRange(["--package-source", packageSource]);
        }

        var outcome = Cli(apply, [.. cli]);
        if (!apply)
        {
            outcome = outcome with { Text = $"Vista previa: servicio {name} en {folder}, con estos archivos:\n" + outcome.Text };
        }

        var outside = !folder.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if (outside)
        {
            if (apply)
            {
                WorkspaceFile.Add(root, folder);
                return outcome with { Text = outcome.Text + $"\n\nAñadido a stratum.workspace.json: {folder}" };
            }

            return outcome with { Text = outcome.Text + $"\n\nLa carpeta está fuera del sistema: al aplicar se añadirá a stratum.workspace.json." };
        }

        return outcome;
    }

    private ToolOutcome SetEnum(JsonObject args, bool apply)
    {
        var folder = Folder(args, "service");
        var name = Str(args, "name");
        var values = string.Join(", ", (args["values"] as JsonArray ?? []).Select(v => v!.GetValue<string>()));
        var exists = ServicePlanner.Load(folder).EnumNames.Contains(name, StringComparer.OrdinalIgnoreCase);
        return Cli(apply, ["enum", exists ? "update" : "add", name, "--values", values, "--path", folder]);
    }

    private ToolOutcome SetType(JsonObject args, bool apply, bool valueObject = false)
    {
        var folder = Folder(args, "service");
        var name = Str(args, "name");
        var exists = ServicePlanner.Load(folder).TypeNames.Contains(name, StringComparer.OrdinalIgnoreCase);
        return Cli(apply, [valueObject ? "valueobject" : "type", exists ? "update" : "add", name, "--props", Str(args, "properties"), "--path", folder]);
    }

    private ToolOutcome ImportOpenApi(JsonObject args, bool apply)
    {
        var spec = Str(args, "spec");
        string? temp = null;
        var trimmed = spec.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith("openapi", StringComparison.Ordinal) || trimmed.StartsWith("swagger", StringComparison.Ordinal) || spec.Contains('\n', StringComparison.Ordinal))
        {
            temp = Path.Combine(Path.GetTempPath(), $"stratum-mcp-{Guid.NewGuid():N}{(trimmed.StartsWith('{') ? ".json" : ".yaml")}");
            File.WriteAllText(temp, spec);
            spec = temp;
        }
        else if (!spec.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            spec = Path.GetFullPath(Path.Combine(root, spec));
        }

        try
        {
            List<string> cli = ["import", "openapi", spec];
            if (args["service"]?.GetValue<string>() is { Length: > 0 })
            {
                cli.AddRange(["--path", Folder(args, "service")]);
            }
            else
            {
                var name = args["name"]?.GetValue<string>();
                var folder = args["folder"]?.GetValue<string>() is { Length: > 0 } f
                    ? Path.GetFullPath(Path.Combine(root, f))
                    : name is { Length: > 0 } ? Path.Combine(root, ServiceName.ToKebab(ServiceName.Normalize(name))) : null;
                cli.AddRange([.. Optional(args, "name", "--name"), .. Optional(args, "architecture", "--architecture")]);
                if (folder is not null)
                {
                    cli.AddRange(["-o", folder]);
                }

                if (packageSource is not null)
                {
                    cli.AddRange(["--package-source", packageSource]);
                }
            }

            return Cli(apply, [.. cli]);
        }
        finally
        {
            if (temp is not null)
            {
                File.Delete(temp);
            }
        }
    }

    private ToolOutcome SetFeatures(JsonObject args, bool apply)
    {
        var folder = Folder(args, "service");
        var enable = (args["enable"] as JsonArray ?? []).Select(x => x!.GetValue<string>()).ToArray();
        var disable = (args["disable"] as JsonArray ?? []).Select(x => x!.GetValue<string>()).ToArray();
        if (enable.Length + disable.Length == 0)
        {
            throw new StratumException("Indica al menos una feature en enable o disable.");
        }

        var text = new StringBuilder();
        if (enable.Length > 0)
        {
            text.AppendLine(Cli(apply, ["feature", "on", .. enable, "--path", folder]).Text);
        }

        if (disable.Length > 0)
        {
            // Planned against the current stratum.json: when only planning, the "on" part above has not been written.
            text.AppendLine(Cli(apply, ["feature", "off", .. disable, "--path", folder]).Text);
        }

        return new(text.ToString().TrimEnd());
    }

    private ToolOutcome AppHost(JsonObject args, bool apply)
    {
        var services = AspireGenerator.Discover(root);
        if (!apply)
        {
            var text = new StringBuilder($"Plan: generar o actualizar el AppHost en {root} con {services.Count} servicio(s): {string.Join(", ", services.Select(s => s.Name))}.\n");
            var brokers = services.Select(s => s.Definition.Messaging?.Broker).Where(b => b is MessagingSettings.Kafka or MessagingSettings.AzureServiceBus).Distinct().ToList();
            if (brokers.Count > 0)
            {
                text.AppendLine($"Brokers: {string.Join(", ", brokers)} (contenedores de Aspire).");
            }

            text.AppendLine("Solo se reescriben los .g.cs del AppHost y se añaden paquetes o referencias que falten; Program.cs es del usuario.");
            text.Append("Repite con \"apply\": true para generarlo.");
            return new(text.ToString());
        }

        return Run(["aspire", "--path", root, .. Optional(args, "name", "--name")]);
    }

    private ToolOutcome SetDeploy(JsonObject args, bool apply)
    {
        static string[] Targets(JsonObject args, string key) => args[key] is JsonArray list ? [.. list.Select(t => t!.GetValue<string>())] : [];
        var add = Targets(args, "add");
        var remove = Targets(args, "remove");
        var publicUrl = args["public_url"]?.GetValue<string>();
        var monitoring = args["monitoring"]?.GetValue<bool>();
        var backups = args["backups"]?.GetValue<bool>();
        if (args["github"]?.GetValue<string>() is { } github)
        {
            return apply
                ? Run(["deploy", "github", github == "off" ? "off" : "on", .. github == "manual" ? new[] { "--manual" } : [], "--path", root])
                : new ToolOutcome(Run(["deploy", "github", "--path", root]).Text + $"\n\n(Plan: quedaría en {github}. Repite con \"apply\": true.)");
        }

        if (apply && (publicUrl is not null || monitoring is not null || backups is not null) && add.Length == 0 && remove.Length == 0)
        {
            var steps = new StringBuilder();
            if (publicUrl is not null)
            {
                steps.Append(Run(["deploy", "url", publicUrl, "--path", root]).Text).AppendLine();
            }

            if (monitoring is { } on)
            {
                steps.Append(Run(["deploy", "monitoring", on ? "on" : "off", "--path", root]).Text).AppendLine();
            }

            if (backups is { } copies)
            {
                steps.Append(Run(["deploy", "backups", copies ? "on" : "off", "--path", root]).Text);
            }

            return new ToolOutcome(steps.ToString().TrimEnd());
        }

        if (!apply || (add.Length == 0 && remove.Length == 0))
        {
            var output = new StringWriter();
            global::Stratum.Cli.Cli.Run(["deploy", "list", "--path", root], output);
            return new(output.ToString().TrimEnd() + (add.Length + remove.Length == 0 ? string.Empty
                : $"\nSe {(add.Length > 0 ? "activaría " + string.Join(", ", add) : string.Empty)}{(add.Length > 0 && remove.Length > 0 ? " y se " : string.Empty)}{(remove.Length > 0 ? "quitaría " + string.Join(", ", remove) : string.Empty)}. Repite con \"apply\": true."));
        }

        var text = new StringBuilder();
        if (add.Length > 0)
        {
            string[] url = publicUrl is not null && add.Contains("docker") ? ["--public-url", publicUrl] : [];
            text.Append(Run(["deploy", "add", .. add, .. url, "--path", root]).Text).AppendLine();
            if (monitoring is { } withGrafana)
            {
                text.Append(Run(["deploy", "monitoring", withGrafana ? "on" : "off", "--path", root]).Text).AppendLine();
            }

            if (backups is { } withCopies)
            {
                text.Append(Run(["deploy", "backups", withCopies ? "on" : "off", "--path", root]).Text).AppendLine();
            }
        }

        if (remove.Length > 0)
        {
            text.Append(Run(["deploy", "remove", .. remove, "--path", root]).Text);
        }

        return new(text.ToString().TrimEnd());
    }

    private ToolOutcome SetAccess(JsonObject args, bool apply)
    {
        string[] path = ["--path", Folder(args, "service")];
        var entity = Str(args, "entity");
        if (args["off"]?.GetValue<bool>() == true)
        {
            return Cli(apply, ["access", "off", entity, .. path]);
        }

        if (args["actions"]?.GetValue<string>() is not { Length: > 0 } actions)
        {
            return Cli(apply, ["access", "owner", entity, Str(args, "owner"), .. path]);
        }

        return Cli(apply, ["access", "set", entity, actions, .. Optional(args, "roles", "--roles"), .. Optional(args, "own", "--own"), .. Optional(args, "owner", "--owner"),
            .. Flag(args, "public", "--public"), .. path]);
    }

    private ToolOutcome SetGateway(JsonObject args, bool apply)
    {
        var mode = args["mode"]?.GetValue<string>();
        if (!apply || mode is null)
        {
            var output = new StringWriter();
            global::Stratum.Cli.Cli.Run(["gateway", "status", "--path", root], output);
            return new(output.ToString().TrimEnd() + (mode is null ? string.Empty
                : $"\n{(mode == "none" ? "Se quitaría el gateway" : $"El gateway quedaría en modo {mode}")}. Repite con \"apply\": true."));
        }

        return Run(mode == "none" ? ["gateway", "off", "--path", root] : ["gateway", "on", mode, "--path", root]);
    }

    private ToolOutcome SetBackoffice(JsonObject args, bool apply)
    {
        var on = args["on"]?.GetValue<bool>();
        if (!apply || on is null)
        {
            var output = new StringWriter();
            global::Stratum.Cli.Cli.Run(["backoffice", "status", "--path", root], output);
            return new(output.ToString().TrimEnd() + (on is null ? string.Empty
                : $"\n{(on == true ? "Se añadiría el backoffice (y el gateway, si no lo hay)" : "Se quitaría el backoffice del AppHost (la carpeta se conserva)")}. Repite con \"apply\": true."));
        }

        return Run(["backoffice", on == true ? "on" : "off", "--path", root]);
    }

    private ToolOutcome SetBackofficeEntity(JsonObject args, bool apply)
    {
        var command = new List<string> { "backoffice", "entity", Str(args, "entity"), "--path", root };
        if (!apply)
        {
            var output = new StringWriter();
            global::Stratum.Cli.Cli.Run([.. command], output);
            return new(output.ToString().TrimEnd() + "\n(Plan: no se ha cambiado nada. Repite con \"apply\": true.)");
        }

        foreach (var (key, option) in new[] { ("display", "--display"), ("columns", "--columns"), ("hidden", "--hide"), ("groups", "--groups") })
        {
            if (args[key] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                command.AddRange([option, text]);
            }
        }

        if (args["labels"] is JsonArray labels)
        {
            foreach (var label in labels)
            {
                command.AddRange(["--label", label!.GetValue<string>()]);
            }
        }

        if (args["reset"]?.GetValue<bool>() == true)
        {
            command.Add("--reset");
        }

        return Run([.. command]);
    }

    /// <summary>stratum entity lifecycle: shows it without changes; a plan, or applied with "apply".</summary>
    private ToolOutcome SetLifecycle(JsonObject args, bool apply)
    {
        var command = new List<string> { "entity", "lifecycle", Str(args, "entity"), "--path", Folder(args, "service") };
        if (args["state"] is JsonValue state && state.TryGetValue<string>(out var stateName) && stateName.Length > 0)
        {
            command.AddRange(["--state", stateName]);
        }

        foreach (var transition in args["transitions"] as JsonArray ?? [])
        {
            command.AddRange(["--transition", transition!.GetValue<string>()]);
        }

        if (args["off"]?.GetValue<bool>() == true)
        {
            command.Add("--off");
        }

        // Without changes it only shows the lifecycle (nothing to plan).
        return command.Count > 5 ? Cli(apply, [.. command]) : Run([.. command]);
    }

    /// <summary>"... on" or "... off" with apply; without it, how it is now and what would change.</summary>
    private ToolOutcome WebPagesTool(JsonObject args, bool apply)
    {
        if (args["add"] is not JsonArray add || !apply)
        {
            var state = Run(["web", "pages", "--path", root]);
            return args["add"] is null ? state : new(state.Text + "\n\nSe harían las páginas pedidas. Repite con \"apply\": true.");
        }

        return Run(["web", "pages", "add", .. add.Select(e => e!.GetValue<string>()), .. Optional(args, "home_title", "--title"), .. Optional(args, "home_text", "--text"),
            .. args["keep_names"]?.GetValue<bool>() == true ? new[] { "--keep-names" } : [], "--path", root]);
    }

    private ToolOutcome Switch(JsonObject args, string key, bool apply, string[] command, IEnumerable<string> options, string turnOn, string turnOff)
    {
        var on = args[key]?.GetValue<bool>();
        if (apply && on is not null)
        {
            return Run([.. command, on == true ? "on" : "off", .. on == true ? options : [], "--path", root]);
        }

        var output = new StringWriter();
        global::Stratum.Cli.Cli.Run([.. command, "status", "--path", root], output);
        return new(output.ToString().TrimEnd() + (on is null ? string.Empty : $"\n{(on == true ? turnOn : turnOff)}. Repite con \"apply\": true."));
    }

    private ToolOutcome SetIdentity(JsonObject args, bool apply)
    {
        var provider = args["provider"]?.GetValue<string>();
        if (!apply || provider is null)
        {
            var output = new StringWriter();
            global::Stratum.Cli.Cli.Run(["identity", "status", "--path", root], output);
            return new(output.ToString().TrimEnd() + (provider is null ? string.Empty
                : $"\n{(provider == "none" ? "Se quitaría Keycloak del AppHost" : "Se añadiría Keycloak al AppHost")}. Repite con \"apply\": true."));
        }

        return Run(["identity", provider, "--path", root]);
    }

    private ToolOutcome Databases(JsonObject args, bool apply)
    {
        var drop = args["drop"]?.GetValue<string>();
        if (drop is null)
        {
            return Run(["database", "list", "--path", root]);
        }

        return apply ? Run(["database", "drop", drop, "--yes", "--path", root]) : Run(["database", "drop", drop, "--path", root]);
    }

    private ToolOutcome RemoveService(JsonObject args, bool apply)
    {
        List<string> cli = ["service", "remove", Folder(args, "service"), "--path", root, .. Flag(args, "keepFiles", "--keep-files"), .. Flag(args, "dropDatabase", "--drop-database")];
        if (apply)
        {
            cli.Add("--yes");
        }

        var outcome = Run([.. cli]);
        return apply ? outcome : outcome with
        {
            Text = outcome.Text.Replace("Para eliminarlo de verdad, repite el comando con --yes.", "Repite con \"apply\": true para eliminarlo.", StringComparison.Ordinal),
        };
    }

    /// <summary>Runs a CLI command, adding --dry-run unless applying.</summary>
    /// <summary>stratum verify: its report (exit code 1 means "something doesn't match", not a failure of the tool).</summary>
    private ToolOutcome VerifyGenerated()
    {
        var output = new StringWriter();
        global::Stratum.Cli.Cli.Run(["verify", "--path", root], output);
        return new(output.ToString().TrimEnd());
    }

    /// <summary>stratum diff against the base branch.</summary>
    private ToolOutcome ChangePlan(JsonObject args) => Run(["diff", "--path", root, .. Optional(args, "base", "--base")]);

    /// <summary>stratum owners: lists them, or sets them (with apply) in the service or the system.</summary>
    private ToolOutcome SetOwners(JsonObject args, bool apply)
    {
        var target = args["system"]?.GetValue<bool>() == true ? ["--system", "--path", root]
            : args["service"] is JsonValue service && service.TryGetValue<string>(out var name) && name.Length > 0 ? ["--path", Folder(args, "service")]
            : new[] { "--path", root };
        var owners = (args["owners"] as JsonArray ?? []).Select(o => o!.GetValue<string>()).ToList();
        var clear = args["clear"]?.GetValue<bool>() == true;
        if (owners.Count == 0 && !clear)
        {
            return Run(["owners", .. target]);
        }

        if (!apply)
        {
            var list = clear ? "ninguno" : string.Join(' ', CodeOwners.Parse(owners));
            return new($"Responsables: {list}. Se guardarían y se reescribiría .github/CODEOWNERS. Repite con \"apply\": true.");
        }

        return Run(clear ? ["owners", "clear", .. target] : ["owners", "set", .. owners, .. target]);
    }

    /// <summary>stratum merge: its report whatever is left (exit code 1 means "there is something left for you").</summary>
    private ToolOutcome ResolveMerge(JsonObject args, bool apply)
    {
        var output = new StringWriter();
        global::Stratum.Cli.Cli.Run(["merge", "--path", root, .. Optional(args, "prefer", "--prefer"), .. apply ? Array.Empty<string>() : ["--dry-run"]], output);
        var text = output.ToString().TrimEnd();
        return new(apply ? text : text + "\n\n(Plan: no se ha escrito nada. Repite con \"apply\": true para aplicarlo.)");
    }

    private static ToolOutcome Cli(bool apply, string[] args)
    {
        var outcome = Run(apply ? args : [.. args, "--dry-run"]);
        return apply ? outcome : outcome with { Text = outcome.Text + "\n\n(Plan: no se ha escrito nada. Repite con \"apply\": true para aplicarlo.)" };
    }

    private static ToolOutcome Run(string[] args)
    {
        var output = new StringWriter();
        var code = global::Stratum.Cli.Cli.Run(args, output);
        if (code != 0)
        {
            throw new StratumException(output.ToString().Trim());
        }

        return new(output.ToString().TrimEnd());
    }

    private ToolOutcome StoryGet(string id)
    {
        var story = UserStories.Find(root, id);
        var shown = Run(["story", "show", story.Id, "--path", root]);
        return new(shown.Text + "\n\n--- " + Path.GetRelativePath(root, story.File).Replace('\\', '/') + " ---\n" + File.ReadAllText(story.File));
    }

    // story_check with run fails (exit 1) when a story doesn't pass: that's an answer, not an error.
    private ToolOutcome StoryCheck(JsonObject args)
    {
        List<string> cli = ["story", "check"];
        if (args["story"]?.GetValue<string>() is { Length: > 0 } id)
        {
            cli.Add(id);
        }

        cli.AddRange(["--path", root, .. Flag(args, "run", "--run")]);
        var output = new StringWriter();
        global::Stratum.Cli.Cli.Run([.. cli], output);
        return new(output.ToString().TrimEnd());
    }

    private ToolOutcome SpecChangeDesign(string id, JsonNode? steps, string? decisions, bool apply)
    {
        var change = SpecChanges.Find(root, id);
        var result = global::Stratum.Cli.Cli.ProposeDesign(change, global::Stratum.Cli.Cli.Proposal(steps), decisions, apply);
        return new(result.Text);
    }

    private ToolOutcome AdoptSuggest(JsonObject args)
    {
        var said = AdoptStore.Suggest(root, Str(args, "system"), Str(args, "service"), Str(args, "kind"), Str(args, "name"), args["detail"]?.GetValue<string>(), Str(args, "file"),
            args["line"]?.GetValue<int>() ?? 0, Str(args, "code"), Str(args, "why"));
        return new ToolOutcome($"✔ {said.Id} anotada: {said.Service} · {said.Kind} {said.Name}. La línea citada está ({said.At}). Queda como propuesta: la acepta el usuario en el Studio (Sistema existente › Sin entender) o con stratum adopt accept {Str(args, "system")} {said.Id}.");
    }

    private ToolOutcome SpecChangeModel(string id)
    {
        var change = SpecChanges.Find(root, id);
        var definitions = global::Stratum.Cli.Cli.SimulateChange(change, out var steps);
        var services = new JsonObject();
        foreach (var (folder, json) in definitions)
        {
            services[folder] = JsonNode.Parse(json);
        }

        var failed = new JsonArray([.. steps.Where(s => s.Failed).Select(s => (JsonNode)new JsonObject { ["command"] = s.Command, ["output"] = s.Output })]);
        return new(new JsonObject { ["services"] = services, ["failed"] = failed }.ToJsonString());
    }

    private ToolOutcome SpecChangeGet(string id)
    {
        var change = SpecChanges.Find(root, id);
        var text = new System.Text.StringBuilder(Run(["change", "show", change.Id, "--path", root]).Text);
        foreach (var file in SpecChanges.Files)
        {
            var full = Path.Combine(change.Folder, file);
            if (File.Exists(full))
            {
                text.Append("\n\n--- ").Append(change.RelativeFolder).Append('/').Append(file).Append(" ---\n").Append(File.ReadAllText(full));
            }
        }

        return new(text.ToString());
    }

    // A command whose exit 1 is an answer (warnings, a scenario failing), not an error.
    private static ToolOutcome Answer(string[] cli)
    {
        var output = new StringWriter();
        global::Stratum.Cli.Cli.Run(cli, output);
        return new(output.ToString().TrimEnd());
    }

    private static string[] Positional(JsonObject args, string key) =>
        args[key]?.GetValue<string>() is { Length: > 0 } value ? [value] : [];

    /// <summary>A service by name ("Orders") or folder (relative to the system or absolute).</summary>
    private string Folder(JsonObject args, string key)
    {
        var value = Str(args, key);
        var services = AspireGenerator.Discover(root);
        if (services.FirstOrDefault(s => string.Equals(s.Name, value, StringComparison.OrdinalIgnoreCase)) is { } byName)
        {
            return Path.GetFullPath(Path.Combine(root, byName.RelativeDirectory));
        }

        var path = Path.GetFullPath(Path.Combine(root, value));
        if (ServiceGenerator.FindDefinition(path) is not null)
        {
            return path;
        }

        throw new StratumException($"No hay ningún servicio '{value}'. Servicios: {(services.Count == 0 ? "ninguno" : string.Join(", ", services.Select(s => s.Name)))}.");
    }

    private static string Str(JsonObject args, string key) =>
        args[key]?.GetValue<string>() is { Length: > 0 } value ? value : throw new StratumException($"Falta el argumento \"{key}\".");

    private static bool Bool(JsonObject args, string key) =>
        args[key]?.GetValue<bool>() ?? throw new StratumException($"Falta el argumento \"{key}\".");

    private static string[] Optional(JsonObject args, string key, string option) =>
        args[key]?.GetValue<string>() is { Length: > 0 } value ? [option, value] : [];

    /// <summary>A JSON number (or a numeric string) as a CLI option, invariant culture.</summary>
    private static string[] Number(JsonObject args, string key, string option) => args[key] switch
    {
        JsonValue v when v.TryGetValue<decimal>(out var d) => [option, d.ToString(System.Globalization.CultureInfo.InvariantCulture)],
        JsonValue v when v.TryGetValue<string>(out var text) && text.Length > 0 => [option, text],
        _ => [],
    };

    private static string[] Choice(JsonObject args, string key, string whenTrue, string whenFalse) =>
        args[key]?.GetValue<bool>() switch { true => [whenTrue], false => [whenFalse], null => [] };

    private static IEnumerable<string> Each(JsonObject args, string key, string option) =>
        (args[key] as JsonArray ?? []).Select(x => x?.GetValue<string>()).OfType<string>().SelectMany(x => new[] { option, x });

    private static string[] Flag(JsonObject args, string key, string option) =>
        args[key]?.GetValue<bool>() == true ? [option] : [];

    private static JsonObject Text(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };

    private static JsonObject Apply() => new()
    {
        ["type"] = "boolean",
        ["default"] = false,
        ["description"] = "false: devuelve el plan sin escribir nada. true: lo aplica (solo tras la aprobación del usuario).",
    };

    private static JsonObject Service(string description = "Servicio: su nombre (\"Orders\") o su carpeta.") => Text(description);

    private static JsonObject Props() => Text("Propiedades \"Nombre:tipo, ...\" (string, int, long, decimal, bool, guid, date, datetime; ? para opcional). Para una referencia a otra entidad del mismo servicio (clave ajena, se comprueba que existe) usa su nombre como tipo: \"CustomerId:Customer\" o \"ParentId:Category?\". Para un enumerado del servicio (set_enum), su nombre: \"Status:OrderStatus\". Listas con []: \"Tags:string[]\", \"Statuses:OrderStatus[]\" o de objetos con un tipo de elemento (set_type): \"Items:OrderItem[]\". Id, CreatedAt y UpdatedAt ya existen.");

    private static JsonObject Enum(string description, params string[] values) => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray([.. values.Select(v => (JsonNode)v)]),
        ["description"] = description,
    };

    private static JsonObject Features(string description) => new()
    {
        ["type"] = "array",
        ["items"] = Enum("Feature.", [.. FeatureSet.Names]),
        ["description"] = description,
    };
}
