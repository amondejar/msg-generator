using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Stratum.Core.GitHub;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>Where a story is in its life. Stored in its "**Estado:**" line; Stratum suggests the next one.</summary>
public enum StoryStatus
{
    Draft,
    Planned,
    InProgress,
    Implemented,
    Verified,
}

/// <summary>How a scenario of a story is checked.</summary>
public enum ScenarioCoverage
{
    /// <summary>Nothing checks it yet: it needs a test with [Trait("Escenario", "ID · título")].</summary>
    Missing,

    /// <summary>The generated code and its tests already check it (CRUD, validation, inbox…).</summary>
    Generated,

    /// <summary>A test of yours says it checks it.</summary>
    Test,
}

/// <summary>A business rule of the story (a checklist line of "## Reglas de negocio").</summary>
public sealed record StoryRule(string Text, bool Done);

/// <summary>A test of the service that checks a scenario: its class and method, and the file it's in.</summary>
public sealed record ScenarioTest(string Class, string Method, string File);

/// <summary>A scenario of the story's Gherkin, and what checks it.</summary>
public sealed record StoryScenario(string Title, ScenarioCoverage Coverage, ScenarioTest? Test);

/// <summary>
/// Something to write by hand: a file of yours the story names (a rule, a handler, a job: done when it's no longer the
/// empty skeleton Stratum created) or a line of "## Tareas" (done when it's ticked).
/// </summary>
public sealed record StoryTask(string Text, string? Path, bool Done);

/// <summary>A user story of a service (docs/historias/ID-slug.md), as Stratum reads it.</summary>
public sealed record UserStory(
    string Id,
    string Title,
    string Service,
    string ServiceDirectory,
    string File,
    StoryStatus Status,
    string? Narrative,
    IReadOnlyList<string> Holes,
    IReadOnlyList<StoryRule> Rules,
    IReadOnlyList<StoryScenario> Scenarios,
    IReadOnlyList<string> ModelCommands,
    IReadOnlyList<StoryTask> Tasks)
{
    public int TasksDone => Tasks.Count(t => t.Done);

    public int ScenariosCovered => Scenarios.Count(s => s.Coverage != ScenarioCoverage.Missing);

    /// <summary>
    /// What its state should be from what's in it: with holes, a draft; nothing written yet, planned; some tasks or
    /// scenarios left, in progress; everything written and every scenario checked by something, implemented. Only a
    /// check that runs the tests (stratum story check --run) makes it verified.
    /// </summary>
    public StoryStatus Suggested =>
        Holes.Count > 0 ? StoryStatus.Draft
        : Status == StoryStatus.Verified ? StoryStatus.Verified
        : TasksDone == 0 && Tasks.Count > 0 ? StoryStatus.Planned
        : TasksDone < Tasks.Count || ScenariosCovered < Scenarios.Count ? StoryStatus.InProgress
        : StoryStatus.Implemented;
}

/// <summary>The result of running the tests of a story's scenarios.</summary>
public sealed record ScenarioResult(string Title, bool? Passed, string? Detail);

/// <param name="Ran">False when there was nothing to run (no tests of its scenarios).</param>
public sealed record StoryCheck(UserStory Story, bool Ran, IReadOnlyList<ScenarioResult> Results, string Output)
{
    /// <summary>Every scenario checked and none failing: the story can be verified.</summary>
    public bool Verified => Story.Holes.Count == 0 && Story.TasksDone == Story.Tasks.Count
                            && Results.Count == Story.Scenarios.Count && Results.All(r => r.Passed is true);
}

/// <summary>
/// Spec-driven development with Stratum (0.85): the user stories of each service (docs/historias), read for their four
/// steps. 1) The story: narrative, rules and Gherkin scenarios, written by you ("por completar" = a hole). 2) The model
/// it needs, as stratum commands ("## Modelo"), which Stratum turns into the plan. 3) The tasks: what Stratum doesn't
/// generate (the files of yours it names, "## Tareas"). 4) The check: each scenario with what verifies it.
/// </summary>
public static partial class UserStories
{
    public const string ScenarioTrait = "Escenario";

    private static readonly (StoryStatus Status, string Spanish)[] StatusNames =
    [
        (StoryStatus.Draft, "borrador"),
        (StoryStatus.Planned, "planificada"),
        (StoryStatus.InProgress, "en curso"),
        (StoryStatus.Implemented, "implementada"),
        (StoryStatus.Verified, "verificada"),
    ];

