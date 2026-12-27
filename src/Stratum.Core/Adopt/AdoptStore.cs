using System.Text.RegularExpressions;
using Stratum.Core.Generation;

namespace Stratum.Core.Adopt;

/// <summary>What an AI says of a line that Stratum didn't understand (1.4).</summary>
/// <param name="Kind">endpoint, publishes, listens, call or entity.</param>
/// <param name="Name">GET /orders/{id}; the event; GET /products/{id}; the entity.</param>
/// <param name="Detail">For a call, who answers; for an entity, its data (Name:string, Total:decimal).</param>
/// <param name="Code">The line it cites, as it's written: Stratum checks it's there.</param>
public sealed record AdoptSuggestion(string Id, string Service, string Kind, string Name, string? Detail, SourcePlace At, string Code, string Why)
{
    /// <summary>Somebody read it and said yes. Until then it's only what the AI says.</summary>
    public bool Accepted { get; init; }
}

/// <summary>
/// The systems that were read, kept in the folder "adopted" of a Stratum system: one file each, never inside the system that
/// was read, and out of git (they have pieces of somebody's code and folders of this machine).
/// </summary>
public static partial class AdoptStore
{
    public const string Folder = "adopted";

    public static readonly string[] Kinds = ["endpoint", "publishes", "listens", "call", "entity"];

    public static string PathOf(string workspace, string name) => Path.Combine(Path.GetFullPath(workspace), Folder, Slug(name) + ".json");

