using System.Text;
using System.Text.RegularExpressions;

namespace Stratum.Core.Generation;

/// <summary>A parameter of a contract (Guid? PlayerId): its type, its name, and whether it can be null.</summary>
public sealed record ContractParameter(string Type, string Name)
{
    public bool Optional => Type.EndsWith('?');
}

/// <summary>A type of the generated code whose data change, and your files that create it: they stop compiling until they give them.</summary>
/// <param name="Service">The service's folder, relative to the system.</param>
/// <param name="Files">Relative to the system.</param>
public sealed record BrokenCalls(string Service, string Type, IReadOnlyList<ContractParameter> Added, IReadOnlyList<string> Files);

/// <summary>An edit offered for one of your files: the new data, as null, where they go.</summary>
/// <param name="File">Relative to the system.</param>
/// <param name="Before">The call as it is; <paramref name="After"/>, as it would be.</param>
public sealed record CallFix(string File, int Line, string Type, IReadOnlyList<string> Added, string Before, string After)
{
    /// <summary>Where the call's arguments start in the file (after its parenthesis).</summary>
    internal int Start { get; init; }

    internal string Old { get; init; } = string.Empty;

    internal string New { get; init; } = string.Empty;
}

/// <summary>
/// The calls that create a generated record (an event, a request) after the record got new data (0.98.1): which files of
/// yours have them, before applying a change; and, once they don't compile, the call with the new data as null when all of
/// them are optional. Only the text of the call is looked at: nothing is written until you accept it.
/// </summary>
public static partial class CallFixer
{
    /// <summary>The data of a record in a source file, in order; null if it isn't there.</summary>
    public static IReadOnlyList<ContractParameter>? Parameters(string source, string type)
    {
        ArgumentNullException.ThrowIfNull(source);
        var record = Regex.Match(source, $@"\brecord\s+(?:class\s+|struct\s+)?{Regex.Escape(type)}\s*\(");
        if (!record.Success || Arguments(source, record.Index + record.Length) is not { } arguments)
        {
            return null;
        }

        var list = new List<ContractParameter>();
        foreach (var argument in arguments.Items)
        {
            var text = Attributes().Replace(argument, string.Empty).Split('=')[0].Trim();
            var space = text.LastIndexOfAny([' ', '\n', '\t']);
            if (space < 0)
            {
                return null;
            }

            list.Add(new ContractParameter(text[..space].Trim(), text[(space + 1)..].Trim()));
        }

        return list;
    }