    [GeneratedRegex(@"^#\s+(?<id>[A-Z]{2,4}-\d{2,3})\s*·\s*(?<title>.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"^\*\*Estado:\*\*\s*(?<value>[^·\r\n]*)(?<rest>.*)$", RegexOptions.Multiline)]
    private static partial Regex StatusLine();

    [GeneratedRegex(@"^\s*[-*]\s+\[(?<mark>[ xX])\]\s+(?<text>.+?)\s*$")]
    private static partial Regex Checkbox();

    [GeneratedRegex(@"^\s*(?:Escenario|Esquema del escenario|Scenario|Scenario Outline)\s*:\s*(?<title>.+?)\s*$")]
    private static partial Regex ScenarioLine();

    [GeneratedRegex(@"`(?<path>[^`\s]+\.cs)`")]
    private static partial Regex CodePath();

    [GeneratedRegex(@"\[Trait\(\s*""Escenario""\s*,\s*""(?<name>[^""]+)""\s*\)\]")]
    private static partial Regex TraitAttribute();

    [GeneratedRegex(@"(?:public|internal)\s+(?:async\s+)?(?:Task|ValueTask|void)\s+(?<method>\w+)\s*\(")]
    private static partial Regex TestMethod();

    [GeneratedRegex(@"\bclass\s+(?<class>\w+)")]
    private static partial Regex ClassName();

    [GeneratedRegex(@"LogReceived\(logger,\s*integrationEvent\.Id,\s*context\.Source\);\s*return\s+Task\.CompletedTask;")]
    private static partial Regex EmptyHandler();

    [GeneratedRegex(@"_\([^)\n]*\)_")]
    private static partial Regex ItalicHole();

    [GeneratedRegex(@"^\s*(?:private\s+)?partial\s+void\s+EnsureInvariants\s*\(", RegexOptions.Multiline)]
    private static partial Regex InvariantsMethod();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NotSlug();

    public static string Name(StoryStatus status) => StatusNames.First(s => s.Status == status).Spanish;

    public static StoryStatus? ParseStatus(string text)
    {
        var wanted = text.Trim().Replace('_', ' ').Replace('-', ' ');
        foreach (var (status, spanish) in StatusNames)
        {
            if (string.Equals(wanted, spanish, StringComparison.OrdinalIgnoreCase)
                || string.Equals(wanted.Replace(" ", string.Empty, StringComparison.Ordinal), status.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return status;
            }
        }

        return null;
    }

    /// <summary>Every story of the system (or of the service in <paramref name="path"/>), by id.</summary>
    public static IReadOnlyList<UserStory> List(string path)
    {
        var full = Path.GetFullPath(path);
        var services = ServiceGenerator.FindDefinition(full) is not null
            ? [new AspireService(".", ServicePlanner.Load(full))]
            : AspireGenerator.Discover(full);
        var stories = new List<UserStory>();
        foreach (var service in services)
        {
            var directory = Path.GetFullPath(Path.Combine(full, service.RelativeDirectory));
            stories.AddRange(ForService(directory, service.Definition));
        }

        return [.. stories.OrderBy(s => s.Id, StringComparer.Ordinal)];
    }

    /// <summary>The stories of one service.</summary>
    public static IReadOnlyList<UserStory> ForService(string directory, ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var folder = Path.Combine(directory, SpecGenerator.StoriesFolder);
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var generated = SpecGenerator.GeneratedScenarios(definition);
        var tests = ScenarioTests(directory);
        var entities = definition.Entities.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. Directory.EnumerateFiles(folder, "*.md")
                .Order(StringComparer.Ordinal)
                .Select(file => Read(file, directory, definition.Service.Name, generated, tests, entities))
                .OfType<UserStory>(),
        ];
    }

    /// <summary>A story by its id ("BKG-01") among the system's (or the service's).</summary>
    public static UserStory Find(string path, string id) =>
        List(path).FirstOrDefault(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new StratumException($"No hay ninguna historia {id}. Las historias están en {SpecGenerator.StoriesFolder}/ de cada servicio (stratum story list).");

    /// <summary>A story from its text (null when it isn't one: no "# ID · título" heading).</summary>
    /// <param name="entities">The service's entities: a file named like one, on a line that says EnsureInvariants, is
    /// done when it has its EnsureInvariants.</param>
    public static UserStory? Parse(string text, string file, string serviceDirectory, string service,
        IReadOnlySet<string>? generated = null, IReadOnlyDictionary<string, ScenarioTest>? tests = null, IReadOnlySet<string>? entities = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (Heading().Match(normalized) is not { Success: true } heading)
        {
            return null;
        }

        var id = heading.Groups["id"].Value;
        var status = StatusLine().Match(normalized) is { Success: true } line && ParseStatus(line.Groups["value"].Value) is { } read
            ? read
            : StoryStatus.Draft;
        var narrative = normalized.Split('\n').FirstOrDefault(l => l.StartsWith("**Como**", StringComparison.Ordinal))?.Trim();

        var rules = Section(normalized, "Reglas de negocio")
            .Select(l => Checkbox().Match(l))
            .Where(m => m.Success && !Placeholder(m.Groups["text"].Value))
            .Select(m => new StoryRule(m.Groups["text"].Value, m.Groups["mark"].Value is "x" or "X"))
            .ToList();

        var scenarios = ScenarioBlocks(normalized)
            .Select(b => b.Title)
            .Select(title => tests is not null && tests.TryGetValue(Key(id, title), out var test)
                ? new StoryScenario(title, ScenarioCoverage.Test, test)
                : generated is not null && generated.Contains(title)
                    ? new StoryScenario(title, ScenarioCoverage.Generated, null)
                    : new StoryScenario(title, ScenarioCoverage.Missing, null))
            .ToList();

        var model = Section(normalized, "Modelo")
            .Select(l => l.Trim().TrimStart('-', '*').Trim().Trim('`').Trim())
            .Where(l => l.StartsWith("stratum ", StringComparison.Ordinal))
            .ToList();

        var tasks = new List<StoryTask>();
        foreach (var lineText in Section(normalized, "Para implementarla"))
        {
            foreach (Match m in CodePath().Matches(lineText))
            {
                var relative = m.Groups["path"].Value;
                if (!relative.Contains('/', StringComparison.Ordinal) || relative.Contains('…', StringComparison.Ordinal) || tasks.Any(t => t.Path == relative))
                {
                    continue;
                }

                var invariants = lineText.Contains("EnsureInvariants", StringComparison.Ordinal)
                                 && (entities?.Contains(Path.GetFileNameWithoutExtension(relative)) ?? !Path.GetFileNameWithoutExtension(relative).Contains('.', StringComparison.Ordinal));
                tasks.Add(new StoryTask(
                    invariants ? $"Reglas del agregado (EnsureInvariants) en {Path.GetFileName(relative)}" : TaskText(relative),
                    relative,
                    Implemented(Path.Combine(serviceDirectory, relative), invariants)));
            }
        }

        tasks.AddRange(Section(normalized, "Tareas")
            .Select(l => Checkbox().Match(l))
            .Where(m => m.Success && !Placeholder(m.Groups["text"].Value))
            .Select(m => new StoryTask(m.Groups["text"].Value, null, m.Groups["mark"].Value is "x" or "X")));

        var holes = normalized.Split('\n')
            .Where(l => !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('>'))
            .Where(l => l.Contains("por completar", StringComparison.OrdinalIgnoreCase) || ItalicHole().IsMatch(l))
            .Select(l => l.Trim())
            .ToList();

        return new UserStory(id, heading.Groups["title"].Value, service, serviceDirectory, file, status, narrative,
            holes, rules, scenarios, model, tasks);
    }

    /// <summary>The scenarios of the Gherkin blocks of a story (commented lines aside), each with its steps.</summary>
    public static IReadOnlyList<(string Title, string Body)> ScenarioBlocks(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var blocks = new List<(string Title, StringBuilder Body)>();
        var inGherkin = false;
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inGherkin = !inGherkin && line.Contains("gherkin", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inGherkin || line.StartsWith('#'))
            {
                continue;
            }

            if (ScenarioLine().Match(line) is { Success: true } m)
            {
                blocks.Add((m.Groups["title"].Value, new StringBuilder(line).Append('\n')));
            }
            else if (blocks.Count > 0)
            {
                blocks[^1].Body.Append(line).Append('\n');
            }
        }

        return [.. blocks.Select(b => (b.Title, b.Body.ToString()))];
    }

    /// <summary>
    /// The tests of the service that say which scenario they check: [Trait("Escenario", "BKG-01 · Una reserva que se
    /// solapa")] on the test method. By "ID · título" (case and the separator don't matter).
    /// </summary>
    public static IReadOnlyDictionary<string, ScenarioTest> ScenarioTests(string serviceDirectory)
    {
        var result = new Dictionary<string, ScenarioTest>(StringComparer.OrdinalIgnoreCase);
        var tests = Path.Combine(serviceDirectory, "tests");
        if (!Directory.Exists(tests))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (Match trait in TraitAttribute().Matches(text))
            {
                if (TestMethod().Match(text, trait.Index + trait.Length) is not { Success: true } method)
                {
                    continue;
                }

                var owner = ClassName().Matches(text[..trait.Index]).LastOrDefault()?.Groups["class"].Value ?? string.Empty;
                var name = trait.Groups["name"].Value;
                var separator = name.IndexOfAny(['·', ':']);
                if (separator > 0)
                {
                    result.TryAdd(Key(name[..separator].Trim(), name[(separator + 1)..].Trim()),
                        new ScenarioTest(owner, method.Groups["method"].Value, Path.GetRelativePath(serviceDirectory, file).Replace('\\', '/')));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// A new story of yours in the service, with its sections to fill in (the scenarios, the rules, the model it needs,
    /// the tasks). Its id follows the service's: ORD-07.
    /// </summary>
    /// <returns>The file, relative to the service.</returns>
    public static string Create(string serviceDirectory, ServiceDefinition definition, string title, string? role, string? want, string? benefit)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new StratumException("La historia necesita un título: stratum story new \"Reservar una pista\".");
        }

        var code = SpecGenerator.Code(definition.Service.Name);
        var id = $"{code}-{SpecGenerator.NextStoryNumber(serviceDirectory, code):00}";
#pragma warning disable CA1308 // a file name, in lower case like the generated stories'
        var slug = NotSlug().Replace(Fold(title).ToLowerInvariant(), "-").Trim('-');
#pragma warning restore CA1308
        var relative = $"{SpecGenerator.StoriesFolder}/{id}-{(slug.Length == 0 ? "historia" : slug[..Math.Min(slug.Length, 48)].TrimEnd('-'))}.md";
        var full = Path.Combine(serviceDirectory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, Template(id, title.Trim(), role, want, benefit));
        return relative;
    }

    /// <summary>Changes the "**Estado:**" line of the story (keeping what follows its "·").</summary>
    public static void SetStatus(UserStory story, StoryStatus status)
    {
        ArgumentNullException.ThrowIfNull(story);
        var text = File.ReadAllText(story.File);
        var value = Name(status);
        var updated = StatusLine().IsMatch(text)
            ? StatusLine().Replace(text, m => $"**Estado:** {value}{(m.Groups["rest"].Value.Trim().Length > 0 ? " " + m.Groups["rest"].Value.Trim() : string.Empty)}", 1)
            : Heading().Replace(text, m => $"{m.Value}\n\n**Estado:** {value}", 1);
        File.WriteAllText(story.File, updated);
    }

    /// <summary>
    /// Runs the tests of the story's scenarios (dotnet test with a filter on them) and says how each one went. The
    /// scenarios the generated code covers count as checked; the ones with nothing that checks them, as not run.
    /// </summary>
    public static StoryCheck Check(UserStory story, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(story);
        var withTests = story.Scenarios.Where(s => s.Test is not null).ToList();
        var output = new StringBuilder();
        var outcomes = new Dictionary<string, (bool Passed, string? Detail)>(StringComparer.Ordinal);
        foreach (var project in withTests.GroupBy(s => TestProject(story.ServiceDirectory, s.Test!.File)))
        {
            if (project.Key is null)
            {
                continue;
            }

            var results = Path.Combine(Path.GetTempPath(), "stratum-story-" + Guid.NewGuid().ToString("N"));
            var filter = string.Join("|", project.Select(s => $"FullyQualifiedName~{s.Test!.Class}.{s.Test.Method}"));
            var run = GitHubTools.Run("dotnet", story.ServiceDirectory,
                ["test", project.Key, "--filter", filter, "--logger", "trx;LogFileName=story.trx", "--results-directory", results, "--nologo"],
                null, timeout ?? TimeSpan.FromMinutes(15));
            output.AppendLine(run.Output.Trim()).AppendLine(run.Error.Trim());
            var trx = Path.Combine(results, "story.trx");
            if (File.Exists(trx))
            {
                foreach (var (name, passed, detail) in TrxResults(trx))
                {
                    outcomes[name] = (passed, detail);
                }
            }

            try
            {
                Directory.Delete(results, recursive: true);
            }
            catch (IOException)
            {
                // a temporary folder left behind: harmless
            }
        }

        // With no results, why: the first error of the build (not "does it compile?").
        var broken = BuildError(output.ToString());
        var list = story.Scenarios.Select(s => s.Coverage switch
        {
            ScenarioCoverage.Generated => new ScenarioResult(s.Title, true, "lo comprueban los tests del código generado"),
            ScenarioCoverage.Test when outcomes.FirstOrDefault(o => o.Key.EndsWith($".{s.Test!.Class}.{s.Test.Method}", StringComparison.Ordinal)
                                                               || o.Key.EndsWith($".{s.Test.Method}", StringComparison.Ordinal)) is { Key: not null } o =>
                new ScenarioResult(s.Title, o.Value.Passed, o.Value.Detail ?? $"{s.Test!.Class}.{s.Test.Method}"),
            ScenarioCoverage.Test => new ScenarioResult(s.Title, false, broken is null
                ? $"{s.Test!.Class}.{s.Test.Method} no se ejecutó: mira la salida de dotnet test"
                : $"no se ejecutó, el servicio no compila: {broken}"),
            _ => new ScenarioResult(s.Title, null, "sin test: añade uno con [Trait(\"Escenario\", \"" + story.Id + " · " + s.Title + "\")]"),
        }).ToList();
        return new StoryCheck(story, withTests.Count > 0, list, output.ToString().Trim());
    }

    /// <summary>
    /// The first error of a build in its output, short: "Booking.MarkRefunded.cs(15): error CS0759: …" (and how many more
    /// there are). Null when it has none.
    /// </summary>
    public static string? BuildError(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var errors = BuildErrorLine().Matches(output)
            .Select(m => (File: m.Groups["file"].Value.Trim(), Line: m.Groups["line"].Value, Code: m.Groups["code"].Value, Text: m.Groups["text"].Value.Trim()))
            .Distinct()
            .ToList();
        if (errors.Count == 0)
        {
            return null;
        }

        var first = errors[0];
        var file = first.File.Replace('\\', '/').Split('/')[^1];
        return $"{(file.Length > 0 ? $"{file}{(first.Line.Length > 0 ? $"({first.Line})" : string.Empty)}: " : string.Empty)}{first.Code} · {first.Text}{(errors.Count > 1 ? $" (y {errors.Count - 1} error(es) más)" : string.Empty)}";
    }

    [GeneratedRegex(@"^(?<file>[^\r\n]*?)(?:\((?<line>\d+)(?:,\d+)?\))?\s*:\s*error\s+(?<code>[A-Z]+\d+)\s*:\s*(?<text>[^\r\n]*?)(?:\s*\[[^\]\r\n]*\])?\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BuildErrorLine();

    /// <summary>The project of a test file: the folder of the nearest .csproj above it, inside tests/.</summary>
    private static string? TestProject(string serviceDirectory, string relativeFile)
    {
        var folder = Path.GetDirectoryName(Path.Combine(serviceDirectory, relativeFile));
        var tests = Path.GetFullPath(Path.Combine(serviceDirectory, "tests"));
        while (folder is not null && Path.GetFullPath(folder).StartsWith(tests, StringComparison.Ordinal))
        {
            if (Directory.EnumerateFiles(folder, "*.csproj").FirstOrDefault() is { } project)
            {
                return project;
            }

            folder = Path.GetDirectoryName(folder);
        }

        return null;
    }

    private static IEnumerable<(string Name, bool Passed, string? Detail)> TrxResults(string trx)
    {
        var document = XDocument.Load(trx);
        foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            var name = (string?)result.Attribute("testName") ?? string.Empty;
            var outcome = (string?)result.Attribute("outcome") ?? string.Empty;
            var message = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value.Trim();
            yield return (name.Split('(')[0].Trim(), string.Equals(outcome, "Passed", StringComparison.OrdinalIgnoreCase),
                message is { Length: > 0 } ? message.Split('\n')[0].Trim() : null);
        }
    }

    private static UserStory? Read(string file, string directory, string service, IReadOnlySet<string> generated,
        IReadOnlyDictionary<string, ScenarioTest> tests, IReadOnlySet<string> entities)
    {
        try
        {
            return Parse(File.ReadAllText(file), file, directory, service, generated, tests, entities);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The lines of a "## …" section, up to the next one.</summary>
    private static IEnumerable<string> Section(string text, string heading)
    {
        var inside = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inside = string.Equals(line[3..].Trim(), heading, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inside)
            {
                yield return line;
            }
        }
    }

    private static bool Placeholder(string text) => text.Trim().Trim('_', '…', '.', ' ').Length == 0;

    internal static string Key(string id, string title) => $"{id.Trim()}·{title.Trim()}".ToUpperInvariant();

    private static string TaskText(string relative)
    {
        var name = Path.GetFileNameWithoutExtension(relative);
        return name.EndsWith("Handler", StringComparison.Ordinal) ? $"Qué hace el handler {name}"
            : name.EndsWith("Job", StringComparison.Ordinal) ? $"Qué hace la tarea {name}"
            : name.Contains('.', StringComparison.Ordinal) ? $"La regla de {name.Replace('.', ' ')}"
            : $"El código de {Path.GetFileName(relative)}";
    }

    /// <summary>
    /// Whether a file of yours that a story names has been written: it exists and isn't the skeleton Stratum created
    /// (an operation's rule with only its guide, a handler that only logs, a job with its TODO). For the aggregate's
    /// rules, that it has its EnsureInvariants.
    /// </summary>
    internal static bool Implemented(string file, bool invariants)
    {
        if (!File.Exists(file))
        {
            return false;
        }

        var text = File.ReadAllText(file);
        return invariants
            ? InvariantsMethod().IsMatch(text)
            : !text.Contains("// 1. Check the rule;", StringComparison.Ordinal)
              && !text.Contains("// TODO: what", StringComparison.Ordinal)
              && !EmptyHandler().IsMatch(text);
    }

    internal static string Fold(string text) =>
        string.Concat(string.Concat(text.Select(c => Plain.TryGetValue(c, out var plain) ? plain : c))   // also without ICU (invariant globalization)
            .Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));

    private static readonly Dictionary<char, char> Plain = "áàâäãåéèêëíìîïóòôöõúùûüñçÁÀÂÄÃÅÉÈÊËÍÌÎÏÓÒÔÖÕÚÙÛÜÑÇ"
        .Zip("aaaaaaeeeeiiiiooooouuuuncAAAAAAEEEEIIIIOOOOOUUUUNC").ToDictionary(p => p.First, p => p.Second);

    private static string Template(string id, string title, string? role, string? want, string? benefit) =>
        $$"""
        # {{id}} · {{title}}

        > Historia de usuario: es tuya. Stratum la lee para el plan del modelo, las tareas y la verificación
        > (stratum story show {{id}}). Completa lo que está _(por completar)_.

        **Como** {{Or(role, "_(rol: por completar)_")}} **quiero** {{Or(want, "_(qué: por completar)_")}} **para** {{Or(benefit, "_(beneficio: por completar)_")}}.

        **Estado:** borrador

        ## Criterios de aceptación

        ```gherkin
        # language: es
        Característica: {{title}}

          Escenario: _(por completar)_
            Dado …
            Cuando …
            Entonces …
        ```

        ## Reglas de negocio

        - [ ] _(por completar: cada regla, con su escenario arriba)_

        ## Modelo

        Lo que la historia necesita en el modelo, como comandos de Stratum, uno por línea y sin `--path` (son de este
        servicio). Stratum los convierte en el plan: `stratum story plan {{id}}` (o **Historias** en el Studio).

        ```bash
        # stratum entity update Booking --props "…"
        # stratum entity operation add Booking Cancel --params "Reason:string"
        ```

        ## Tareas

        - [ ] …

        ## Para implementarla

        - Los archivos tuyos que tocar, entre comillas invertidas (`src/…/Booking.Cancel.cs`): Stratum sabe cuándo dejan de
          ser el esqueleto que creó.
        - Un test por escenario en `tests/` con `[Trait("Escenario", "{{id}} · <título del escenario>")]`: así Stratum sabe
          qué escenario comprueba (`stratum story check {{id}} --run`).

        """;

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
