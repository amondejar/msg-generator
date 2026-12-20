using System.Text.Json.Nodes;

namespace Stratum.Cli.Mcp;

/// <summary>Prompts of "stratum mcp": ready-made workflows the user picks in the assistant (e.g. a slash command).</summary>
internal static class McpPrompts
{
    private const string DesignFromSpec = """
        Diseña o amplía el sistema de microservicios a partir de esta especificación funcional, usando las
        herramientas de Stratum:

        1. Llama a list_services y event_map para ver lo que ya existe. Si la especificación es un documento
           OpenAPI, usa import_openapi (primero sin apply) y completa después lo que el informe diga que falta.
        2. Propón, antes de tocar nada:
           - Servicios (uno por contexto de negocio con datos propios; no un servicio por entidad), con arquitectura
             vertical-slice para CRUD sencillo o clean-ddd si hay reglas de negocio.
           - Entidades de cada servicio con sus propiedades (tipos: string, int, long, decimal, bool, guid, date,
             datetime; ? si es opcional). Dentro de un servicio, las relaciones son referencias ("CustomerId:Customer").
             Un servicio guarda el Id de una entidad de otro servicio como guid, no una referencia.
           - En clean-ddd, las acciones de negocio de cada agregado (Confirm, Cancel...) como operaciones.
           - Eventos: qué entidades publican eventos y qué servicios los escuchan (y para qué), con un mismo broker.
           - Lo que la especificación pide y Stratum no genera (reglas de negocio, validaciones complejas,
             integraciones): irá en el código del usuario (partial classes y handlers).
        3. Cuando el usuario lo apruebe, aplícalo con las herramientas: cada una devuelve primero un plan; enséñalo
           y aplica con "apply": true. Orden: create_service, add_entity (primero las entidades a las que apuntan
           otras), add_operation, set_messaging, set_event_publishing, subscribe, generate_apphost.
        4. Termina con los pasos que quedan: migraciones de EF Core por servicio, ejecutar el AppHost y qué código
           tiene que escribir el usuario y dónde.

        Especificación:
        """;

    private const string ImplementStory = """
        Implementa esta historia de usuario de un servicio generado con Stratum (spec-driven: historia → modelo →
        tareas → verificación):

        1. Lee la historia con story_get (sus cuatro pasos y su Markdown), la especificación del servicio
           (get_specification con service) y docs/contexto.md si existe.
        2. Si tiene huecos «por completar» (rol, beneficio, reglas, escenarios, qué hace un handler), pregúntamelos
           antes de escribir código; no los inventes. Cuando te los dé, complétalos en la historia (es del usuario) con
           un escenario Gherkin por regla.
        3. Si necesita algo en el modelo (una propiedad, una regla de valor, una operación, un evento, una
           suscripción), escríbelo como comando de stratum en su sección ## Modelo y usa story_plan: enséñame el plan y
           aplícalo (apply) cuando lo apruebe. Nunca edites archivos *.g.cs.
        4. Escribe el código de las tareas (story_get, paso 3): la regla de la operación, el EnsureInvariants del
           agregado, el handler del evento o la tarea programada. Una regla incumplida lanza DomainException (422).
        5. Un test por escenario en tests/ (archivos o clases nuevas; no edites los *.g.cs) con
           [Trait("Escenario", "<ID> · <título del escenario>")], y ejecuta story_check con run: true. Si todo pasa, la
           historia queda verificada; si no, arréglalo y repite.
        6. Marca las reglas hechas en la historia.

        Historia:
        """;

    private const string ImplementChange = """
        Implementa este cambio de un sistema generado con Stratum (spec-driven, como OpenSpec: propuesta → requisitos →
        diseño → tareas → verificación → archivo):

        1. Lee el cambio con spec_change_get (sus cuatro archivos) y comprueba su coherencia con spec_change_analyze.
        2. Si tiene huecos «por completar» (servicios, requisitos, escenarios, comandos del diseño), pregúntamelos antes
           de escribir código; no los inventes. Cuando me los des, complétalos en sus archivos (son del usuario): un
           requisito por sección (## R1 · título, **Servicio:**, CUANDO …, EL SISTEMA DEBE …) con su escenario Gherkin.
        3. Lo que necesite en el modelo va como comandos de stratum en diseno.md, bajo el servicio que tocan (### carpeta;
           un servicio nuevo con stratum new bajo ### sistema). Usa spec_change_plan: enséñame el plan y aplícalo (apply)
           cuando lo apruebe. Nunca edites archivos *.g.cs.
        4. Haz las tareas pendientes de tareas.md (las de ## Del plan son los archivos que creó el diseño) y márcalas con
           spec_change_task al terminar cada una.
        5. Un test por escenario con [Trait("Escenario", "<ID> · <título del escenario>")] en tests/ del servicio, y
           spec_change_check con run: true hasta que todo pase. Entonces queda verificado: propónme archivarlo
           (spec_change_archive) y no lo archives sin que te lo diga.

        Cambio:
        """;

