using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>What a rule checks.</summary>
public static class RuleKinds
{
    /// <summary>No service depends on itself through others (A listens to B, B to C, C to A).</summary>
    public const string Cycles = "cycles";

    /// <summary>No service uses another one's code: only its events.</summary>
    public const string Isolation = "isolation";

    /// <summary>clean-ddd: Domain depends on nobody, Application only on Domain, and none of them on the database, the web or the broker.</summary>
    public const string Layers = "layers";

    /// <summary>A service only depends on the services in the list (none: on nobody).</summary>
    public const string Only = "only";

    /// <summary>A service never depends on the ones in the list.</summary>
    public const string Never = "never";

    /// <summary>A package or a namespace nobody uses.</summary>
    public const string Forbid = "forbid";

    /// <summary>Data that never leaves its service in an event (Email, Phone).</summary>
    public const string Private = "private";

    public static IReadOnlyList<string> All { get; } = [Cycles, Isolation, Layers, Only, Never, Forbid, Private];
}

/// <summary>A service a rule lets off, and why: an exception without a reason isn't one.</summary>
public sealed record RuleException
{
    [JsonPropertyName("service")]
    public required string Service { get; init; }

    [JsonPropertyName("because")]
    public required string Because { get; init; }
}

/// <summary>A decision about the architecture that is checked (stratum.rules.json).</summary>
public sealed record ArchitectureRule
{
    /// <summary>"A1": what the messages and the commands call it.</summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>The services it's about; none: all of them.</summary>
    [JsonPropertyName("services")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Services { get; init; }

    /// <summary>What it talks about: services (only, never), packages or namespaces (forbid), data (private).</summary>
    [JsonPropertyName("targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Targets { get; init; }

    /// <summary>Why it was decided: who breaks it reads this.</summary>
    [JsonPropertyName("because")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Because { get; init; }

    /// <summary>It's said, but it doesn't stop anything.</summary>
    [JsonPropertyName("warning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Warning { get; init; }

    [JsonPropertyName("except")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RuleException>? Except { get; init; }
}

/// <summary>Something that breaks a rule.</summary>
/// <param name="Service">The service's folder; null for the system.</param>
/// <param name="File">Relative to the system, when it's in a file of yours.</param>
public sealed record RuleViolation(ArchitectureRule Rule, string? Service, string Es, string En, string? File = null, int Line = 0)
{
    /// <summary>The same problem, before and after a change (a line may move).</summary>
    public string Key => $"{Rule.Id}|{Service}|{Es}|{File}";
}

/// <summary>
/// The rules of the architecture (0.99): decisions like "notifications only listens to bookings and payments" or "nobody
/// uses AutoMapper", in a file of the system (stratum.rules.json) that Stratum checks against the models and the code: in
/// the plan of a change (which isn't applied if it breaks one), in the CI and in stratum check. Assistants read them first.
/// </summary>
public static partial class ArchitectureRules
{
    public const string FileName = "stratum.rules.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // What the inner layers of clean-ddd never touch.
    private static readonly string[] OuterNamespaces = ["Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "Npgsql", "Microsoft.Data.SqlClient", "Confluent.Kafka", "Azure.Messaging", "StackExchange.Redis"];

    private sealed class RulesFile
    {
        [JsonPropertyName("rules")]
        public List<ArchitectureRule> Rules { get; init; } = [];
    }

    /// <summary>The system of a folder: the folder itself, or the one above when it's a service of a system.</summary>
    public static string SystemOf(string path)
    {
        var full = Path.GetFullPath(path);
        return ServiceGenerator.FindDefinition(full) is not null && Path.GetDirectoryName(full) is { } parent && !File.Exists(Path.Combine(full, FileName))
               && (File.Exists(Path.Combine(parent, FileName)) || Directory.EnumerateDirectories(parent, "*.AppHost").Any()) ? parent : full;
    }

    public static bool Exist(string root) => File.Exists(Path.Combine(root, FileName));

    public static IReadOnlyList<ArchitectureRule> Load(string root)
    {
        var file = Path.Combine(root, FileName);
        if (!File.Exists(file))
        {
            return [];
        }

        try
        {
            var rules = (JsonSerializer.Deserialize<RulesFile>(File.ReadAllText(file), Json) ?? new RulesFile()).Rules;
            var used = rules.Select(r => r.Id).Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. rules.Select(r => r.Id.Length > 0 ? Validate(r) : Validate(r with { Id = NextId(used) }))];
        }
        catch (JsonException ex)
        {
            throw new StratumException($"{FileName} no se puede leer: {ex.Message}");
        }
    }

    public static void Save(string root, IReadOnlyList<ArchitectureRule> rules) =>
        File.WriteAllText(Path.Combine(root, FileName), JsonSerializer.Serialize(new RulesFile { Rules = [.. rules] }, Json).ReplaceLineEndings("\n") + "\n");

    /// <summary>The ones worth having from the first day: no circles, nobody in another's code, and the layers.</summary>
    public static IReadOnlyList<ArchitectureRule> Recommended { get; } =
    [
        // A warning: a process with events (book, pay, confirm) has a circle, and it's right.
        new() { Id = "A1", Kind = RuleKinds.Cycles, Warning = true, Because = "Quien cambia un evento de uno tiene que mirar el otro. En un proceso (reservar, pagar, confirmar) es normal; si no lo es, sobra una dependencia." },
        new() { Id = "A2", Kind = RuleKinds.Isolation, Because = "Un servicio solo conoce de otro sus eventos: así cada uno cambia por dentro sin avisar." },
        new() { Id = "A3", Kind = RuleKinds.Layers, Because = "Las reglas del negocio no dependen de la base de datos, la web ni el broker." },
    ];

    /// <summary>Adds a rule. Returns it, with its id.</summary>
    public static ArchitectureRule Add(string root, ArchitectureRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var rules = Load(root).ToList();
        if (rule.Kind is RuleKinds.Cycles or RuleKinds.Isolation or RuleKinds.Layers && rules.Any(r => r.Kind == rule.Kind))
        {
            throw new StratumException($"Esa regla ya está: {rules.First(r => r.Kind == rule.Kind).Id}.");
        }

        var system = SpecChanges.Services(root);
        var services = rule.Services?.Select(s => Known(system, s)).ToList();
        var targets = rule.Kind is RuleKinds.Only or RuleKinds.Never ? rule.Targets?.Select(s => Known(system, s)).ToList() : rule.Targets;
        var added = Validate(rule with { Id = NextId(rules.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)), Services = services is { Count: > 0 } ? services : null, Targets = targets });
        rules.Add(added);
        Save(root, rules);
        return added;
    }

    public static ArchitectureRule Remove(string root, string id)
    {
        var rules = Load(root);
        var rule = Find(rules, id);
        Save(root, [.. rules.Where(r => r != rule)]);
        return rule;
    }

    /// <summary>Lets a service off a rule, saying why.</summary>
    public static ArchitectureRule Allow(string root, string id, string service, string because)
    {
        if (string.IsNullOrWhiteSpace(because))
        {
            throw new StratumException("Una excepción necesita su motivo: --because \"…\".");
        }

        var rules = Load(root).ToList();
        var rule = Find(rules, id);
        var name = Known(SpecChanges.Services(root), service);
        var updated = rule with { Except = [.. (rule.Except ?? []).Where(e => e.Service != name), new RuleException { Service = name, Because = because.Trim() }] };
        rules[rules.IndexOf(rule)] = updated;
        Save(root, rules);
        return updated;
    }

    /// <summary>A rule in words.</summary>
    public static (string Es, string En) Describe(ArchitectureRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var who = rule.Services is { Count: > 0 } s ? string.Join(", ", s) : null;
        var what = string.Join(", ", rule.Targets ?? []);
        return rule.Kind switch
        {
            RuleKinds.Cycles => ("Ningún servicio depende en círculo de otros", "No service depends on others in a circle"),
            RuleKinds.Isolation => ($"{who ?? "Ningún servicio"} {(who is null ? "usa" : "no usa")} el código de otro: solo sus eventos", $"{who ?? "No service"} {(who is null ? "uses" : "never uses")} another one's code: only its events"),
            RuleKinds.Layers => ($"Las capas de {who ?? "cada servicio"}: el dominio y la aplicación no conocen la base de datos, la web ni el broker", $"The layers of {who ?? "each service"}: the domain and the application don't know the database, the web or the broker"),
            RuleKinds.Only => what.Length == 0 ? ($"{who} no depende de ningún servicio", $"{who} depends on no service") : ($"{who} solo puede depender de {what}", $"{who} can only depend on {what}"),
            RuleKinds.Never => ($"{who ?? "Ningún servicio"} {(who is null ? "depende" : "no depende")} de {what}", $"{who ?? "No service"} {(who is null ? "depends" : "never depends")} on {what}"),
            RuleKinds.Forbid => ($"{who ?? "Nadie"} {(who is null ? "usa" : "no usa")} {what}", $"{who ?? "Nobody"} {(who is null ? "uses" : "never uses")} {what}"),
            RuleKinds.Private => ($"{what} no sale{((rule.Targets?.Count ?? 0) > 1 ? "n" : string.Empty)} {(who is null ? "de su servicio" : $"de {who}")} en ningún evento", $"{what} never leave{((rule.Targets?.Count ?? 0) > 1 ? string.Empty : "s")} {who ?? "its service"} in an event"),
            _ => (rule.Kind, rule.Kind),
        };
    }

    /// <summary>What a service depends on: the ones it listens to and the ones it copies data from.</summary>
    public static IReadOnlyList<(string Service, string Es, string En)> Dependencies(ServiceDefinition service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return
        [
            .. (service.Subscriptions ?? []).GroupBy(s => s.Service)
                .Select(g => (g.Key, $"escucha {string.Join(", ", g.Select(s => s.EventClass))}", $"listens to {string.Join(", ", g.Select(s => s.EventClass))}")),
            .. (service.Replicas ?? []).GroupBy(r => r.Service)
                .Select(g => (g.Key, $"copia {string.Join(", ", g.Select(r => r.Entity))}", $"copies {string.Join(", ", g.Select(r => r.Entity))}")),
        ];
    }

    /// <summary>Everything that breaks a rule of the system.</summary>
    public static IReadOnlyList<RuleViolation> Check(string root) => Check(root, Load(root));

    /// <summary>With the rules of another folder (a change is checked on a copy, with the rules of the system).</summary>
    public static IReadOnlyList<RuleViolation> Check(string root, IReadOnlyList<ArchitectureRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Count == 0)
        {
            return [];
        }

        var full = Path.GetFullPath(root);
        var system = SpecChanges.Services(full);
        var found = new List<RuleViolation>();
        foreach (var rule in rules)
        {
            found.AddRange(rule.Kind switch
            {
                RuleKinds.Cycles => Cycles(rule, system),
                RuleKinds.Isolation => Isolation(rule, full, system),
                RuleKinds.Layers => Layers(rule, full, system),
                RuleKinds.Only or RuleKinds.Never => Depends(rule, system),
                RuleKinds.Forbid => Forbidden(rule, full, system),
                RuleKinds.Private => Private(rule, system),
                _ => [],
            });
        }

        return [.. found.Where(v => v.Service is null || !(v.Rule.Except ?? []).Any(e => Is(system, v.Service, e.Service)))];
    }

    private static IEnumerable<RuleViolation> Cycles(ArchitectureRule rule, IReadOnlyList<AspireService> system)
    {
        // Each circle once, from its first service in alphabetical order. An exception takes the service out of the graph.
        var names = system.Select(s => s.Definition.Service.Name).ToHashSet(StringComparer.Ordinal);
        var off = (rule.Except ?? []).Select(e => SpecChanges.ResolveService(system, e.Service)?.Definition.Service.Name ?? e.Service).ToHashSet(StringComparer.Ordinal);
        var graph = system.Where(s => !off.Contains(s.Definition.Service.Name)).ToDictionary(s => s.Definition.Service.Name,
            s => Dependencies(s.Definition).Select(d => d.Service).Where(d => names.Contains(d) && !off.Contains(d)).Distinct().Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in graph.Keys.Order(StringComparer.Ordinal))
        {
            if (Shortest(graph, start) is not { } path || !seen.Add(string.Join('|', path.Order(StringComparer.Ordinal))))
            {
                continue;
            }

            var circle = string.Join(" → ", path.Append(start));
            yield return new(rule, null, $"{circle}: dependen en círculo", $"{circle}: they depend on each other in a circle");
        }
    }

    // The shortest way from a service back to itself.
    private static List<string>? Shortest(Dictionary<string, List<string>> graph, string start)
    {
        var from = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<string>([start]);
        while (queue.TryDequeue(out var current))
        {
            foreach (var next in graph[current])
            {
                if (next == start)
                {
                    var path = new List<string> { current };
                    while (path[0] != start)
                    {
                        path.Insert(0, from[path[0]]);
                    }

                    return path;
                }

                if (from.TryAdd(next, current))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return null;
    }

    private static IEnumerable<RuleViolation> Isolation(ArchitectureRule rule, string root, IReadOnlyList<AspireService> system)
    {
        foreach (var service in About(rule, system))
        {
            var folder = Path.GetFullPath(Path.Combine(root, service.RelativeDirectory));
            foreach (var other in system.Where(o => o != service))
            {
                var foreign = Path.GetFullPath(Path.Combine(root, other.RelativeDirectory)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (var project in Projects(folder))
                {
                    foreach (var (path, line) in References(project).Where(r => r.Path.StartsWith(foreign, StringComparison.OrdinalIgnoreCase)))
                    {
                        yield return new(rule, Folder(service),
                            $"{Path.GetFileName(project)} usa el código de {Folder(other)} ({Path.GetFileName(path)})",
                            $"{Path.GetFileName(project)} uses the code of {Folder(other)} ({Path.GetFileName(path)})", Relative(root, project), line);
                    }
                }
            }
        }
    }

    private static IEnumerable<RuleViolation> Layers(ArchitectureRule rule, string root, IReadOnlyList<AspireService> system)
    {
        foreach (var service in About(rule, system).Where(s => s.Definition.Architecture == Architectures.CleanDdd))
        {
            var name = service.Definition.Service.Name;
            var source = Path.Combine(root, service.RelativeDirectory, "src");
            foreach (var (layer, allowed) in new[] { ("Domain", Array.Empty<string>()), ("Application", ["Domain"]) })
            {
                var folder = Path.Combine(source, $"{name}.{layer}");
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                var (es, en) = layer == "Domain" ? ("El dominio", "The domain") : ("La aplicación", "The application");
                foreach (var project in Projects(folder))
                {
                    foreach (var (path, line) in References(project))
                    {
                        var used = Path.GetFileNameWithoutExtension(path);
                        if (used.StartsWith(name + ".", StringComparison.Ordinal) && !allowed.Contains(used[(name.Length + 1)..]) && used != $"{name}.{layer}")
                        {
                            yield return new(rule, Folder(service), $"{es} usa {used}", $"{en} uses {used}", Relative(root, project), line);
                        }
                    }

                    foreach (var (package, line) in Packages(project).Where(p => OuterNamespaces.Any(o => Within(p.Name, o))))
                    {
                        yield return new(rule, Folder(service), $"{es} usa el paquete {package}", $"{en} uses the package {package}", Relative(root, project), line);
                    }
                }

                foreach (var (file, used, line) in Usings(folder).Where(u => OuterNamespaces.Any(o => Within(u.Namespace, o))
                    || (u.Namespace.StartsWith(name + ".", StringComparison.Ordinal) && Outer(u.Namespace[(name.Length + 1)..].Split('.')[0], layer))))
                {
                    yield return new(rule, Folder(service), $"{es} usa {used}", $"{en} uses {used}", Relative(root, file), line);
                }
            }
        }

        static bool Outer(string part, string layer) => part is "Infrastructure" or "Api" || (part == "Application" && layer == "Domain");
    }

    private static IEnumerable<RuleViolation> Depends(ArchitectureRule rule, IReadOnlyList<AspireService> system)
    {
        foreach (var service in About(rule, system))
        {
            foreach (var (on, es, en) in Dependencies(service.Definition))
            {
                var listed = (rule.Targets ?? []).Any(t => string.Equals(t, on, StringComparison.OrdinalIgnoreCase)
                    || SpecChanges.ResolveService(system, t)?.Definition.Service.Name == on);
                if (listed == (rule.Kind == RuleKinds.Never))
                {
                    yield return new(rule, Folder(service), $"depende de {on}: {es}", $"depends on {on}: {en}");
                }
            }
        }
    }

    private static IEnumerable<RuleViolation> Forbidden(ArchitectureRule rule, string root, IReadOnlyList<AspireService> system)
    {
        foreach (var service in About(rule, system))
        {
            var folder = Path.Combine(root, service.RelativeDirectory);
            foreach (var target in rule.Targets ?? [])
            {
                foreach (var project in Projects(folder))
                {
                    foreach (var (package, line) in Packages(project).Where(p => Within(p.Name, target)))
                    {
                        yield return new(rule, Folder(service), $"usa el paquete {package}", $"uses the package {package}", Relative(root, project), line);
                    }
                }

                foreach (var (file, used, line) in Usings(folder).Where(u => Within(u.Namespace, target)))
                {
                    yield return new(rule, Folder(service), $"usa {used}", $"uses {used}", Relative(root, file), line);
                }
            }
        }
    }

    private static IEnumerable<RuleViolation> Private(ArchitectureRule rule, IReadOnlyList<AspireService> system)
    {
        foreach (var service in About(rule, system))
        {
            foreach (var published in IntegrationEvents.Of(service.Definition))
            {
                foreach (var path in Paths(IntegrationEvents.Payload(service.Definition, published), string.Empty)
                    .Where(p => (rule.Targets ?? []).Any(t => string.Equals(p, t, StringComparison.OrdinalIgnoreCase) || p.EndsWith("." + t, StringComparison.OrdinalIgnoreCase))))
                {
                    yield return new(rule, Folder(service), $"{published.EventClass} lleva {path}", $"{published.EventClass} carries {path}");
                }
            }
        }

        static IEnumerable<string> Paths(IEnumerable<PropertyDefinition> properties, string prefix) =>
            properties.SelectMany(p => (p.Fields is { Count: > 0 } fields ? Paths(fields, $"{prefix}{p.Name}.") : []).Prepend(prefix + p.Name));
    }

    // ---- what the code says ----

    private static IEnumerable<AspireService> About(ArchitectureRule rule, IReadOnlyList<AspireService> system) =>
        rule.Services is { Count: > 0 } names ? system.Where(s => names.Any(n => Is(system, Folder(s), n))) : system;

    private static bool Is(IReadOnlyList<AspireService> system, string folder, string name) =>
        SpecChanges.ResolveService(system, name) is { } service && Folder(service) == folder;

    private static string Folder(AspireService service) => service.RelativeDirectory.Replace('\\', '/').TrimEnd('/') is "." or "" ? service.Definition.Service.Name : service.RelativeDirectory.Replace('\\', '/').TrimEnd('/');

    private static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    private static bool Within(string name, string target) =>
        string.Equals(name, target, StringComparison.OrdinalIgnoreCase) || name.StartsWith(target.TrimEnd('.', '*') + ".", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Files(string folder, string pattern) =>
        Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(folder, f).Split('/', '\\').Any(p => p is "bin" or "obj" or "node_modules")).Order(StringComparer.Ordinal);

    private static IEnumerable<string> Projects(string folder) => Files(folder, "*.csproj");

    private static IEnumerable<(string Path, int Line)> References(string project) =>
        Items(project, "ProjectReference", "Compile").Where(i => i.Include.Contains("..", StringComparison.Ordinal) || i.Item == "ProjectReference")
            .Select(i => (System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(project)!, Plain(i.Include))), i.Line));

    // A path with a wildcard, up to it: it says whose folder it is.
    private static string Plain(string include)
    {
        var path = include.Replace('\\', '/');
        var star = path.IndexOf('*', StringComparison.Ordinal);
        return star < 0 ? path : path[..star];
    }

    private static IEnumerable<(string Name, int Line)> Packages(string project) => Items(project, "PackageReference", "FrameworkReference").Select(i => (i.Include, i.Line));

    private static List<(string Item, string Include, int Line)> Items(string project, params string[] names)
    {
        try
        {
            return [.. XDocument.Load(project, LoadOptions.SetLineInfo).Descendants()
                .Where(e => names.Contains(e.Name.LocalName) && e.Attribute("Include") is not null)
                .Select(e => (e.Name.LocalName, e.Attribute("Include")!.Value, ((System.Xml.IXmlLineInfo)e).LineNumber))];
        }
        catch (System.Xml.XmlException)
        {
            return [];   // half written: the build says it
        }
    }

    private static IEnumerable<(string File, string Namespace, int Line)> Usings(string folder)
    {
        foreach (var file in Files(folder, "*.cs"))
        {
            var number = 0;
            foreach (var line in File.ReadLines(file))
            {
                number++;
                if (UsingLine().Match(line) is { Success: true } match)
                {
                    yield return (file, match.Groups["name"].Value, number);
                }
            }
        }
    }

    private static ArchitectureRule Find(IReadOnlyList<ArchitectureRule> rules, string id) =>
        rules.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new StratumException($"No hay ninguna regla {id}. {(rules.Count == 0 ? $"El sistema no tiene reglas todavía ({FileName})." : $"Hay: {string.Join(", ", rules.Select(r => r.Id))}.")}");

    private static string Known(IReadOnlyList<AspireService> system, string service) =>
        SpecChanges.ResolveService(system, service) is { } found ? Folder(found)
            : throw new StratumException($"El sistema no tiene ningún servicio {service}. Tiene: {string.Join(", ", system.Select(Folder))}.");

    private static string NextId(HashSet<string> used)
    {
        for (var n = 1; ; n++)
        {
            if (used.Add($"A{n}"))
            {
                return $"A{n}";
            }
        }
    }

    private static ArchitectureRule Validate(ArchitectureRule rule)
    {
        if (!RuleKinds.All.Contains(rule.Kind))
        {
            throw new StratumException($"{FileName}: la regla {rule.Id} es de un tipo que Stratum no conoce ({rule.Kind}). Tipos: {string.Join(", ", RuleKinds.All)}.");
        }

        if (rule.Kind == RuleKinds.Only && rule.Services is not { Count: > 0 })
        {
            throw new StratumException($"La regla {rule.Id} ({rule.Kind}) necesita decir de qué servicio habla.");
        }

        return rule.Kind is RuleKinds.Never or RuleKinds.Forbid or RuleKinds.Private && rule.Targets is not { Count: > 0 }
            ? throw new StratumException($"La regla {rule.Id} ({rule.Kind}) necesita decir de qué habla: {(rule.Kind == RuleKinds.Never ? "servicios" : rule.Kind == RuleKinds.Forbid ? "paquetes o namespaces" : "datos")}.")
            : rule;
    }

    [GeneratedRegex(@"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:\w+\s*=\s*)?(?:global::)?(?<name>[A-Za-z_][\w.]*)\s*;")]
    private static partial Regex UsingLine();
}
