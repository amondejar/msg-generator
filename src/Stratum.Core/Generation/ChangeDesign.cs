using System.Globalization;
using System.Text;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>A step someone proposes for a change's design (the assistant, Claude Code): its service (null: ### sistema), command and why.</summary>
public sealed record ProposedStep(string? Service, string Command, string? Why = null);

/// <summary>One model command of a change's design, with what it does in words (0.89: the design as a list).</summary>
/// <param name="Index">Its place among the design's commands (0 first), to remove it.</param>
/// <param name="Service">The service it's for (its ### heading); null: the system.</param>
/// <param name="Kind">service, messaging, entity, properties, values, valueobject, action, states, publish, listen, replica, rule, other.</param>
public sealed record DesignStep(int Index, string? Service, string Command, string Kind, string Text)
{
    /// <summary>For a model saved from the Studio (model apply / new --from): what it changes, in words.</summary>
    public IReadOnlyList<ModelChange> Details { get; init; } = [];
}

/// <summary>An entity as the design leaves it: the model's, plus what earlier steps of the design do to it.</summary>
public sealed record DesignEntity(string Name, IReadOnlyList<PropertyDefinition> Properties, IReadOnlyList<string> Operations, LifecycleDefinition? Lifecycle, bool Publishes);

/// <summary>A service as the design leaves it (for the forms' lists): one that exists, or one the design creates.</summary>
public sealed record DesignService(
    string Name,
    bool IsNew,
    bool Messaging,
    string? Architecture,
    IReadOnlyList<DesignEntity> Entities,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Enums,
    IReadOnlyList<string> ValueObjects,
    IReadOnlyList<(string Entity, string Event)> Published,
    IReadOnlyList<string> Replicas)
{
    /// <summary>The same copies, with what each one keeps (1.3).</summary>
    public IReadOnlyList<DesignCopy> Copies { get; init; } = [];
}

/// <summary>A local copy of an entity of another service.</summary>
/// <param name="Publisher">Its owner, as <see cref="DesignService.Name"/>.</param>
/// <param name="Fields">The data it copies, besides the id.</param>
public sealed record DesignCopy(string Entity, string Publisher, IReadOnlyList<string> Fields);

/// <summary>
/// The design of a change without writing commands (0.89): its steps in words, the services and entities they leave for
/// the forms, and adding or removing a step in diseno.md (each one under its ### service, in order).
/// </summary>
public static partial class ChangeDesign
{
    private static readonly Dictionary<string, string> TypeNames = new(StringComparer.Ordinal)
    {
        ["string"] = "texto",
        ["int"] = "número",
        ["long"] = "número grande",
        ["decimal"] = "importe",
        ["bool"] = "sí/no",
        ["guid"] = "identificador",
        ["date"] = "fecha",
        ["datetime"] = "fecha y hora",
    };

    /// <summary>The basic types of a property, with their names in Spanish: (type, name).</summary>
    public static IReadOnlyList<(string Type, string Name)> BasicTypes => [.. TypeNames.Select(t => (t.Key, t.Value))];

    /// <summary>A property's type in words: "texto", "fecha y hora", "OrderStatus"…</summary>
    public static string TypeName(string type) => TypeNames.TryGetValue(type, out var name) ? name : type;

    /// <summary>The design's model commands, in order, with what each one does.</summary>
    public static IReadOnlyList<DesignStep> Steps(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var steps = new List<DesignStep>();
        foreach (var group in change.Model)
        {
            foreach (var command in group.Commands)
            {
                var (kind, text) = Describe(command);
                var details = kind == "model" ? Saved(change, group.Service, command, ref text) : [];
                steps.Add(new DesignStep(steps.Count, group.Service, command, kind, text) { Details = details });
            }
        }

        return steps;
    }

