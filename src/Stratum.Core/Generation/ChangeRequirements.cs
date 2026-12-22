using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Stratum.Core.Generation;

/// <summary>A scenario as a form: a step per line, without its keyword (Dado, Cuando, Entonces, Y).</summary>
public sealed record ScenarioForm(string Title, string Given, string When, string Then)
{
    /// <summary>One the form can't say (an outline with its examples, a table): its Gherkin, kept as it is.</summary>
    public string? Raw { get; init; }

    /// <summary>What's still to fill in, in words; null when it's complete.</summary>
    public string? Missing =>
        Raw is not null ? null
        : string.IsNullOrWhiteSpace(Title) ? "el título"
        : string.IsNullOrWhiteSpace(When) ? "qué pasa (Cuando)"
        : string.IsNullOrWhiteSpace(Then) ? "el resultado (Entonces)"
        : null;
}

/// <summary>A requirement as a form: what "## R1 · título" and what follows it in requisitos.md say.</summary>
public sealed record RequirementForm(string Key, string Title, string? Service, string When, string Must, IReadOnlyList<ScenarioForm> Scenarios)
{
    /// <summary>Its text when it isn't "CUANDO …, EL SISTEMA DEBE …": as it was written.</summary>
    public string? Free { get; init; }

    /// <summary>What else it has (quotes, other code blocks): kept after the text.</summary>
    public string Notes { get; init; } = string.Empty;
}

/// <summary>
/// The requirements of a change as forms (0.94): each one is read from requisitos.md and written back in its place, always
/// with the same shape, so nobody has to know the Markdown. Reading forgives what is easy to get wrong by hand (´´´ for
/// ```, a block that isn't closed, "Cuandoese"); saving leaves it right. What the forms don't touch stays as it was.
/// </summary>
public static partial class ChangeRequirements
{
    private const string FileName = "requisitos.md";
    private const string Hole = "_(por completar)_";
    private const int Width = 118;

    [GeneratedRegex(@"^\s*##\s+(?<key>R\d+)\s*·\s*(?<title>.*?)\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^\s*\*\*Servicios?:\*\*\s*(?<value>.*?)\s*$")]
    private static partial Regex ServiceLine();

    [GeneratedRegex(@"^\s*(?<kind>Escenario|Esquema del escenario|Scenario|Scenario Outline)\s*:\s*(?<title>.*?)\s*$")]
    private static partial Regex ScenarioLine();