    private const string ReviewSystem = """
        Revisa el sistema de microservicios con las herramientas de Stratum (list_services, event_map, get_asyncapi)
        y dime, por orden de importancia:
        - Problemas del mapa de eventos (contratos desactualizados, brokers distintos, eventos que nadie publica o que
          nadie escucha) y cómo resolverlos (sync_subscriptions, set_messaging...).
        - Entidades anteriores a 0.10 que no se pueden editar, features que faltan (tests, observability) o servicios
          sin autenticación.
        - Servicios que parecen demasiado grandes o demasiado pequeños para su responsabilidad.
        No cambies nada: propón los cambios y espera a que el usuario los apruebe.
        """;

    public static JsonArray Definitions() =>
    [
        new JsonObject
        {
            ["name"] = "design_from_spec",
            ["title"] = "Diseñar servicios desde una especificación",
            ["description"] = "Propone servicios, entidades y eventos a partir de requisitos escritos y los crea con Stratum tras tu aprobación.",
            ["arguments"] = new JsonArray(new JsonObject
            {
                ["name"] = "spec",
                ["description"] = "La especificación: requisitos, historias de usuario o la descripción del dominio.",
                ["required"] = true,
            }),
        },
        new JsonObject
        {
            ["name"] = "implement_story",
            ["title"] = "Implementar una historia de usuario",
            ["description"] = "Lee una historia de docs/historias (criterios en Gherkin), pregunta lo que falte, cambia el modelo si hace falta e implementa las reglas con sus tests.",
            ["arguments"] = new JsonArray(
                new JsonObject { ["name"] = "service", ["description"] = "Servicio, p. ej. Orders.", ["required"] = true },
                new JsonObject { ["name"] = "story", ["description"] = "Id de la historia, p. ej. ORD-06.", ["required"] = true }),
        },
        new JsonObject
        {
            ["name"] = "implement_change",
            ["title"] = "Implementar un cambio (spec-driven)",
            ["description"] = "Lee un cambio de docs/cambios (requisitos con escenarios, diseño, tareas), pregunta lo que falte, aplica el diseño y escribe el código y los tests hasta verificarlo.",
            ["arguments"] = new JsonArray(
                new JsonObject { ["name"] = "change", ["description"] = "Id del cambio, p. ej. CAM-03.", ["required"] = true }),
        },
        new JsonObject
        {
            ["name"] = "propose_design",
            ["title"] = "Proponer el diseño de un cambio",
            ["description"] = "Lee los requisitos de un cambio y el modelo de sus servicios, y propone los pasos de su diseño (entidades, estados, acciones, eventos) comprobados sobre una copia, sin tocar el sistema.",
            ["arguments"] = new JsonArray(
                new JsonObject { ["name"] = "change", ["description"] = "Id del cambio, p. ej. CAM-04.", ["required"] = true }),
        },
        new JsonObject
        {
            ["name"] = "review_system",
            ["title"] = "Revisar el sistema",
            ["description"] = "Busca problemas en servicios, eventos y features y propone cómo resolverlos, sin cambiar nada.",
            ["arguments"] = new JsonArray(),
        },
    ];

    private static string Argument(JsonObject parameters, string name) =>
        parameters["arguments"]?[name]?.GetValue<string>() is { Length: > 0 } value
            ? value
            : throw new McpProtocolException(-32602, $"Missing argument: {name}");

    public static JsonObject Get(JsonObject parameters)
    {
        var name = parameters["name"]?.GetValue<string>();
        var text = name switch
        {
            "design_from_spec" => DesignFromSpec + "\n" + (parameters["arguments"]?["spec"]?.GetValue<string>() is { Length: > 0 } spec
                ? spec
                : throw new McpProtocolException(-32602, "Missing argument: spec")),
            "implement_story" => ImplementStory + "\n" + Argument(parameters, "service") + " · " + Argument(parameters, "story"),
            "implement_change" => ImplementChange + "\n" + Argument(parameters, "change"),
            "propose_design" => Stratum.Core.Generation.SpecChanges.ProposeDesignInstructions + "\n" + Argument(parameters, "change"),
            "review_system" => ReviewSystem,
            _ => throw new McpProtocolException(-32602, $"Unknown prompt: {name}"),
        };

        return new JsonObject
        {
            ["description"] = name,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            }),
        };
    }
}