    /// <summary>
    /// The services as the design leaves them: those of the system, with what the design's steps add (a service it creates,
    /// entities, properties, value lists, actions, states). Only what the forms need, not the whole model.
    /// </summary>
    public static IReadOnlyList<DesignService> Services(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var services = new List<Working>();
        foreach (var existing in SpecChanges.Services(change.Root))
        {
            var d = existing.Definition;
            services.Add(new Working(SpecChanges.ServiceName(existing), false)
            {
                Messaging = d.Messaging is not null,
                Architecture = d.Architecture,
                Entities = d.Entities.Select(e => new WorkingEntity(e.Name)
                {
                    Properties = [.. e.Properties],
                    Operations = [.. (e.Operations ?? []).Select(o => o.Name)],
                    Lifecycle = e.Lifecycle,
                    Publishes = e.Publishes,
                    PublishedOperations = [.. (e.Operations ?? []).Where(o => o.Publishes).Select(o => o.Event)],
                }).ToList(),
                Enums = (d.Enums ?? []).ToDictionary(e => e.Name, e => e.Values.ToList(), StringComparer.Ordinal),
                ValueObjects = [.. d.ValueObjects.Select(v => v.Name)],
                Replicas = [.. (d.Replicas ?? []).Select(r => r.Entity)],
                Copies = (d.Replicas ?? []).ToDictionary(r => r.Entity, r => (r.Service, r.Properties.Select(p => p.Name).ToList()), StringComparer.Ordinal),
            });
        }

        var folders = SpecChanges.Services(change.Root).GroupBy(s => s.Definition.Service.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => SpecChanges.ServiceName(g.First()), StringComparer.OrdinalIgnoreCase);
        foreach (var group in change.Model)
        {
            foreach (var command in group.Commands)
            {
                try
                {
                    Fold(services, group.Service, Tokens(command));
                }
                catch (StratumException)
                {
                    // a step the forms can't read: the plan says what's wrong with it
                }
            }
        }

        return [.. services.Select(s => new DesignService(
            s.Name, s.IsNew, s.Messaging, s.Architecture,
            [.. s.Entities.Select(e => new DesignEntity(e.Name, e.Properties, e.Operations, e.Lifecycle, e.Publishes))],
            s.Enums.ToDictionary(e => e.Key, e => (IReadOnlyList<string>)e.Value, StringComparer.Ordinal),
            s.ValueObjects,
            [.. s.Entities.SelectMany(e => (e.Publishes ? Subscription.Events : []).Concat(e.PublishedOperations.Select(p => p.StartsWith(e.Name, StringComparison.Ordinal) ? p[e.Name.Length..] : p)).Select(ev => (e.Name, ev)))],
            s.Replicas)
        {
            // An owner that is in the system is written by its name; the forms use its folder.
            Copies = [.. s.Copies.Select(c => new DesignCopy(c.Key, folders.GetValueOrDefault(c.Value.Publisher, c.Value.Publisher), c.Value.Fields))],
        })];
    }

    /// <summary>
    /// Keeps a service's whole definition in the change (docs/cambios/ID/modelo/servicio.json) and makes the design apply it:
    /// "stratum model apply --from" at the end of the design (a previous one of the same file goes), or "stratum new --from"
    /// for a service the change creates. Nothing in the system is written. Returns the service's folder name.
    /// </summary>
    public static string Stage(SpecChange change, string directory, ServiceDefinition definition, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(definition);
        var folder = directory.Replace('\\', '/').Trim('/');
        var name = folder is "." or "" ? definition.Service.Name : folder.Split('/')[^1];
        var file = Path.Combine(change.Folder, "modelo", name + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, ServiceGenerator.Serialize(definition));
        var relative = Path.GetRelativePath(change.Root, file).Replace('\\', '/');
        var from = $"--from {relative}";

        var steps = Steps(change);
        if (steps.Any(s => s.Command.StartsWith("stratum new ", StringComparison.Ordinal) && s.Command.Contains(from, StringComparison.Ordinal)))
        {
            return name;   // the service is created from that file: rewriting it is enough
        }

        // The model apply of this service goes last: after whatever the design already does to it.
        foreach (var step in steps.Where(s => s.Command.Contains(from, StringComparison.Ordinal)).OrderByDescending(s => s.Index))
        {
            Remove(change, step.Index);
        }

        if (isNew)
        {
            Add(change, null, [$"stratum new {from} -o {folder}"]);
        }
        else
        {
            Add(change, name, [$"stratum model apply {from}"]);
        }

        return name;
    }