    [GeneratedRegex(@"^(?:CUANDO\s*(?<when>.+?)\s*,?\s+)?EL\s+SISTEMA\s+DEBE\s+(?<must>.+?)\s*\.?$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Statement();

    // The keyword of a step; glued to the next word ("Cuandoese") too, but not "Dados" or "Dadas".
    [GeneratedRegex(@"^(?:(?<word>Dad[oa]s?|Cuando|Entonces|Given|When|Then|Y|E|And|Pero|But|\*)(?:\s+|$)|(?<word>Dado|Cuando|Entonces)(?=[a-záéíóúñ]))")]
    private static partial Regex Keyword();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex Blanks();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>The requirements in requisitos.md, in order.</summary>
    public static IReadOnlyList<RequirementForm> Load(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (lines, _) = Read(change);
        return [.. Blocks(lines).Select(b => Parse(b.Key, lines.GetRange(b.Start, b.End - b.Start)))];
    }

    /// <summary>Writes a requirement in its place, or at the end when its key is empty (or isn't there).</summary>
    /// <returns>Its key (R1, R2…).</returns>
    public static string Save(SpecChange change, RequirementForm form)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(form);
        var (lines, crlf) = Read(change);
        var blocks = Blocks(lines);
        var at = blocks.FindIndex(b => b.Key == form.Key);
        if (at < 0)
        {
            var next = blocks.Select(b => int.Parse(b.Key[1..], CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max() + 1;
            form = form with { Key = $"R{next}" };
            while (lines.Count > 0 && lines[^1].Trim().Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            lines.Add(string.Empty);
            lines.AddRange(Render(form));
        }
        else
        {
            var (key, start, end) = blocks[at];
            if (Render(form).SequenceEqual(Render(Parse(key, lines.GetRange(start, end - start)))) && Problems(change).All(p => p.Key != key))
            {
                return key;   // nothing changed: the file stays as it was written
            }

            lines.RemoveRange(start, end - start);
            lines.InsertRange(start, Render(form));
        }

        Write(change, lines, crlf);
        return form.Key;
    }

    /// <summary>A **Servicio:** line above the first requirement goes to it (unless it has its own), and leaves its place.</summary>
    public static void BringServiceInside(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (lines, crlf) = Read(change);
        var end = Blocks(lines) is [var (_, start, _), ..] ? start : lines.Count;
        var service = lines.Take(end).Select(l => ServiceLine().Match(l)).LastOrDefault(m => m.Success)?.Groups["value"].Value;
        if (service is null)
        {
            return;
        }

        lines = [.. lines.Take(end).Where(l => !ServiceLine().IsMatch(l)), .. lines.Skip(end)];
        Write(change, lines, crlf);
        if (Load(change) is [{ Service: null } first, ..] && Filled(service) is { Length: > 0 } value)
        {
            Save(change, first with { Service = value });
        }
    }

    public static void Remove(SpecChange change, string key)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (lines, crlf) = Read(change);
        if (Blocks(lines).FirstOrDefault(b => b.Key == key) is { Key: not null } block)
        {
            lines.RemoveRange(block.Start, block.End - block.Start);
            Write(change, lines, crlf);
        }
    }

    /// <summary>Swaps it with the one before (-1) or after (1). It keeps its key: tasks and decisions name it.</summary>
    public static void Move(SpecChange change, string key, int by)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (lines, crlf) = Read(change);
        var blocks = Blocks(lines);
        var at = blocks.FindIndex(b => b.Key == key);
        var other = at + Math.Sign(by);
        if (at < 0 || other < 0 || other >= blocks.Count || other == at)
        {
            return;
        }

        var (first, second) = at < other ? (blocks[at], blocks[other]) : (blocks[other], blocks[at]);
        List<string> Text((string Key, int Start, int End) b)
        {
            var text = lines.GetRange(b.Start, b.End - b.Start);
            while (text.Count > 0 && text[^1].Trim().Length == 0)
            {
                text.RemoveAt(text.Count - 1);
            }

            return [.. text, string.Empty];
        }

        List<string> swapped = [.. Text(second), .. lines.GetRange(first.End, second.Start - first.End), .. Text(first)];
        lines.RemoveRange(first.Start, second.End - first.Start);
        lines.InsertRange(first.Start, swapped);
        Write(change, lines, crlf);
    }

    /// <summary>
    /// What is written in a way Stratum doesn't read well: the requirement (null: outside all of them) and why. Opening
    /// that requirement in its form and saving it leaves it right.
    /// </summary>
    public static IReadOnlyList<(string? Key, string Text)> Problems(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (lines, _) = Read(change);
        var blocks = Blocks(lines);
        var problems = new List<(string?, string)>();
        foreach (var line in lines.Take(blocks.Count > 0 ? blocks[0].Start : lines.Count).Where(l => ServiceLine().IsMatch(l)))
        {
            problems.Add((null, $"«{line.Trim()}» está fuera de un requisito: va debajo de su título (## R1 · …)."));
        }

        foreach (var (key, start, end) in blocks)
        {
            var body = lines.GetRange(start + 1, end - start - 1);
            if (body.Any(l => l.TrimStart().StartsWith("´´´", StringComparison.Ordinal)))
            {
                problems.Add((key, $"{key}: el bloque del escenario usa ´´´ y Stratum no lo ve; son tres comillas invertidas (```)."));
            }
            else if (body.Count(l => l.TrimStart().StartsWith("```", StringComparison.Ordinal)) % 2 == 1)
            {
                problems.Add((key, $"{key}: hay un bloque ``` sin cerrar."));
            }

            if (body.Count(l => ServiceLine().IsMatch(l)) > 1)
            {
                problems.Add((key, $"{key} tiene más de una línea **Servicio:**; quizá una es del requisito siguiente."));
            }
        }

        return problems;
    }

    private static RequirementForm Parse(string key, List<string> block)
    {
        var title = Heading().Match(block[0]).Groups["title"].Value;
        string? service = null;
        var text = new List<string>();
        var notes = new List<string>();
        var scenarios = new List<ScenarioForm>();
        for (var i = 1; i < block.Count; i++)
        {
            var line = block[i];
            if (IsFence(line))
            {
                var open = line.Trim().Replace('´', '`');
                var inside = new List<string>();
                for (i++; i < block.Count && !IsFence(block[i]); i++)
                {
                    inside.Add(block[i]);
                }

                if (inside.Any(l => ScenarioLine().IsMatch(l)))
                {
                    scenarios.AddRange(Scenarios(inside));
                }
                else if (inside.Any(l => l.Trim().Length > 0))
                {
                    notes.AddRange([string.Empty, open, .. inside, "```", string.Empty]);
                }
            }
            else if (ScenarioLine().IsMatch(line))   // without its ```
            {
                var inside = new List<string>();
                for (; i < block.Count && block[i].Trim().Length > 0 && !IsFence(block[i]); i++)
                {
                    inside.Add(block[i]);
                }

                scenarios.AddRange(Scenarios(inside));
            }
            else if (ServiceLine().Match(line) is { Success: true } s)
            {
                service ??= Filled(s.Groups["value"].Value) is { Length: > 0 } value ? value : null;
            }
            else if (line.TrimStart().StartsWith('>'))
            {
                notes.Add(line.TrimEnd());
            }
            else
            {
                text.Add(line.TrimEnd());
            }
        }

        var statement = Spaces().Replace(string.Join(' ', text), " ").Trim();
        var form = new RequirementForm(key, Filled(title), service, string.Empty, string.Empty, scenarios) { Notes = Blanks().Replace(string.Join('\n', notes), "\n\n").Trim('\n') };
        return Statement().Match(statement) is { Success: true } m
            ? form with { When = Filled(m.Groups["when"].Value), Must = Filled(m.Groups["must"].Value) }
            : Filled(statement).Length == 0 ? form : form with { Free = Blanks().Replace(string.Join('\n', text), "\n\n").Trim('\n') };
    }

    private static IEnumerable<ScenarioForm> Scenarios(List<string> lines)
    {
        for (var i = 0; i < lines.Count;)
        {
            if (ScenarioLine().Match(lines[i]) is not { Success: true } heading)
            {
                i++;
                continue;
            }

            var body = new List<string>();
            var start = i;
            for (i++; i < lines.Count && !ScenarioLine().IsMatch(lines[i]); i++)
            {
                body.Add(lines[i].Trim());
            }

            var title = Filled(heading.Groups["title"].Value);
            if (heading.Groups["kind"].Value.Contains("squema", StringComparison.Ordinal) || heading.Groups["kind"].Value.EndsWith("Outline", StringComparison.Ordinal)
                || body.Any(l => l.StartsWith('|') || l.StartsWith('#') || l.StartsWith("Ejemplos", StringComparison.Ordinal) || l.StartsWith("\"\"\"", StringComparison.Ordinal)))
            {
                yield return new ScenarioForm(title, string.Empty, string.Empty, string.Empty) { Raw = string.Join('\n', lines.GetRange(start, i - start)).TrimEnd() };
                continue;
            }

            var steps = new[] { new List<string>(), new List<string>(), new List<string>() };
            var part = 0;
            foreach (var line in body.Where(l => l.Length > 0))
            {
                var m = Keyword().Match(line);
                var word = m.Groups["word"].Value;
                part = word is "Cuando" or "When" ? 1 : word is "Entonces" or "Then" ? 2 : word.StartsWith("Dad", StringComparison.Ordinal) || word == "Given" ? 0 : part;
                // The usual keyword is put back when writing; another one ("Dada", "Pero") is part of what was written.
                var step = !m.Success || word is "Dado" or "Cuando" or "Entonces" or "Y" ? line[m.Length..] : line;
                if (Filled(step).Length > 0)
                {
                    steps[part].Add(step.Trim());
                }
            }

            yield return new ScenarioForm(title, string.Join('\n', steps[0]), string.Join('\n', steps[1]), string.Join('\n', steps[2]));
        }
    }

    private static List<string> Render(RequirementForm form)
    {
        var lines = new List<string>
        {
            $"## {form.Key} · {Or(One(form.Title))}", string.Empty, $"**Servicio:** {Or(One(form.Service ?? string.Empty))}", string.Empty,
        };
        if (form.Free is { } free)
        {
            lines.AddRange(free.Replace("\r", string.Empty, StringComparison.Ordinal).Trim('\n').Split('\n'));
        }
        else
        {
            var when = Without(One(form.When), "cuando").TrimEnd(',', '.', ' ');
            var must = Without(Without(One(form.Must), "el sistema"), "debe").TrimEnd('.', ' ');
            var statement = when.Length == 0 && must.Length > 0 ? $"EL SISTEMA DEBE {must}." : $"CUANDO {Or(when)}, EL SISTEMA DEBE {Or(must)}.";
            lines.AddRange(Wrap(statement));
        }

        lines.Add(string.Empty);
        if (form.Notes.Length > 0)
        {
            lines.AddRange([.. form.Notes.Split('\n'), string.Empty]);
        }

        foreach (var scenario in form.Scenarios)
        {
            lines.Add("```gherkin");
            if (scenario.Raw is { } raw)
            {
                lines.AddRange(raw.Replace("\r", string.Empty, StringComparison.Ordinal).TrimEnd().Split('\n'));
            }
            else
            {
                lines.Add($"Escenario: {Or(One(scenario.Title))}");
                lines.AddRange(Steps("Dado", scenario.Given));
                lines.AddRange(Steps("Cuando", scenario.When));
                lines.AddRange(Steps("Entonces", scenario.Then));
            }

            lines.AddRange(["```", string.Empty]);
        }

        return lines;
    }

    private static IEnumerable<string> Steps(string keyword, string text)
    {
        var first = true;
        foreach (var line in text.Split('\n').Select(One).Where(l => l.Length > 0))
        {
            var m = Keyword().Match(line);
            var word = m.Groups["word"].Value;
            // Typed with its keyword, or without it: once either way.
            yield return "  " + (m.Success && word == keyword ? $"{keyword} {line[m.Length..]}"
                : m.Success && line.Length > m.Length && m.Value.EndsWith(' ') && (word.StartsWith("Dad", StringComparison.Ordinal) && keyword == "Dado" || !first && word is "Y" or "E" or "Pero") ? line
                : $"{(first ? keyword : "Y")} {line}");
            first = false;
        }
    }

    private static IEnumerable<string> Wrap(string text)
    {
        var line = new StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > Width)
            {
                yield return line.ToString();
                line.Clear();
            }

            line.Append(line.Length > 0 ? " " : string.Empty).Append(word);
        }

        yield return line.ToString();
    }

