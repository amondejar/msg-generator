using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Stratum.Core.Scenarios;

/// <summary>
/// The scenarios' JSON helpers: variables ("{{orderId}}", "{{$guid}}"), the paths of "capture" ($.items[0].id) and
/// the comparison of what was expected with what arrived (only the fields written in the scenario count).
/// </summary>
public static partial class ScenarioJson
{
    /// <summary>The values of a run: the captured ones and those of the run itself ($run).</summary>
    public sealed class Variables
    {
        private readonly Dictionary<string, JsonNode?> values = new(StringComparer.Ordinal);

        public Variables(string runId) => RunId = runId;

        public string RunId { get; }

        public IReadOnlyDictionary<string, JsonNode?> Values => values;

        public void Set(string name, JsonNode? value) => values[name] = value?.DeepClone();

        /// <summary>A copy of <paramref name="node"/> with its variables replaced; a string that's only "{{x}}" takes x's type.</summary>
        public JsonNode? Apply(JsonNode? node) => node switch
        {
            null => null,
            JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Apply(p.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Apply)]),
            JsonValue v when v.TryGetValue<string>(out var text) => ApplyText(text),
            _ => node.DeepClone(),
        };

        /// <summary>The text with its variables replaced (values as text).</summary>
        public string Text(string text) => Pattern().Replace(text, m => AsText(Value(m.Groups[1].Value)));

        private JsonNode? ApplyText(string text)
        {
            var whole = Pattern().Match(text);
            return whole.Success && whole.Length == text.Length ? Value(whole.Groups[1].Value)?.DeepClone() : JsonValue.Create(Text(text));
        }

        private JsonNode? Value(string name)
        {
            switch (name)
            {
                case "$guid": return JsonValue.Create(Guid.NewGuid().ToString());
                case "$now": return JsonValue.Create(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                case "$today": return JsonValue.Create(DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                case "$run": return JsonValue.Create(RunId);
                case "$random": return JsonValue.Create(Random.Shared.Next(1, 1_000_000));
            }

            return values.TryGetValue(name, out var value)
                ? value
                : throw new ScenarioException($"La variable {{{{{name}}}}} no tiene valor: ¿falta un \"capture\" en un paso anterior?");
        }

        private static string AsText(JsonNode? node) => node switch
        {
            null => "null",
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => node.ToJsonString(),
        };
    }

    /// <summary>Whether a text uses variables ("{{…}}").</summary>
    public static bool HasVariables(string text) => Pattern().IsMatch(text);

    /// <summary>The value at a path ($, $.a.b, $.items[0].id, $['a b']); null when it isn't there.</summary>
    public static bool TryRead(JsonNode? root, string path, out JsonNode? value)
    {
        value = null;
        if (!path.StartsWith('$'))
        {
            return false;
        }

        var current = root;
        var i = 1;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                var end = i + 1;
                while (end < path.Length && path[end] != '.' && path[end] != '[')
                {
                    end++;
                }

                if (!TryProperty(current, path[(i + 1)..end], out current))
                {
                    return false;
                }

                i = end;
            }
            else if (path[i] == '[')
            {
                var close = path.IndexOf(']', i);
                if (close < 0)
                {
                    return false;
                }

                var inside = path[(i + 1)..close].Trim();
                if (inside.Length >= 2 && (inside[0] is '\'' or '"') && inside[^1] == inside[0])
                {
                    if (!TryProperty(current, inside[1..^1], out current))
                    {
                        return false;
                    }
                }
                else if (int.TryParse(inside, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && current is JsonArray array && index >= 0 && index < array.Count)
                {
                    current = array[index];
                }
                else
                {
                    return false;
                }

                i = close + 1;
            }
            else
            {
                return false;
            }
        }

        value = current;
        return true;
    }

    /// <summary>
    /// What differs between what's expected and what arrived: only the fields of <paramref name="expected"/> count
    /// (property names without regard to case; numbers by value). Empty when it matches.
    /// </summary>
    public static IReadOnlyList<string> Differences(JsonNode? expected, JsonNode? actual)
    {
        var differences = new List<string>();
        Compare(expected, actual, "$", differences);
        return differences;
    }

    /// <summary>A JSON text as a node, or null when it isn't JSON.</summary>
    public static JsonNode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>"10s", "500ms", "2m", or a number of seconds.</summary>
    public static bool TryDuration(JsonNode? node, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (node is JsonValue number && number.TryGetValue<double>(out var seconds))
        {
            duration = TimeSpan.FromSeconds(seconds);
            return seconds >= 0;
        }

        var text = (node as JsonValue)?.TryGetValue<string>(out var s) == true ? s.Trim() : null;
        var match = text is null ? Match.Empty : DurationPattern().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var amount = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        duration = match.Groups[2].Value switch
        {
            "ms" => TimeSpan.FromMilliseconds(amount),
            "m" or "min" => TimeSpan.FromMinutes(amount),
            _ => TimeSpan.FromSeconds(amount),
        };
        return true;
    }

    private static void Compare(JsonNode? expected, JsonNode? actual, string path, List<string> differences)
    {
        switch (expected)
        {
            case null:
                if (actual is not null)
                {
                    differences.Add($"{path}: esperaba null y llegó {Short(actual)}");
                }

                break;
            case JsonObject wanted:
                if (actual is not JsonObject got)
                {
                    differences.Add($"{path}: esperaba un objeto y llegó {Short(actual)}");
                    break;
                }

                foreach (var (key, value) in wanted)
                {
                    if (!TryProperty(got, key, out var inner))
                    {
                        differences.Add($"{path}.{key}: no está");
                        continue;
                    }

                    Compare(value, inner, $"{path}.{key}", differences);
                }

                break;
            case JsonArray wantedList:
                if (actual is not JsonArray gotList)
                {
                    differences.Add($"{path}: esperaba una lista y llegó {Short(actual)}");
                    break;
                }

                if (wantedList.Count != gotList.Count)
                {
                    differences.Add($"{path}: esperaba {wantedList.Count} elemento(s) y llegaron {gotList.Count}");
                    break;
                }

                for (var i = 0; i < wantedList.Count; i++)
                {
                    Compare(wantedList[i], gotList[i], $"{path}[{i}]", differences);
                }

                break;
            case JsonValue value:
                if (!SameValue(value, actual))
                {
                    differences.Add($"{path}: esperaba {Short(value)} y llegó {Short(actual)}");
                }

                break;
        }
    }

    private static bool SameValue(JsonValue expected, JsonNode? actual)
    {
        if (actual is not JsonValue got)
        {
            return false;
        }

        if (expected.TryGetValue<decimal>(out var a) && got.TryGetValue<decimal>(out var b))
        {
            return a == b;
        }

        if (expected.TryGetValue<bool>(out var x) && got.TryGetValue<bool>(out var y))
        {
            return x == y;
        }

        var left = expected.TryGetValue<string>(out var s1) ? s1 : expected.ToJsonString();
        var right = got.TryGetValue<string>(out var s2) ? s2 : got.ToJsonString();
        return string.Equals(left, right, StringComparison.Ordinal);
    }

    private static bool TryProperty(JsonNode? node, string name, out JsonNode? value)
    {
        value = null;
        if (node is not JsonObject o)
        {
            return false;
        }

        if (o.TryGetPropertyValue(name, out value))
        {
            return true;
        }

        foreach (var (key, inner) in o)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = inner;
                return true;
            }
        }

        return false;
    }

    private static string Short(JsonNode? node)
    {
        var text = node?.ToJsonString() ?? "null";
        return text.Length > 80 ? text[..80] + "…" : text;
    }

    [GeneratedRegex(@"\{\{\s*(\$?[A-Za-z_][A-Za-z0-9_.-]*)\s*\}\}")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*(ms|s|m|min)?$")]
    private static partial Regex DurationPattern();
}

/// <summary>Something in a scenario that can't be run as it is: its message says what.</summary>
public sealed class ScenarioException(string message) : Exception(message);