    /// <summary>
    /// Adds steps to the design: under the last ### heading if it's the same service (null: ### sistema), or under a new one
    /// at the end of ## Modelo. So the design keeps the order in which they were added, which is the order they run in.
    /// </summary>
    public static void Add(SpecChange change, string? service, IEnumerable<string> commands)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(commands);
        var added = commands.Select(c => c.Trim()).Where(c => c.StartsWith("stratum ", StringComparison.Ordinal)).ToList();
        if (added.Count == 0)
        {
            return;
        }

        var file = Path.Combine(change.Folder, "diseno.md");
        var lines = (File.Exists(file) ? File.ReadAllText(file) : $"# Diseño · {change.Id}\n").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var heading = service ?? SpecChanges.SystemGroup;

        var model = lines.FindIndex(l => string.Equals(l.Trim(), "## Modelo", StringComparison.OrdinalIgnoreCase));
        if (model < 0)
        {
            var decisions = lines.FindIndex(l => l.TrimStart().StartsWith("## ", StringComparison.Ordinal));
            model = decisions < 0 ? lines.Count : decisions;
            lines.InsertRange(model, ["## Modelo", ""]);
        }

        var end = lines.FindIndex(model + 1, l => l.TrimStart().StartsWith("## ", StringComparison.Ordinal));
        if (end < 0)
        {
            end = lines.Count;
        }

        // The last ### heading of ## Modelo that has a command after it: the block the commands go on.
        var lastHeading = -1;
        for (var i = model + 1; i < end; i++)
        {
            if (lines[i].TrimStart().StartsWith("### ", StringComparison.Ordinal))
            {
                lastHeading = i;
            }
        }

        var sameBlock = lastHeading >= 0 && string.Equals(lines[lastHeading].Trim()[4..].Trim(), heading, StringComparison.OrdinalIgnoreCase);
        if (sameBlock)
        {
            // after its last command (or inside its fence, before it closes)
            var insert = -1;
            var inFence = false;
            for (var i = lastHeading + 1; i < end; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    if (inFence)
                    {
                        insert = i;   // the closing fence: the commands go before it
                    }

                    inFence = !inFence;
                }
                else if (trimmed.TrimStart('-', '*').Trim().Trim('`').StartsWith("stratum ", StringComparison.Ordinal) && !inFence)
                {
                    insert = i + 1;
                }
            }

