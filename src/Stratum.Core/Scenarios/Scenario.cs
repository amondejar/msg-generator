using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Stratum.Core.Generation;
using Stratum.Core.Model;

namespace Stratum.Core.Scenarios;

/// <summary>The kinds of step of a scenario.</summary>
public static class StepKinds
{
    public const string Request = "request";
    public const string Publish = "publish";
    public const string Event = "event";
    public const string NoEvent = "noEvent";
    public const string Wait = "wait";

    public static readonly IReadOnlyList<string> All = [Request, Publish, Event, NoEvent, Wait];
}

/// <summary>One step of a scenario, as written (its fields are read when it runs, after the variables).</summary>
/// <param name="Number">1, 2, 3…</param>
public sealed record ScenarioStep(int Number, string Kind, string Title, JsonObject Source)
{
    // request: "POST orders /api/v1/orders"
    public string? Method { get; init; }

    /// <summary>The service (its kebab name) or "gateway".</summary>
    public string? Target { get; init; }

    public string? Path { get; init; }

    /// <summary>publish / event / noEvent: the topic (orders.order-created).</summary>
    public string? Topic { get; init; }

    /// <summary>publish: who publishes it; event / noEvent: only from this one (optional).</summary>
    public string? From { get; init; }

    public IReadOnlyList<string>? HandledBy { get; init; }

    /// <summary>event / noEvent: how long to wait; wait: the pause.</summary>
    public TimeSpan Within { get; init; }
}

/// <summary>A scenario of the system (scenarios/&lt;id&gt;.scenario.json).</summary>
public sealed record Scenario(string Id, string Name, string? Description, IReadOnlyList<ScenarioStep> Steps);

/// <summary>Something wrong in a scenario file; <see cref="Step"/> is its number (null: the whole file).</summary>
public sealed record ScenarioProblem(int? Step, string Message)
{
    public override string ToString() => Step is { } n ? $"paso {n}: {Message}" : Message;
}

/// <summary>A scenario in the list: its name, steps and problems (without running it).</summary>
public sealed record ScenarioInfo(string Id, string File, string Name, string? Description, int Steps, IReadOnlyList<ScenarioProblem> Problems);

/// <summary>
/// What a scenario can use of the system: its services, its events (who publishes and listens to each one), the
/// gateway and the users of the local identity provider.
/// </summary>
public sealed class ScenarioSystem
{
    private ScenarioSystem(string root)
    {
        Root = Path.GetFullPath(root);
        Services = AspireGenerator.Discover(Root);
        Routes = EventMap.Build(Services.Select(s => s.Definition));
        AppHostName = AspireGenerator.DefaultSystemName(Root);
        Identity = IdentityGenerator.Mode(Root, AppHostName) is not null;
        Users = Identity ? IdentityGenerator.Users(Root, AppHostName) : new Dictionary<string, string>();
        ScenariosClient = Identity && IdentityGenerator.HasScenariosClient(Root, AppHostName);
        Gateway = ServiceUrls.Gateway(Root);
    }

    public string Root { get; }

    public IReadOnlyList<AspireService> Services { get; }

    public IReadOnlyList<EventRoute> Routes { get; }

    public string AppHostName { get; }

    /// <summary>The system has the local identity provider (stratum identity keycloak).</summary>
    public bool Identity { get; }

    /// <summary>The realm's users with a password (username → password).</summary>
    public IReadOnlyDictionary<string, string> Users { get; }

    /// <summary>The realm has the scenarios' client (an AppHost generated with Stratum 0.66 or later).</summary>
    public bool ScenariosClient { get; }

    public string? Gateway { get; }

    public static ScenarioSystem Of(string root) => new(root);

    /// <summary>A service by its kebab name or its name ("orders", "Orders").</summary>
    public AspireService? Service(string? name) =>
        name is null ? null : Services.FirstOrDefault(s => SameName(s.ResourceName, name) || SameName(s.Name, name));

