using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>A file of yours the guides write (0.95), shown before it's saved.</summary>
/// <param name="Path">Relative to the service.</param>
/// <param name="Previous">What it had when this was worked out; null when it didn't exist.</param>
public sealed record WrittenFile(string Path, string Content, string? Previous);

/// <summary>What a guide writes: its files, and whether it replaces code of yours (not just a skeleton of Stratum's).</summary>
public sealed record WrittenCode(IReadOnlyList<WrittenFile> Files, bool Replaces);

/// <summary>A piece of data an expression can take: Name ("Amount.Amount" inside a value object), its type and its C#.</summary>
public sealed record CodeField(string Name, PropertyDefinition Property);

/// <summary>What the handler and test guides share: where each type of the service is, its data and its C# values.</summary>
public static partial class CodeWriter
{
    // At the start of the line: the types inside others (an event's own Money) don't count.
    [GeneratedRegex(@"^(?:public|internal)?\s*(?:static |sealed |abstract |partial |readonly )*(?:class|record|interface|enum|struct)\s+(?:struct\s+)?(?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex TypeName();

    [GeneratedRegex(@"^\s*namespace\s+(?<name>[\w.]+)", RegexOptions.Multiline)]
    private static partial Regex NamespaceLine();

    /// <summary>The types of the service's own code (generated and yours): name, namespace, file.</summary>
    internal static ILookup<string, (string Namespace, string File)> Types(string serviceDirectory)
    {
        var found = new List<(string Name, string Namespace, string File)>();
        foreach (var file in Sources(Path.Combine(serviceDirectory, "src")))
        {
            var text = File.ReadAllText(file);
            var space = NamespaceLine().Match(text).Groups["name"].Value;
            found.AddRange(TypeName().Matches(text).Select(m => (m.Groups["name"].Value, space, file)));
        }

        return found.Distinct().ToLookup(t => t.Name, t => (t.Namespace, t.File), StringComparer.Ordinal);
    }

    internal static IEnumerable<string> Sources(string folder) =>
        !Directory.Exists(folder) ? [] : Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

    /// <summary>The data one by one: a value object, as its fields ("Amount.Amount"). Lists and optional objects aren't here.</summary>
    internal static IReadOnlyList<CodeField> Flatten(IEnumerable<PropertyDefinition> properties, IReadOnlyList<ItemTypeDefinition>? types)
    {
        var result = new List<CodeField>();
        foreach (var property in properties.Where(p => !p.IsList))
        {
            if (!property.IsObject)
            {
                result.Add(new CodeField(property.Name, property));
            }
            else if (!property.Nullable && (property.Fields ?? types?.FirstOrDefault(t => t.Name == property.Of)?.Properties) is { } fields)
            {
                result.AddRange(fields.Where(f => !f.IsList && !f.IsObject).Select(f => new CodeField($"{property.Name}.{f.Name}", f)));
            }
        }

        return result;
    }

    /// <summary>The event's data: its id and what it carries.</summary>
    public static IReadOnlyList<CodeField> EventFields(Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        return [new CodeField("Id", new PropertyDefinition { Name = "Id", Type = "guid" }), .. Flatten(subscription.Properties, null)];
    }

    /// <summary>The entity's data that has to be given when one is created.</summary>
    public static IReadOnlyList<CodeField> EntityFields(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        return Flatten(entity.Properties, definition.Types);
    }

    /// <summary>A new entity in C#: Create(…) of the aggregate (clean-ddd), or its properties.</summary>
    /// <param name="value">The C# of each piece of data.</param>
    internal static string New(ServiceDefinition definition, EntityDefinition entity, Func<CodeField, string> value, string indent)
    {
        var parts = new List<(string Name, string Value)>();
        foreach (var property in entity.Properties)
        {
            var fields = Flatten([property], definition.Types);
            parts.Add((property.Name,
                property.IsList ? "[]"
                : !property.IsObject ? value(fields[0])
                : fields.Count == 0 ? "null"
                : PropertyTypes.ValueObjectOf(property, definition.Types) is not null
                    ? $"new {property.Of}({string.Join(", ", fields.Select(value))})"
                    : $"new {property.Of} {{ {string.Join(", ", fields.Select(f => $"{f.Property.Name} = {value(f)}"))} }}"));
        }

        return definition.Architecture == Architectures.CleanDdd
            ? $"{entity.Name}.Create(\n{string.Join(",\n", parts.Select(p => $"{indent}    {EntityCodeGen.Camel(p.Name)}: {p.Value}"))})"
            : $"new {entity.Name}\n{indent}{{\n{string.Concat(parts.Select(p => $"{indent}    {p.Name} = {p.Value},\n"))}{indent}}}";
    }

    /// <summary>A fixed value written by a person, in C#; throws saying what was expected.</summary>
    public static string Literal(PropertyDefinition property, string value)
    {
        ArgumentNullException.ThrowIfNull(property);
        var text = (value ?? string.Empty).Trim();
        StratumException Wrong(string expected) => new($"«{text}» no vale para {property.Name}: {expected}.");
        if (property.Nullable && text is "" or "null")
        {
            return "null";
        }

        switch (property.Type.ToLowerInvariant())
        {
            case PropertyTypes.EnumType:
                return IsIdentifier(text) ? $"{property.Enum}.{text}" : throw Wrong($"un valor de {property.Enum}");
            case "string":
                return Quote(value ?? string.Empty);
            case "int" or "long":
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    ? number.ToString(CultureInfo.InvariantCulture) + (property.Type.Equals("long", StringComparison.OrdinalIgnoreCase) ? "L" : string.Empty) : throw Wrong("un número entero");
            case "decimal":
                return decimal.TryParse(text.Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                    ? amount.ToString(CultureInfo.InvariantCulture) + "m" : throw Wrong("un número");
            case "bool":
                return text.ToLowerInvariant() switch { "true" or "sí" or "si" => "true", "false" or "no" => "false", _ => throw Wrong("true o false") };
            case "guid":
                return text is "" or "new" ? "Guid.NewGuid()" : Guid.TryParse(text, out var id) ? $"new Guid(\"{id}\")" : throw Wrong("un identificador (o vacío: uno nuevo)");
            case "date":
                return text == "now" ? "DateOnly.FromDateTime(DateTime.UtcNow)"
                    : DateOnly.TryParse(text, CultureInfo.InvariantCulture, out var day) ? $"new DateOnly({day.Year}, {day.Month}, {day.Day})" : throw Wrong("una fecha (2027-03-01)");
            case "datetime":
                return text == "now" ? "DateTimeOffset.UtcNow"
                    : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                        ? $"new DateTimeOffset({at.Year}, {at.Month}, {at.Day}, {at.Hour}, {at.Minute}, {at.Second}, TimeSpan.Zero)" : throw Wrong("una fecha y hora (2027-03-01 10:00)");
            default:
                throw new StratumException($"No se puede escribir aquí un valor de tipo {property.Type} ({property.Name}).");
        }
    }

    internal static string Quote(string text) =>
        "\"" + string.Concat(text.Replace("\r", string.Empty, StringComparison.Ordinal).Select(c => c switch
        {
            '\\' => "\\\\", '"' => "\\\"", '\n' => "\\n", '\t' => "\\t",
            _ => char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString(),
        })) + "\"";

    internal static bool IsIdentifier(string text) =>
        text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>
    /// The using lines a file needs, sorted (System first): with an alias for a name that two of them have (the service's
    /// own PaymentFailed and the event of another service).
    /// </summary>
    internal static List<string> Usings(IEnumerable<string> namespaces, ILookup<string, (string Namespace, string File)> types, string own, params (string Type, string Namespace)[] mustBe)
    {
        var used = namespaces.Where(n => n.Length > 0 && n != own).Distinct().ToList();
        var lines = used.OrderBy(n => n is "System" || n.StartsWith("System.", StringComparison.Ordinal) ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal).Select(n => $"using {n};").ToList();
        lines.AddRange(mustBe.Where(t => types[t.Type].Any(x => x.Namespace != t.Namespace && used.Contains(x.Namespace))).Select(t => $"using {t.Type} = {t.Namespace}.{t.Type};"));
        return lines;
    }

    /// <summary>Adds a member before the first line that starts with <paramref name="before"/>, or at the end of the type.</summary>
    internal static string Insert(string text, string member, string? before = null)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var at = before is null ? -1 : lines.FindIndex(l => l.TrimStart().StartsWith(before, StringComparison.Ordinal));
        if (at >= 0)
        {
            lines.InsertRange(at, [.. member.Split('\n'), string.Empty]);
        }
        else
        {
            at = lines.FindLastIndex(l => l.TrimEnd() == "}");
            if (at < 0)
            {
                throw new StratumException("No se encuentra el final de la clase: añádelo a mano.");
            }

            lines.InsertRange(at, [string.Empty, .. member.Split('\n')]);
        }

        return string.Join('\n', lines);
    }

    /// <summary>Saves what a guide wrote; refuses if one of the files changed since it was shown.</summary>
    public static void Save(string serviceDirectory, WrittenCode code)
    {
        ArgumentNullException.ThrowIfNull(code);
        foreach (var file in code.Files)
        {
            var full = Path.Combine(serviceDirectory, file.Path);
            if ((File.Exists(full) ? File.ReadAllText(full) : null) != file.Previous)
            {
                throw new StratumException($"{file.Path} ha cambiado mientras tanto: vuelve a abrirlo para no perder nada.");
            }
        }

        foreach (var file in code.Files)
        {
            if (file.Previous is null)
            {
                UserCode.Create(serviceDirectory, file.Path, file.Content);
            }
            else
            {
                UserCode.Save(serviceDirectory, file.Path, file.Content);
            }
        }
    }

    internal static WrittenFile Written(string serviceDirectory, string path, string content)
    {
        var full = Path.Combine(serviceDirectory, path);
        return new WrittenFile(path, content, File.Exists(full) ? File.ReadAllText(full) : null);
    }

    /// <summary>The subscription by "Booking.Confirmed", "BookingConfirmed" or its handler's name.</summary>
    public static Subscription Event(ServiceDefinition definition, string name)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(name);
        var plain = name.Trim().Replace(".", string.Empty, StringComparison.Ordinal);
        plain = plain.EndsWith("Handler", StringComparison.Ordinal) ? plain[..^"Handler".Length] : plain;
        var own = (definition.Subscriptions ?? []).Where(s => s.HasHandler).ToList();
        return own.FirstOrDefault(s => s.EventClass.Equals(plain, StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"{definition.Service.Name} no tiene un handler de {name}. {(own.Count == 0 ? "No escucha ningún evento." : $"Escucha: {string.Join(", ", own.Select(s => $"{s.Entity}.{s.Event}"))}.")}");
    }

    internal static EntityDefinition Entity(ServiceDefinition definition, string name) =>
        definition.Entities.FirstOrDefault(e => e.Name == name)
        ?? throw new StratumException($"{definition.Service.Name} no tiene la entidad «{name}».");
}