    private static bool IsFence(string line) => line.TrimStart() is var l && (l.StartsWith("```", StringComparison.Ordinal) || l.StartsWith("´´´", StringComparison.Ordinal));

    private static string One(string text) => Spaces().Replace(text, " ").Trim();

    private static string Or(string text) => text.Length == 0 ? Hole : text;

    /// <summary>The text, or nothing when it's a gap of the template.</summary>
    private static string Filled(string text) =>
        text.Contains("por completar", StringComparison.OrdinalIgnoreCase) || text.Trim().Trim('_', '…', '.').Length == 0 ? string.Empty : text.Trim();

    private static string Without(string text, string start) =>
        text.StartsWith(start + " ", StringComparison.OrdinalIgnoreCase) ? text[(start.Length + 1)..].TrimStart() : text;

    private static List<(string Key, int Start, int End)> Blocks(List<string> lines)
    {
        var blocks = new List<(string Key, int Start, int End)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (Heading().Match(lines[i]) is { Success: true } m)
            {
                var end = lines.FindIndex(i + 1, l => l.TrimStart().StartsWith("## ", StringComparison.Ordinal));
                blocks.Add((m.Groups["key"].Value, i, end < 0 ? lines.Count : end));
            }
        }

        return blocks;
    }

    private static (List<string> Lines, bool Crlf) Read(SpecChange change)
    {
        var file = Path.Combine(change.Folder, FileName);
        var text = File.Exists(file) ? File.ReadAllText(file) : $"# Requisitos · {change.Id}\n";
        return ([.. text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')], text.Contains("\r\n", StringComparison.Ordinal));
    }

    private static void Write(SpecChange change, List<string> lines, bool crlf) =>
        File.WriteAllText(Path.Combine(change.Folder, FileName), string.Join('\n', lines).TrimEnd().Replace("\n", crlf ? "\r\n" : "\n", StringComparison.Ordinal) + (crlf ? "\r\n" : "\n"));
}