    /// <summary>An event by its topic or its class (orders.order-created, OrderCreated).</summary>
    public EventRoute? Route(string? name) =>
        name is null ? null : Routes.FirstOrDefault(r => string.Equals(r.Topic, name, StringComparison.OrdinalIgnoreCase) || string.Equals(r.EventClass, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The http address of a service or of the gateway (null: unknown).</summary>
    public string? Url(string target) =>
        SameName(target, "gateway") ? Gateway
        : Service(target) is { } service ? ServiceUrls.Http(Path.GetFullPath(Path.Combine(Root, service.RelativeDirectory)), service.Name)
        : null;

    /// <summary>"orders", "Orders", "order_s" are the same name.</summary>
    public static bool SameName(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Simple(a), Simple(b), StringComparison.Ordinal);

    private static string Simple(string name) => new([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
}

/// <summary>
/// The scenarios of a system: files scenarios/&lt;id&gt;.scenario.json in its folder (they go to git with the code).
/// Reads, validates (against the system: its services, events and users), creates and deletes them.
/// </summary>
public static partial class ScenarioFiles
{
    public const string Folder = "scenarios";
    public const string Extension = ".scenario.json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE"];

    public static string FolderOf(string root) => Path.Combine(Path.GetFullPath(root), Folder);

    public static string PathOf(string root, string id) => Path.Combine(FolderOf(root), CheckId(id) + Extension);

    /// <summary>The scenarios of the system, by name, each one with its problems.</summary>
    public static IReadOnlyList<ScenarioInfo> List(string root, ScenarioSystem? system = null)
    {
        var folder = FolderOf(root);
        if (!Directory.Exists(folder))
        {
            return [];
        }

        system ??= ScenarioSystem.Of(root);
        var list = new List<ScenarioInfo>();
        foreach (var file in Directory.EnumerateFiles(folder, "*" + Extension).Order(StringComparer.OrdinalIgnoreCase))
        {
            var id = Path.GetFileName(file)[..^Extension.Length];
            var (scenario, problems) = Load(root, id, system);
            // Every step written counts, also the ones with problems (they aren't in the scenario).
            var steps = scenario?.Steps.Count ?? 0;
            try
            {
                steps = Math.Max(steps, (ScenarioJson.Parse(File.ReadAllText(file))?["steps"] as JsonArray)?.Count ?? 0);
            }
            catch (Exception e) when (e is ScenarioException or JsonException or IOException)
            {
            }

            list.Add(new ScenarioInfo(id, Path.GetRelativePath(Path.GetFullPath(root), file).Replace('\\', '/'), scenario?.Name ?? id, scenario?.Description, steps, problems));
        }

        return [.. list.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>A scenario and its problems (null when its JSON can't be read).</summary>
    public static (Scenario? Scenario, IReadOnlyList<ScenarioProblem> Problems) Load(string root, string id, ScenarioSystem? system = null)
    {
        var path = PathOf(root, id);
        if (!File.Exists(path))
        {
            throw new StratumException($"No hay ningún escenario '{id}' en {Folder}/.");
        }

        return Parse(id, File.ReadAllText(path), system ?? ScenarioSystem.Of(root));
    }

    /// <summary>Reads and checks a scenario's JSON against the system.</summary>
    public static (Scenario? Scenario, IReadOnlyList<ScenarioProblem> Problems) Parse(string id, string text, ScenarioSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (JsonException e)
        {
            return (null, [new ScenarioProblem(null, $"No es JSON válido: {e.Message}")]);
        }

        if (json is null)
        {
            return (null, [new ScenarioProblem(null, "Tiene que ser un objeto JSON { \"name\": …, \"steps\": [ … ] }.")]);
        }

        var problems = new List<ScenarioProblem>();
        var name = Text(json["name"]) is { Length: > 0 } n ? n : id;
        if (json["steps"] is not JsonArray steps || steps.Count == 0)
        {
            problems.Add(new ScenarioProblem(null, "Le faltan los pasos (\"steps\": [ … ])."));
            return (new Scenario(id, name, Text(json["description"]), []), problems);
        }

        var list = new List<ScenarioStep>();
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step)
            {
                problems.Add(new ScenarioProblem(i + 1, "Cada paso es un objeto { … }."));
                continue;
            }

            if (Step(i + 1, step, system, problems) is { } parsed)
            {
                list.Add(parsed);
            }
        }

        return (new Scenario(id, name, Text(json["description"]), list), problems);
    }

    /// <summary>Saves a scenario's text as it is (it has to be a JSON object).</summary>
    public static void Save(string root, string id, string text)
    {
        try
        {
            if (JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject)
            {
                throw new StratumException("Un escenario es un objeto JSON { … }.");
            }
        }
        catch (JsonException e)
        {
            throw new StratumException($"No es JSON válido: {e.Message}");
        }

        Directory.CreateDirectory(FolderOf(root));
        File.WriteAllText(PathOf(root, id), text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd() + "\n");
    }

    /// <summary>A new scenario with its name and <paramref name="steps"/> (by default, a first step to fill in). Returns its id.</summary>
    public static string Create(string root, string name, string? description = null, JsonArray? steps = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var id = IdOf(name);
        for (var n = 2; File.Exists(PathOf(root, id)); n++)
        {
            id = $"{IdOf(name)}-{n}";
        }

        var system = ScenarioSystem.Of(root);
        var json = new JsonObject
        {
            ["name"] = name.Trim(),
            ["description"] = description ?? "Qué flujo de negocio comprueba",
            ["steps"] = steps ?? Starter(system),
        };
        Save(root, id, json.ToJsonString(Indented));
        return id;
    }

    public static void Delete(string root, string id)
    {
        var path = PathOf(root, id);
        if (!File.Exists(path))
        {
            throw new StratumException($"No hay ningún escenario '{id}'.");
        }

        File.Delete(path);
    }

    public static string Read(string root, string id)
    {
        var path = PathOf(root, id);
        return File.Exists(path) ? File.ReadAllText(path) : throw new StratumException($"No hay ningún escenario '{id}'.");
    }

    /// <summary>"Pedido pagado" → "pedido-pagado".</summary>
    public static string IdOf(string name)
    {
        var plain = new string([.. name.Normalize(NormalizationForm.FormD).Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)]);
        var id = NonWord().Replace(plain.ToLowerInvariant(), "-").Trim('-');
        return id.Length == 0 ? "escenario" : id.Length > 60 ? id[..60].TrimEnd('-') : id;
    }

    private static string CheckId(string id) =>
        IdPattern().IsMatch(id) ? id : throw new StratumException($"'{id}' no es un nombre de escenario válido (letras, números y guiones).");

    /// <summary>The first steps of a new scenario: a request to the first entity of the system and its first event.</summary>
    private static JsonArray Starter(ScenarioSystem system)
    {
        var steps = new JsonArray();
        string Created(AspireService s, EntityDefinition e) => $"{s.ResourceName}.{EntityCodeGen.Kebab(e.Name)}-created";

        // Preferably a real flow: an entity whose "created" event other services listen to.
        var flow = system.Routes.Where(r => r.Consumers.Count > 0)
            .Select(r => system.Service(r.Publisher) is { } s && s.Definition.Entities.FirstOrDefault(e => string.Equals(Created(s, e), r.Topic, StringComparison.OrdinalIgnoreCase)) is { } e ? (Service: s, Entity: e) : default)
            .FirstOrDefault(x => x.Service is not null);
        var service = flow.Service ?? system.Services.FirstOrDefault(s => s.Definition.Entities.Count > 0);
        var first = flow.Entity ?? service?.Definition.Entities[0];
        if (service is not null && first is not null)
        {
            var entity = first;
            steps.Add(new JsonObject
            {
                ["request"] = $"POST {service.ResourceName} /api/v1/{EntityCodeGen.Kebab(entity.Plural)}",
                ["body"] = new JsonObject(),
                ["expect"] = 201,
                ["capture"] = new JsonObject { ["id"] = "$.id" },
            });
        }

        var created = service is null || first is null ? null : Created(service, first);
        var route = system.Routes.FirstOrDefault(r => string.Equals(r.Topic, created, StringComparison.OrdinalIgnoreCase))
                    ?? system.Routes.FirstOrDefault(r => service is null || ScenarioSystem.SameName(r.Publisher, service.Name))
                    ?? system.Routes.FirstOrDefault();
        if (route is not null)
        {
            steps.Add(new JsonObject
            {
                ["event"] = route.Topic,
                ["handledBy"] = new JsonArray([.. route.Consumers.Select(c => (JsonNode)ServiceName.ToKebab(c))]),
                ["within"] = "10s",
            });
        }

        return steps;
    }

    private static ScenarioStep? Step(int number, JsonObject step, ScenarioSystem system, List<ScenarioProblem> problems)
    {
        var kinds = StepKinds.All.Where(step.ContainsKey).ToList();
        if (kinds.Count != 1)
        {
            problems.Add(new ScenarioProblem(number, kinds.Count == 0
                ? "No dice qué hace: request, publish, event, noEvent o wait."
                : $"Hace varias cosas a la vez ({string.Join(", ", kinds)}): sepáralas en pasos."));
            return null;
        }

        var kind = kinds[0];
        var problem = (string message) => problems.Add(new ScenarioProblem(number, message));
        switch (kind)
        {
            case StepKinds.Request:
            {
                var text = Text(step["request"]) ?? string.Empty;
                var parts = text.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length != 3 || !Methods.Contains(parts[0].ToUpperInvariant()) || !parts[2].StartsWith('/'))
                {
                    problem($"\"request\" es \"MÉTODO servicio /ruta\" (p. ej. \"POST orders /api/v1/orders\"), no \"{text}\".");
                    return null;
                }

                if (!ScenarioSystem.SameName(parts[1], "gateway") && system.Service(parts[1]) is null)
                {
                    problem($"No hay ningún servicio '{parts[1]}' (hay: {string.Join(", ", system.Services.Select(s => s.ResourceName))}{(system.Gateway is null ? string.Empty : ", gateway")}).");
                }
                else if (ScenarioSystem.SameName(parts[1], "gateway") && system.Gateway is null)
                {
                    problem("El sistema no tiene gateway (stratum gateway on).");
                }

                if (step["expect"] is { } expect && (expect is not JsonValue v || !v.TryGetValue<int>(out var status) || status is < 100 or > 599))
                {
                    problem("\"expect\" es el código HTTP esperado (p. ej. 201).");
                }

                CheckUser(step, system, problem);
                CheckCapture(step, problem);
                return new ScenarioStep(number, kind, $"{parts[0].ToUpperInvariant()} {parts[1]} {parts[2]}", step)
                {
                    Method = parts[0].ToUpperInvariant(),
                    Target = parts[1],
                    Path = parts[2],
                };
            }

            case StepKinds.Publish:
            {
                var topic = Text(step["publish"]);
                var route = system.Route(topic);
                if (route is null)
                {
                    problem($"Nadie publica '{topic}' en el sistema.");
                    return null;
                }

                var from = Text(step["from"]) ?? route.Publisher;
                if (route.Publisher is not null && from is not null && !ScenarioSystem.SameName(from, route.Publisher))
                {
                    problem($"{route.Topic} lo publica {route.Publisher}, no {from}.");
                }

                if (step["payload"] is { } payload && payload is not JsonObject)
                {
                    problem("\"payload\" es un objeto { … } con los datos del evento.");
                }

                CheckCapture(step, problem);
                return new ScenarioStep(number, kind, $"Publica {route.Topic} desde {route.Publisher}", step) { Topic = route.Topic, From = route.Publisher };
            }

            case StepKinds.Event:
            case StepKinds.NoEvent:
            {
                var name = Text(step[kind]);
                var route = system.Route(name);
                if (route is null)
                {
                    problem($"No hay ningún evento '{name}' en el sistema (es su topic, p. ej. {system.Routes.FirstOrDefault()?.Topic ?? "orders.order-created"}).");
                    return null;
                }

                var from = Text(step["from"]);
                if (from is not null && !ScenarioSystem.SameName(from, route.Publisher))
                {
                    problem($"{route.Topic} lo publica {route.Publisher ?? "nadie"}, no {from}.");
                }

                List<string>? handledBy = null;
                if (step["handledBy"] is { } handled)
                {
                    if (handled is not JsonArray names || names.Any(n => Text(n) is null))
                    {
                        problem("\"handledBy\" es la lista de servicios que lo procesan: [\"billing\", \"inventory\"].");
                    }
                    else
                    {
                        handledBy = [.. names.Select(n => Text(n)!)];
                        foreach (var service in handledBy.Where(h => !route.Consumers.Any(c => ScenarioSystem.SameName(c, h))))
                        {
                            problem($"{service} no escucha {route.Topic} (lo escuchan: {(route.Consumers.Count == 0 ? "nadie" : string.Join(", ", route.Consumers))}).");
                        }
                    }
                }

                var within = kind == StepKinds.Event ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(5);
                if (step["within"] is { } w && !ScenarioJson.TryDuration(w, out within))
                {
                    problem("\"within\" es un plazo: \"10s\", \"500ms\" o \"1m\".");
                }

                if (kind == StepKinds.Event)
                {
                    CheckCapture(step, problem);
                }

                var title = kind == StepKinds.Event
                    ? $"{route.Topic}{(handledBy is { Count: > 0 } ? " → " + string.Join(", ", handledBy) : string.Empty)}"
                    : $"Sin {route.Topic} ({Seconds(within)})";
                return new ScenarioStep(number, kind, title, step) { Topic = route.Topic, From = from, HandledBy = handledBy, Within = within };
            }

            default:
            {
                if (!ScenarioJson.TryDuration(step["wait"], out var pause))
                {
                    problem("\"wait\" es una pausa: \"2s\", \"500ms\" o \"1m\".");
                }

                return new ScenarioStep(number, kind, $"Espera {Seconds(pause)}", step) { Within = pause };
            }
        }
    }

    private static void CheckUser(JsonObject step, ScenarioSystem system, Action<string> problem)
    {
        if (Text(step["as"]) is not { } user)
        {
            return;
        }

        if (!system.Identity)
        {
            problem("\"as\" necesita el proveedor de identidad local: stratum identity keycloak.");
        }
        else if (!system.Users.ContainsKey(user))
        {
            problem($"No hay ningún usuario '{user}' con contraseña en el realm ({IdentityGenerator.RealmFile(system.AppHostName)}): añádelo allí.");
        }
        else if (!system.ScenariosClient)
        {
            problem($"El realm no tiene el cliente de los escenarios ({IdentityGenerator.ScenariosClient(system.AppHostName)}): regenera el AppHost (stratum aspire).");
        }
    }

    private static void CheckCapture(JsonObject step, Action<string> problem)
    {
        if (step["capture"] is null)
        {
            return;
        }

        if (step["capture"] is not JsonObject capture || capture.Any(c => Text(c.Value) is not { } path || !path.StartsWith('$')))
        {
            problem("\"capture\" guarda valores para los pasos siguientes: { \"orderId\": \"$.id\" }.");
        }
    }

    internal static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;

    internal static string Seconds(TimeSpan time) => time.TotalSeconds >= 1
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{time.TotalSeconds:0.#} s")
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{time.TotalMilliseconds:0} ms");

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonWord();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,80}$")]
    private static partial Regex IdPattern();
}