    /// <summary>
    /// What the change breaks in your code: the records of the generated code that get new data between the system
    /// (<paramref name="root"/>) and how it will be (<paramref name="after"/>, a copy with the change applied), and your files that create them.
    /// </summary>
    public static IReadOnlyList<BrokenCalls> Broken(string root, string after)
    {
        var list = new List<BrokenCalls>();
        foreach (var service in SpecChanges.Services(after))
        {
            var was = Path.Combine(root, service.RelativeDirectory);
            var now = Path.Combine(after, service.RelativeDirectory);
            if (!Directory.Exists(was))
            {
                continue;
            }

            IReadOnlyList<(string Path, string Text)>? own = null;
            foreach (var file in Sources(now).Where(f => f.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)))
            {
                var previous = Path.Combine(was, Path.GetRelativePath(now, file));
                if (!File.Exists(previous))
                {
                    continue;
                }

                var (old, text) = (File.ReadAllText(previous), File.ReadAllText(file));
                if (old == text)
                {
                    continue;
                }

                foreach (var type in RecordName().Matches(text).Select(m => m.Groups[1].Value).Distinct())
                {
                    if (Parameters(old, type) is not { } before || Parameters(text, type) is not { } current
                        || current.Where(p => !before.Any(b => b.Name == p.Name)).ToList() is not { Count: > 0 } added)
                    {
                        continue;
                    }

                    own ??= [.. Sources(was).Where(f => !f.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)).Select(f => (f, File.ReadAllText(f)))];
                    var files = own.Where(f => Regex.IsMatch(f.Text, $@"\bnew\s+(?:[\w.]+\.)?{Regex.Escape(type)}\s*\("))
                        .Select(f => Path.GetRelativePath(root, f.Path).Replace('\\', '/')).ToList();
                    if (files.Count > 0)
                    {
                        list.Add(new BrokenCalls(service.RelativeDirectory.Replace('\\', '/'), type, added, files));
                    }
                }
            }
        }

        return list;
    }

    /// <summary>
    /// The call at a place of a file (where the compiler says a parameter is missing) with the new data as null; null if
    /// some of them can't be null, or it isn't clear which ones they are.
    /// </summary>
    /// <param name="now">The data the record has.</param>
    /// <param name="before">The ones it had, if it's known (before applying the change).</param>
    public static CallFix? Suggest(string file, string source, int line, int column, string type, IReadOnlyList<ContractParameter> now, IReadOnlyList<ContractParameter>? before)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(now);
        var at = Offset(source, line, column);
        var open = at < 0 ? -1 : source.IndexOf('(', at);
        if (open < 0 || !CallName().IsMatch(source[at..open]) || Arguments(source, open + 1) is not { } arguments)
        {
            return null;
        }

        if (Rewrite(arguments, now, before, source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n") is not var (text, added))
        {
            return null;
        }

        var name = source[at..(open + 1)];
        return new CallFix(file, line, type, added, Compact(name + arguments.Text + ")"), Compact(name + text + ")"))
        {
            Start = open + 1,
            Old = arguments.Text,
            New = text,
        };
    }

    /// <summary>A file with its calls fixed, if they are still as they were when it was suggested.</summary>
    public static string Apply(string source, IEnumerable<CallFix> fixes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(fixes);
        foreach (var fix in fixes.OrderByDescending(f => f.Start))
        {
            if (string.CompareOrdinal(source, fix.Start, fix.Old + ")", 0, fix.Old.Length + 1) != 0)
            {
                throw new StratumException($"{fix.File} ha cambiado desde la comprobación: compila otra vez.");
            }

            source = source[..fix.Start] + fix.New + source[(fix.Start + fix.Old.Length)..];
        }

        return source;
    }

    private static (string Text, IReadOnlyList<string> Added)? Rewrite((string Text, IReadOnlyList<string> Items) arguments, IReadOnlyList<ContractParameter> now, IReadOnlyList<ContractParameter>? before, string newline)
    {
        var items = arguments.Items;
        var named = items.Select(i => Named().Match(i)).Select(m => m.Success ? m.Groups[1].Value : null).ToList();
        var positional = named.TakeWhile(n => n is null).Count();
        if (positional < items.Count)
        {
            // CourtId: x, PlayerId: null
            var left = now.Skip(positional).Where(p => !named.Contains(p.Name)).ToList();
            return named.Skip(positional).Any(n => n is null) || left.Count == 0 || left.Any(p => !p.Optional) ? null
                : (Append(arguments.Text, string.Join(", ", left.Select(p => $"{p.Name}: null"))), [.. left.Select(p => p.Name)]);
        }

        // Which ones are new: what the change added or, if it isn't known, the only ones that can be null.
        var count = now.Count - items.Count;
        var fresh = before is null ? [] : now.Where(p => !before.Any(b => b.Name == p.Name)).ToList();
        var missing = fresh.Count == count ? fresh : now.Where(p => p.Optional).ToList();
        if (count <= 0 || missing.Count != count || missing.Any(p => !p.Optional))
        {
            return null;
        }

        var lines = items.Count > 1 && items[1].TrimStart(' ', '\t') is ['\r' or '\n', ..];   // one per line
        var tail = items.Count == 0 ? string.Empty : items[^1][items[^1].TrimEnd().Length..];   // a line break before the closing parenthesis
        var list = new List<string>();
        var next = 0;
        foreach (var parameter in now)
        {
            var item = missing.Contains(parameter) ? "null" : items[next++].Trim();
            list.Add(list.Count == 0 ? (items.Count == 0 ? string.Empty : Indent(items[0])) + item
                : (lines ? newline + Indent(items[1]).Trim('\r', '\n') : " ") + item);
        }

        return (string.Join(",", list) + tail, [.. missing.Select(p => p.Name)]);
    }

    private static string Append(string text, string what)
    {
        var end = text.TrimEnd();
        return $"{end}, {what}{text[end.Length..]}";
    }

    private static string Indent(string item) => item[..^item.TrimStart().Length];

    private static string Compact(string text) => Spaces().Replace(text, " ").Replace("( ", "(", StringComparison.Ordinal).Replace(" )", ")", StringComparison.Ordinal);

    private static int Offset(string source, int line, int column)
    {
        var at = 0;
        for (var i = 1; i < line; i++)
        {
            at = source.IndexOf('\n', at) + 1;
            if (at == 0)
            {
                return -1;
            }
        }

        at += Math.Max(0, column - 1);
        return at < source.Length ? at : -1;
    }

    /// <summary>
    /// What there is between a parenthesis (just before <paramref name="start"/>) and the one that closes it, split at its
    /// commas: the ones inside other brackets, texts or comments don't count.
    /// </summary>
    internal static (string Text, IReadOnlyList<string> Items)? Arguments(string source, int start)
    {
        var items = new List<string>();
        var (depth, from) = (0, start);
        for (var i = start; i < source.Length; i++)
        {
            switch (source[i])
            {
                case '"' or '\'' or '$' or '@' when Text(source, i) is var end && end > i:
                    i = end - 1;
                    break;
                case '/' when i + 1 < source.Length && source[i + 1] == '/':
                    i = source.IndexOf('\n', i) is >= 0 and var newline ? newline : source.Length;
                    break;
                case '/' when i + 1 < source.Length && source[i + 1] == '*':
                    i = source.IndexOf("*/", i + 2, StringComparison.Ordinal) is >= 0 and var close ? close + 1 : source.Length;
                    break;
                case '<' when Generic().Match(source, i) is { Success: true } generic:   // Dictionary<string, int>, not a < b
                    i += generic.Length - 1;
                    break;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' when depth == 0:
                    if (source[from..i].Trim().Length > 0)
                    {
                        items.Add(source[from..i]);
                    }

                    return (source[start..i], items);
                case ')' or ']' or '}':
                    depth--;
                    break;
                case ',' when depth == 0:
                    items.Add(source[from..i]);
                    from = i + 1;
                    break;
            }
        }

        return null;
    }

    // Where the text (or character) that starts here ends; the same place if none starts. An interpolated one is skipped
    // with its holes, texts in them included.
    private static int Text(string source, int at)
    {
        var i = at;
        var (verbatim, interpolated) = (false, false);
        while (i < source.Length && source[i] is '$' or '@')
        {
            verbatim |= source[i] == '@';
            interpolated |= source[i++] == '$';
        }

        if (i >= source.Length || source[i] is not ('"' or '\''))
        {
            return at;
        }

        var quotes = 0;
        while (i + quotes < source.Length && source[i + quotes] == '"')
        {
            quotes++;
        }

        if (quotes >= 3)
        {
            var close = source.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
            return close < 0 ? source.Length : close + quotes;
        }

        var quote = source[i++];
        for (; i < source.Length; i++)
        {
            if (source[i] == '\\' && !verbatim)
            {
                i++;
            }
            else if (source[i] == quote)
            {
                if (verbatim && i + 1 < source.Length && source[i + 1] == quote)
                {
                    i++;
                    continue;
                }

                return i + 1;
            }
            else if (interpolated && source[i] == '{')
            {
                if (i + 1 < source.Length && source[i + 1] == '{')
                {
                    i++;
                    continue;
                }

                for (var depth = 1; ++i < source.Length && depth > 0;)
                {
                    if (source[i] is '"' or '\'' or '$' or '@' && Text(source, i) is var end && end > i)
                    {
                        i = end - 1;
                    }
                    else
                    {
                        depth += source[i] switch { '{' => 1, '}' => -1, _ => 0 };
                    }
                }

                i--;
            }
        }

        return source.Length;
    }

    private static IEnumerable<string> Sources(string folder) =>
        Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(folder, f).Split('/', '\\').Any(part => part is "bin" or "obj" or "node_modules"));

    [GeneratedRegex(@"\brecord\s+(?:class\s+|struct\s+)?(\w+)\s*\(")]
    private static partial Regex RecordName();

    [GeneratedRegex(@"^\s*(\w+)\s*:(?!:)")]
    private static partial Regex Named();

    // From where the compiler points to the parenthesis: BookingCancelled, Events.BookingCancelled, or new (…).
    [GeneratedRegex(@"^(?:new\s+)?[\w.:\s]*$")]
    private static partial Regex CallName();

    [GeneratedRegex(@"\G<[\w\s.,?\[\]:]+(?:<[\w\s.,?\[\]:]+>[\w\s.,?\[\]:]*)*>(?=\s*[\w({\[>?.])")]
    private static partial Regex Generic();

    [GeneratedRegex(@"^\s*(?:\[[^\]]*\]\s*)+")]
    private static partial Regex Attributes();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