            if (insert >= 0)
            {
                lines.InsertRange(insert, added);
                Write(file, lines);
                return;
            }
        }

        var at = end;
        while (at > model + 1 && lines[at - 1].Trim().Length == 0)
        {
            at--;
        }

        lines.InsertRange(at, ["", $"### {heading}", "", "```bash", .. added, "```", ""]);
        Write(file, lines);
    }

    /// <summary>Removes the design's step number <paramref name="index"/> (as <see cref="Steps"/> counts them), and only it.</summary>
    public static bool Remove(SpecChange change, int index)
    {
        ArgumentNullException.ThrowIfNull(change);
        var found = index >= 0 && index < Steps(change).Count;
        if (found)
        {
            Rewrite(change, s => s.Index == index ? null : s.Command);
        }

        return found;
    }

    /// <summary>The sentence the design template puts under ## Decisiones (a proposal's decisions take its place).</summary>
    public const string DecisionsPlaceholder = "Lo que Stratum no decide por ti: cómo se resuelve, qué se descartó y por qué.";

    /// <summary>
    /// Adds text to ## Decisiones (creating it at the end if missing). The template's sentence goes; what the person
    /// wrote stays, and the new text goes after it.
    /// </summary>
    public static void AddDecisions(SpecChange change, string text)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var file = Path.Combine(change.Folder, "diseno.md");
        var all = (File.Exists(file) ? File.ReadAllText(file) : $"# Diseño · {change.Id}\n").Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = all.IndexOf("\n## Decisiones", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            File.WriteAllText(file, all.TrimEnd() + "\n\n## Decisiones\n\n" + text.Trim() + "\n");
            return;
        }

        var bodyStart = all.IndexOf('\n', start + 1) + 1;
        var next = all.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        var body = (next < 0 ? all[bodyStart..] : all[bodyStart..next]).Replace(DecisionsPlaceholder, string.Empty, StringComparison.Ordinal).Trim();
        var merged = (body.Length > 0 ? body + "\n\n" : string.Empty) + text.Trim();
        File.WriteAllText(file, all[..bodyStart] + "\n" + merged + "\n" + (next < 0 ? string.Empty : "\n" + all[(next + 1)..]));
    }

    /// <summary>
    /// The design commands, for whoever proposes a design (the assistant, Claude Code): forms and examples, in the order
    /// they usually go. Every command is one of these, with the service it acts on (none: ### sistema).
    /// </summary>
    public const string Reference = """
        Comandos del diseño (cada paso es un comando de una línea; "servicio" es la carpeta del servicio, o ninguno para ### sistema):
        - Servicio nuevo (sin servicio): stratum new <Nombre> -o <carpeta> --architecture clean-ddd|vertical-slice
          (usa la arquitectura de los demás servicios; después, en ese servicio: stratum messaging on --broker kafka si habla con otros)
        - Lista de valores: stratum enum add <Nombre> --values "A, B, C"  ·  añadir valores: stratum enum update <Nombre> --values "A, B, C, D" (la lista entera)
        - Valor compuesto (value object): stratum valueobject add <Nombre> --props "Campo:tipo, ..."
        - Entidad: stratum add entity <Nombre> --props "Campo:tipo, Campo:tipo?, Estado:MiEnum, Importe:MiValueObject"
          tipos: string, int, long, decimal, bool, datetime, date, guid; ? = opcional; un enum o value object del servicio por su nombre
        - Datos de una entidad: stratum entity update <Entidad> --props "..." (la lista ENTERA de campos, los de antes y los nuevos)
        - Acción: stratum entity operation add <Entidad> <Acción> [--params "Motivo:string"] [--publish]  (--publish: avisa a otros servicios con <Entidad>.<Acción en pasado>)
        - Estados: stratum entity lifecycle <Entidad> --state <CampoEnum> --transition "Acción: Origen, Origen -> Destino" ... (UN solo paso por entidad, después de todas sus acciones, con todas las transiciones, las de antes también)
        - Regla de un dato: stratum rule set <Entidad>.<Campo> [--min N] [--max N] [--min-length N] [--max-length N] [--format email|url|phone]
          · solo se puede elegir uno que cumpla algo (el campo apunta a una copia de otro servicio): stratum rule set Booking.PlayerId --requires "Status = Active" --requires-message "El jugador no está activo."
        - Avisar de altas, cambios y bajas: stratum events on <Entidad>
        - Escuchar un evento de otro servicio: stratum subscribe <carpeta del publicador> <Entidad>.<Created|Updated|Deleted|Evento de una acción>
        - Copia local de datos de otro servicio: stratum replica add <carpeta del publicador> <Entidad> --fields "Campo, Campo"
        - Cambiar qué datos guarda una copia que ya existe: stratum replica fields <carpeta del publicador> <Entidad> --fields "Campo, Campo" (la lista ENTERA, los de antes y los nuevos)
        - Mensajería (una vez por servicio que publica o escucha): stratum messaging on --broker kafka
        Ejemplo (bookings ya existe; payments es nuevo):
          sistema:  stratum new Payments -o payments --architecture clean-ddd
          payments: stratum messaging on --broker kafka
          payments: stratum valueobject add Money --props "Amount:decimal, Currency:string"
          payments: stratum enum add PaymentStatus --values "Pending, Captured, Failed"
          payments: stratum add entity Payment --props "BookingId:guid, Amount:Money, Status:PaymentStatus"
          payments: stratum entity operation add Payment Capture --publish
          payments: stratum entity lifecycle Payment --state Status --transition "Capture: Pending -> Captured"
          payments: stratum subscribe bookings Booking.Created
          bookings: stratum subscribe payments Payment.Captured
        La lógica (qué hace un handler, una regla entre entidades) no es un comando: va a ## Decisiones y a las tareas.
        """;

    /// <summary>The text of ## Decisiones (or empty).</summary>
    public static string Decisions(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var file = Path.Combine(change.Folder, "diseno.md");
        if (!File.Exists(file))
        {
            return string.Empty;
        }

        var text = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = text.IndexOf("\n## Decisiones", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return string.Empty;
        }

        var body = text[(text.IndexOf('\n', start + 1) + 1)..];
        var next = body.IndexOf("\n## ", StringComparison.Ordinal);
        return (next < 0 ? body : body[..next]).Trim();
    }

    /// <summary>A command line as words: "…" or '…' keep their spaces.</summary>
    public static IReadOnlyList<string> Tokens(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var words = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var any = false;
        foreach (var c in command)
        {
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                any = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0 || any)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0 || any)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    /// <summary>A value for a command line: in quotes if it has spaces or commas.</summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length == 0 || value.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '>' or '<' or '|')
            ? $"\"{value.Replace("\"", string.Empty, StringComparison.Ordinal)}\""
            : value;
    }

    /// <summary>
    /// A model saved from the Studio (0.90): its file, compared with the service in the system (nothing, for a service the
    /// change creates). It holds every change of the service, so the sentences are the whole of it.
    /// </summary>
    private static IReadOnlyList<ModelChange> Saved(SpecChange change, string? service, string command, ref string text)
    {
        var w = Tokens(command).ToList();
        var from = w.IndexOf("--from") is >= 0 and var i && i + 1 < w.Count ? w[i + 1] : null;
        if (from is null)
        {
            return [];
        }

        var file = Path.GetFullPath(Path.Combine(change.Root, from));
        if (!File.Exists(file))
        {
            text += " · falta el archivo " + from;
            return [];
        }

        ServiceDefinition after;
        try
        {
            after = ServiceGenerator.Deserialize(File.ReadAllText(file));
        }
        catch (Exception e) when (e is StratumException or System.Text.Json.JsonException or IOException)
        {
            text += " · " + from + " no se puede leer";
            return [];
        }

        ServiceDefinition? before = null;
        if (w.Contains("model"))
        {
            var folder = w.IndexOf("--path") is >= 0 and var p && p + 1 < w.Count ? w[p + 1] : service;
            before = AspireGenerator.Discover(change.Root).FirstOrDefault(s =>
                string.Equals(s.RelativeDirectory.Replace('\\', '/').Trim('/').Split('/')[^1], folder, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Definition.Service.Name, folder, StringComparison.OrdinalIgnoreCase))?.Definition;
            text = $"Modelo de {after.Service.Name} editado en el Studio";
        }
        else
        {
            text = $"Servicio nuevo {after.Service.Name} diseñado en el Studio{(w.IndexOf("-o") is >= 0 and var o && o + 1 < w.Count ? $" (carpeta {w[o + 1]})" : string.Empty)}";
        }

        return ModelDiff.Compare(before ?? Empty(after), after);
    }

    /// <summary>The same service with nothing in it: what a new one is compared with, so its contents are said too.</summary>
    private static ServiceDefinition Empty(ServiceDefinition definition)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(ServiceGenerator.Serialize(definition))!.AsObject();
        node.Remove("messaging");
        foreach (var key in new[] { "entities", "subscriptions", "enums", "types" })
        {
            node[key] = new System.Text.Json.Nodes.JsonArray();
        }

        return ServiceGenerator.Deserialize(node.ToJsonString());
    }

    /// <summary>A command in words ("Entidad Payment: …"), as the design list shows it.</summary>
    public static string Describe(string command, out string kind)
    {
        (kind, var text) = Describe(command);
        return text;
    }

    private static (string Kind, string Text) Describe(string command)
    {
        var w = Tokens(command).Skip(1).ToList();   // without "stratum"
        string? Option(string name) => w.IndexOf(name) is >= 0 and var i && i + 1 < w.Count ? w[i + 1] : null;
        string Arg(int i) => i < w.Count ? w[i] : "?";
        string Props(string? spec) => spec is null ? string.Empty : string.Join(", ", spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split(':', 2) is [var n, var t] ? $"{n} ({TypeName(t.TrimEnd('?'))}{(t.EndsWith('?') ? ", opcional" : string.Empty)})" : p));

        return (Arg(0), Arg(1)) switch
        {
            ("new", "--from") => ("model", "Servicio nuevo diseñado en el Studio"),
            ("model", "apply") => ("model", "Modelo editado en el Studio"),
            ("new", var name) => ("service", $"Servicio nuevo {name}{(Option("-o") ?? Option("--output")) switch { { } o => $" (carpeta {o})", _ => string.Empty }}"),
            ("messaging", "on") => ("messaging", $"Habla con otros servicios ({Option("--broker") ?? "kafka"})"),
            ("add", "entity") => ("entity", $"Entidad {Arg(2)}: {Props(Option("--props"))}"),
            ("entity", "update") => ("properties", $"Datos de {Arg(2)}: {Props(Option("--props"))}"),
            ("entity", "operation") when Arg(2) == "add" => ("action",
                $"Acción {Arg(4)} en {Arg(3)}{(Option("--params") is { } p ? $" · pide {Props(p)}" : string.Empty)}{(w.Contains("--publish") ? " · avisa a otros servicios" : string.Empty)}"),
            ("entity", "lifecycle") => ("states", $"Estados de {Arg(2)} ({Option("--state") ?? "?"}): {string.Join(" · ", Transitions(w))}"),
            ("enum", "add") => ("values", $"Lista de valores {Arg(2)}: {Option("--values")}"),
            ("enum", "update") => ("values", $"Lista de valores {Arg(2)}: {Option("--values")}"),
            ("valueobject", "add") => ("valueobject", $"Valor compuesto {Arg(2)}: {Props(Option("--props"))}"),
            ("events", "on") => ("publish", $"Avisa de altas, cambios y bajas de {string.Join(", ", w.Skip(2).TakeWhile(x => !x.StartsWith("--", StringComparison.Ordinal)))}"),
            ("subscribe", var publisher) => ("listen", $"Escucha {Arg(2)} de {publisher}"),
            ("replica", "add") => ("replica", $"Copia de {Arg(3)} de {Arg(2)}{(Option("--fields") is { } f ? $": {f}" : string.Empty)}"),
            ("replica", "fields") => ("replica", $"La copia de {Arg(3)} de {Arg(2)} pasa a guardar: {Option("--fields") ?? "todo"}"),
            ("process", "set") => ("process", ProcessText(w)),
            ("process", "remove") => ("process", $"Quita el proceso {Arg(2)}"),
            ("access", "set") => ("access", $"Permisos de {Arg(2)}: {Arg(3).Replace(",", ", ", StringComparison.Ordinal)}: {(w.Contains("--public") ? "cualquiera, sin iniciar sesión" : w.Contains("--nobody") ? "nadie" : string.Join("; ", new[] { Option("--roles"), Option("--own") is { } mine ? $"{mine} (solo lo suyo)" : null }.OfType<string>()))}"),
            ("access", "owner") => ("access", $"Cada {Arg(2)} es de quien diga su {Arg(3)}"),
            ("access", "off") => ("access", $"Quita los permisos de {Arg(2)}: cualquiera con sesión puede todo"),
            ("rule", "set") => ("rule", $"Regla de {Arg(2)}: {RuleText(w)}"),
            _ => ("other", command),
        };
    }

    private static string ProcessText(List<string> w)
    {
        IEnumerable<string> All(string name) => Enumerable.Range(0, w.Count - 1).Where(i => w[i] == name).Select(i => w[i + 1]);
        try
        {
            var process = Flows.From(w[2], All("--entity").FirstOrDefault() ?? "?", All("--starts").FirstOrDefault(), All("--step"), All("--on"));
            return $"Proceso {process.Name}. {string.Join(" · ", Flows.Describe(process).Select(l => l.Trim()))}".Replace(": · ", ": ", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is StratumException or ArgumentOutOfRangeException)
        {
            return $"Proceso {w.ElementAtOrDefault(2)}";   // the plan says what's wrong with it
        }
    }

    private static IEnumerable<string> Transitions(IReadOnlyList<string> w)
    {
        for (var i = 0; i < w.Count - 1; i++)
        {
            if (w[i] == "--transition" && w[i + 1].Split(':', 2) is [var op, var path] && path.Split("->") is [var from, var to])
            {
                yield return $"{from.Trim()} ▸ {op.Trim()} ▸ {to.Trim()}";
            }
        }
    }

    private static string RuleText(IReadOnlyList<string> w)
    {
        var parts = new List<string>();
        if (w.Contains("--unique"))
        {
            parts.Add("único");
        }

        w = [.. w.Where(x => x != "--unique")];
        for (var i = 3; i < w.Count - 1; i += 2)
        {
            parts.Add(w[i] switch
            {
                "--min" => $"mínimo {w[i + 1]}",
                "--max" => $"máximo {w[i + 1]}",
                "--min-length" => $"al menos {w[i + 1]} letras",
                "--max-length" => $"como mucho {w[i + 1]} letras",
                "--format" => $"formato {w[i + 1]}",
                "--pattern" => $"patrón {w[i + 1]}",
                "--requires" => $"solo con {w[i + 1]}",
                "--requires-message" => $"si no, «{w[i + 1]}»",
                _ => $"{w[i]} {w[i + 1]}",
            });
        }

        return string.Join(", ", parts);
    }

    private static void Fold(List<Working> services, string? heading, IReadOnlyList<string> tokens)
    {
        var w = tokens.Skip(1).ToList();
        string? Option(string name) => w.IndexOf(name) is >= 0 and var i && i + 1 < w.Count ? w[i + 1] : null;
        if (w.Count < 2)
        {
            return;
        }

        if (w[0] == "new")
        {
#pragma warning disable CA1308 // a folder name, in lower case
            var folder = Option("-o") ?? Option("--output") ?? w[1].ToLowerInvariant();
#pragma warning restore CA1308
            if (services.All(s => !string.Equals(s.Name, folder, StringComparison.OrdinalIgnoreCase)))
            {
                services.Add(new Working(folder, true) { Architecture = Option("--architecture") });
            }

            return;
        }

        var service = services.FirstOrDefault(s => string.Equals(s.Name, heading, StringComparison.OrdinalIgnoreCase));
        if (service is null)
        {
            return;
        }

        var enums = service.Enums.Keys.ToList();
        var types = service.ValueObjects;
        WorkingEntity? Entity(string name) => service.Entities.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
        switch (w[0], w[1])
        {
            case ("messaging", "on"):
                service.Messaging = true;
                break;
            case ("add", "entity") when w.Count > 2:
                if (Entity(w[2]) is null)
                {
                    service.Entities.Add(new WorkingEntity(w[2]) { Properties = [.. PropertyTypes.Parse(Option("--props") ?? string.Empty, enums, types)] });
                }

                break;
            case ("entity", "update") when w.Count > 2 && Entity(w[2]) is { } updated:
                updated.Properties = [.. PropertyTypes.Parse(Option("--props") ?? string.Empty, enums, types)];
                break;
            case ("entity", "operation") when w.Count > 4 && w[2] == "add" && Entity(w[3]) is { } acting:
                if (!acting.Operations.Contains(w[4]))   // already there, if the design is applied
                {
                    acting.Operations.Add(w[4]);
                }

                if (w.Contains("--publish") && (Option("--event") ?? ModelRules.DefaultEvent(w[3], w[4])) is var told && !acting.PublishedOperations.Contains(told))
                {
                    acting.PublishedOperations.Add(told);
                }

                break;
            case ("entity", "lifecycle") when w.Count > 2 && Entity(w[2]) is { } living && Option("--state") is { } state:
                var transitions = new List<LifecycleTransition>();
                for (var i = 0; i < w.Count - 1; i++)
                {
                    if (w[i] == "--transition" && w[i + 1].Split(':', 2) is [var op, var path] && path.Split("->") is [var from, var to])
                    {
                        transitions.Add(new LifecycleTransition { Operation = op.Trim(), From = [.. from.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)], To = to.Trim() });
                    }
                }

                living.Lifecycle = new LifecycleDefinition { Property = state, Transitions = transitions };
                break;
            case ("enum", "add" or "update") when w.Count > 2:
                service.Enums[w[2]] = [.. (Option("--values") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
                break;
            case ("valueobject", "add") when w.Count > 2:
                if (!service.ValueObjects.Contains(w[2]))
                {
                    service.ValueObjects.Add(w[2]);
                }

                break;
            case ("replica", "add" or "fields") when w.Count > 3:
                if (!service.Replicas.Contains(w[3]))
                {
                    service.Replicas.Add(w[3]);
                }

                // Without --fields, everything it publishes.
                var owner = w[2].Replace('\\', '/').TrimEnd('/').Split('/')[^1];
                service.Copies[w[3]] = (owner, Option("--fields") is { } chosen
                    ? [.. chosen.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)]
                    : services.FirstOrDefault(s => string.Equals(s.Name, owner, StringComparison.OrdinalIgnoreCase))?.Entities.FirstOrDefault(e => e.Name == w[3])?.Properties.Select(p => p.Name).ToList() ?? []);

                break;
            case ("events", "on"):
                foreach (var name in w.Skip(1).TakeWhile(x => !x.StartsWith("--", StringComparison.Ordinal)))
                {
                    if (Entity(name) is { } published)
                    {
                        published.Publishes = true;
                    }
                }

                break;
        }
    }

    private static void Write(string file, List<string> lines)
    {
        // no run of blank lines longer than one
        var text = new StringBuilder();
        var blank = 0;
        foreach (var line in lines)
        {
            blank = line.Trim().Length == 0 ? blank + 1 : 0;
            if (blank <= 1)
            {
                text.Append(line).Append('\n');
            }
        }

        File.WriteAllText(file, text.ToString().TrimEnd() + "\n");
    }

    private sealed class Working(string name, bool isNew)
    {
        public string Name { get; } = name;

        public bool IsNew { get; } = isNew;

        public bool Messaging { get; set; }

        public string? Architecture { get; set; }

        public List<WorkingEntity> Entities { get; init; } = [];

        public Dictionary<string, List<string>> Enums { get; init; } = new(StringComparer.Ordinal);

        public List<string> ValueObjects { get; init; } = [];

        /// <summary>The entities of other services it has a local copy of.</summary>
        public List<string> Replicas { get; init; } = [];

        public Dictionary<string, (string Publisher, List<string> Fields)> Copies { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed class WorkingEntity(string name)
    {
        public string Name { get; } = name;

        public List<PropertyDefinition> Properties { get; set; } = [];

        public List<string> Operations { get; init; } = [];

        public LifecycleDefinition? Lifecycle { get; set; }

        public bool Publishes { get; set; }

        public List<string> PublishedOperations { get; init; } = [];
    }
}