    public static IReadOnlyList<ReadSystem> List(string workspace)
    {
        var folder = Path.Combine(Path.GetFullPath(workspace), Folder);
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var systems = new List<ReadSystem>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                systems.Add(ReadSystem.FromJson(Text(file)));
            }
            catch (Exception ex) when (ex is StratumException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                // Not one of these: somebody else's file.
            }
        }

        return systems;
    }

    public static ReadSystem Load(string workspace, string name)
    {
        var file = PathOf(workspace, name);
        if (!File.Exists(file))
        {
            var known = List(workspace).Select(s => s.Name).ToList();
            throw new StratumException($"No hay ningún sistema leído que se llame '{name}'.{(known.Count > 0 ? $" Hay: {string.Join(", ", known)}." : " Léelo con: stratum adopt <carpeta> --save")}");
        }

        return ReadSystem.FromJson(Text(file));
    }

    /// <summary>Keeps a reading; what the AI had said of it stays if its line is still there.</summary>
    public static (string File, int Lost) Save(string workspace, ReadSystem system)
    {
        var file = PathOf(workspace, system.Name);
        Outside(system, file);
        var lost = 0;
        if (system.Suggestions.Count == 0 && File.Exists(file))
        {
            var before = ReadSystem.FromJson(Text(file)).Suggestions;
            var still = before.Where(s => Cited(system, s.At, s.Code) is not null).ToList();
            lost = before.Count - still.Count;
            system = system with { Suggestions = still };
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var ignore = Path.Combine(Path.GetDirectoryName(file)!, ".gitignore");
        if (!File.Exists(ignore))
        {
            File.WriteAllText(ignore, "# Readings of other systems: they have lines of their code and folders of this machine.\n*\n");
        }

        Write(file, system.ToJson());
        return (file, lost);
    }

    public static void Remove(string workspace, string name)
    {
        Load(workspace, name);
        Insist(() => File.Delete(PathOf(workspace, name)));
    }

    /// <summary>Nothing is written in the system that was read: whatever the file, it goes somewhere else.</summary>
    public static void Outside(ReadSystem system, string file)
    {
        var root = Path.GetFullPath(system.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(file).StartsWith(root, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
        {
            throw new StratumException($"'{file}' está dentro del sistema leído ({system.Root}), y Stratum no escribe nada en él. Elige otra carpeta.");
        }
    }

    /// <summary>Notes what an AI says, if the line it cites is there; it isn't part of the reading until somebody accepts it.</summary>
    public static AdoptSuggestion Suggest(string workspace, string name, string service, string kind, string what, string? detail, string file, int line, string code, string why)
    {
        var system = Load(workspace, name);
        if (system.Services.All(s => s.Name != service))
        {
            throw new StratumException($"No hay ningún servicio '{service}' en {system.Name}. Hay: {string.Join(", ", system.Services.Select(s => s.Name))}.");
        }

        if (!Kinds.Contains(kind))
        {
            throw new StratumException($"'{kind}' no vale: {string.Join(", ", Kinds)}.");
        }

        if (string.IsNullOrWhiteSpace(what) || string.IsNullOrWhiteSpace(why))
        {
            throw new StratumException("Di qué es y por qué.");
        }

        if (kind is "endpoint" or "call" && !Route().IsMatch(what.Trim()))
        {
            throw new StratumException("Una ruta se dice con su método: GET /orders/{id}.");
        }

        if (kind == "call" && (detail is null || system.Services.All(s => s.Name != detail)))
        {
            throw new StratumException($"Di en detail qué servicio responde: {string.Join(", ", system.Services.Select(s => s.Name))}.");
        }

        if (kind == "entity" && !Data().IsMatch(detail ?? string.Empty))
        {
            throw new StratumException("Los datos de una entidad van en detail: \"Name:string, Total:decimal\".");
        }

        var place = Cited(system, new SourcePlace(file.Replace('\\', '/'), line), code)
            ?? throw new StratumException($"En {file}:{line} no está esa línea: «{code.Trim()}». Cita el archivo, la línea y el código tal como está escrito.");
        if (system.Suggestions.Any(s => s.Service == service && s.Kind == kind && s.Name == what.Trim() && s.Detail == detail?.Trim()))
        {
            throw new StratumException("Eso ya está propuesto.");
        }

        var id = $"IA-{system.Suggestions.Select(s => int.TryParse(s.Id.AsSpan(3), out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1}";
        var suggestion = new AdoptSuggestion(id, service, kind, what.Trim(), detail?.Trim(), place, code.Trim(), why.Trim());
        Save(workspace, system with { Suggestions = [.. system.Suggestions, suggestion] });
        return suggestion;
    }

    public static AdoptSuggestion Accept(string workspace, string name, string id)
    {
        var system = Load(workspace, name);
        var suggestion = Find(system, id) with { Accepted = true };
        Save(workspace, system with { Suggestions = [.. system.Suggestions.Select(s => s.Id == suggestion.Id ? suggestion : s)] });
        return suggestion;
    }

    public static void Reject(string workspace, string name, string id)
    {
        var system = Load(workspace, name);
        var suggestion = Find(system, id);
        var file = PathOf(workspace, name);
        Write(file, (system with { Suggestions = [.. system.Suggestions.Where(s => s.Id != suggestion.Id)] }).ToJson());
    }

    // The Studio reads it while an assistant or the console writes it: nobody sees it half written, and on Windows, where a
    // file in use can't be replaced, it's tried again.
    internal static string Text(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static void Write(string file, string text)
    {
        var next = $"{file}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(next, text);
        try
        {
            Insist(() => File.Move(next, file, overwrite: true));
        }
        catch
        {
            File.Delete(next);
            throw;
        }
    }

    private static void Insist(Action action)
    {
        for (var left = 20; ; left--)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (left > 0 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static AdoptSuggestion Find(ReadSystem system, string id) =>
        system.Suggestions.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new StratumException($"No hay ninguna propuesta '{id}' en {system.Name}.");

    /// <summary>The reading with what was accepted in it (marked as said by the AI), and without the doubts it answers.</summary>
    public static ReadSystem WithAccepted(ReadSystem system)
    {
        var accepted = system.Suggestions.Where(s => s.Accepted).ToLookup(s => s.Service, StringComparer.Ordinal);
        return accepted.Count == 0 ? system : system with { Services = [.. system.Services.Select(s => accepted.Contains(s.Name) ? With(s, [.. accepted[s.Name]]) : s)] };
    }

    private static ReadService With(ReadService service, List<AdoptSuggestion> said)
    {
        bool Answered(SourcePlace at) => said.Any(s => s.At.File == at.File && Math.Abs(s.At.Line - at.Line) <= 1);
        IEnumerable<AdoptSuggestion> Of(string kind) => said.Where(s => s.Kind == kind);
        return service with
        {
            Doubts = [.. service.Doubts.Where(d => !Answered(d.At))],
            Endpoints = [.. service.Endpoints.Where(e => !(e.Route.Contains("{?}", StringComparison.Ordinal) && Of("endpoint").Any(s => s.At.File == e.At.File && Math.Abs(s.At.Line - e.At.Line) <= 1))),
                .. Of("endpoint").Select(s => new ReadEndpoint(s.Name.Split(' ')[0].ToUpperInvariant(), s.Name.Split(' ', 2)[1].Trim(), string.Empty, s.At, Certainty.Suggested))],
            Publishes = [.. service.Publishes, .. Of("publishes").Where(s => service.Publishes.All(p => p.Name != s.Name)).Select(s => new ReadMessage(s.Name, s.At, Certainty.Suggested))],
            Listens = [.. service.Listens, .. Of("listens").Where(s => service.Listens.All(p => p.Name != s.Name)).Select(s => new ReadMessage(s.Name, s.At, Certainty.Suggested))],
            Calls = [.. service.Calls.Where(c => c.Target is not null || !Of("call").Any(s => s.At.File == c.At.File && Math.Abs(s.At.Line - c.At.Line) <= 1)),
                .. Of("call").Select(s => new ReadCall("HTTP", s.Name, s.Detail, s.At, Certainty.Suggested))],
            Entities = [.. service.Entities, .. Of("entity").Where(s => service.Entities.All(e => e.Name != s.Name)).Select(s => new ReadEntity(s.Name,
                [.. s.Detail!.Split(',').Select(f => f.Split(':', 2)).Select(f => new ReadField(f[0].Trim(), f[1].Trim().TrimEnd('?', '[', ']'), f[1].Contains('?', StringComparison.Ordinal), f[1].Contains("[]", StringComparison.Ordinal)))], s.At, Certainty.Suggested) { Store = service.Stores.FirstOrDefault() ?? "?" })],
        };
    }

    /// <summary>The place of a cited line, if it's in the system: where it says, or up to three lines away.</summary>
    private static SourcePlace? Cited(ReadSystem system, SourcePlace at, string code)
    {
        var lines = Lines(system, at.File);
        var wanted = Spaces().Replace(code, " ").Trim();
        if (lines is null || wanted.Length < 6 || wanted.Contains('\n', StringComparison.Ordinal))
        {
            return null;
        }

        return Enumerable.Range(-3, 7).OrderBy(Math.Abs).Select(d => at.Line + d).Where(l => l >= 1 && l <= lines.Length && Spaces().Replace(lines[l - 1], " ").Contains(wanted, StringComparison.Ordinal)).Select(l => at with { Line = l }).FirstOrDefault();
    }

    // Only code of the system: not a file above it, nor one that isn't C#.
    internal static string[]? Lines(ReadSystem system, string file)
    {
        var root = Path.GetFullPath(system.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, file));
        return full.StartsWith(root, StringComparison.Ordinal) && Path.GetExtension(full) == ".cs" && File.Exists(full) ? File.ReadAllLines(full) : null;
    }

    /// <summary>
    /// What would be sent to an AI to ask it about the doubts of a system: this text and nothing else, so whoever sends it can
    /// read it first. What looks like a password goes hidden.
    /// </summary>
    public static string Prompt(ReadSystem system, IReadOnlyList<(ReadService Service, Doubt Doubt)> doubts, bool en = false)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(en ? $"Stratum read the system {system.Name}, that already exists, and didn't understand these lines. For each one, say what it is with the tool adopt_suggest, citing the file, the line and the code as it's written. If the code here isn't enough to know, say so and don't guess."
            : $"Stratum ha leído el sistema {system.Name}, que ya existe, y no ha entendido estas líneas. De cada una, di qué es con la herramienta adopt_suggest, citando el archivo, la línea y el código tal como está escrito. Si con el código de aquí no se puede saber, dilo y no lo adivines.");
        text.AppendLine().AppendLine(en ? $"Its services: {string.Join(", ", system.Services.Select(s => s.Name))}." : $"Sus servicios: {string.Join(", ", system.Services.Select(s => s.Name))}.");
        foreach (var (service, doubt) in doubts)
        {
            text.AppendLine().AppendLine($"## {service.Name} · {(en ? doubt.En : doubt.Es)}").AppendLine($"{doubt.At}").AppendLine("```csharp");
            if (Lines(system, doubt.At.File) is { } lines)
            {
                foreach (var n in Enumerable.Range(doubt.At.Line - 8, 17).Where(n => n >= 1 && n <= lines.Length))
                {
                    text.AppendLine($"{n,4}  {Secret().Replace(lines[n - 1], "$1***")}");
                }
            }
            else
            {
                text.AppendLine(Secret().Replace(doubt.Code, "$1***"));
            }

            text.AppendLine("```");
        }

        return text.ToString();
    }

    /// <summary>A piece of code without what looks like a password.</summary>
    public static string Hidden(string code) => Secret().Replace(code, "$1***");

    internal static string Slug(string name) => Regex.Replace(name.Trim(), @"[^\w.\-]+", "-").Trim('-', '.') is { Length: > 0 } slug ? slug : throw new StratumException($"'{name}' no vale como nombre.");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(GET|POST|PUT|PATCH|DELETE|HEAD) /\S*$", RegexOptions.IgnoreCase)]
    private static partial Regex Route();

    [GeneratedRegex(@"^\s*\w+\s*:\s*[\w<>.]+(\[\])?\??(\s*,\s*\w+\s*:\s*[\w<>.]+(\[\])?\??)*\s*$")]
    private static partial Regex Data();

    [GeneratedRegex("((?:password|pwd|secret|api-?key|accountkey|sharedaccesskey|token|connectionstring)\\w*\"?\\]?\\s*[=:]\\s*\"?)[^\";,\\s)]+", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();
}
