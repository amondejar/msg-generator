using System.Globalization;
using System.Text.RegularExpressions;

namespace Stratum.Core.Model;

/// <summary>One condition of a requirement: "Status = Active", "Status = Active|Trial", "Level >= 3".</summary>
/// <param name="Operator">One of =, !=, &gt;=, &lt;=.</param>
/// <param name="Values">One value; with = and !=, one or several.</param>
public sealed record ReferenceCondition(string Property, string Operator, IReadOnlyList<string> Values)
{
    public override string ToString() => $"{Property} {Operator} {string.Join('|', Values)}";
}

/// <summary>
/// What a row has to be like for this service to point to it (1.3): "only an active player can book", in stratum.json as
/// <c>"rules": { "requires": "Status = Active" }</c> of Booking.PlayerId. It reads the local copy of the other service's
/// entity (its replica), so nobody is called. Checked when the reference is set: on create, and on update only if it
/// changes, so a booking made before the player was blocked can still be edited.
/// </summary>
public static partial class ReferenceRequirement
{
    /// <summary>The conditions of a requirement, all of them needed ("Status = Active and Level >= 3").</summary>
    public static IReadOnlyList<ReferenceCondition> Parse(string requires)
    {
        ArgumentNullException.ThrowIfNull(requires);
        var conditions = new List<ReferenceCondition>();
        foreach (var part in And().Split(requires.Trim()))
        {
            var m = Condition().Match(part);
            var values = m.Success ? m.Groups["values"].Value.Split('|', StringSplitOptions.TrimEntries).Select(v => v.Trim('"', '\'')).ToList() : [];
            var op = m.Groups["op"].Value is "==" ? "=" : m.Groups["op"].Value;
            if (!m.Success || values.Any(v => v.Length == 0) || (op is ">=" or "<=" && values.Count > 1))
            {
                throw new StratumException($"No entiendo la condición '{part.Trim()}'. Se escribe <Dato> = <Valor> (también !=, >= y <=; varios valores con |): " +
                                           "Status = Active, Status = Active|Trial, Level >= 3. Varias condiciones, con «and».");
            }

            conditions.Add(new(m.Groups["property"].Value, op, values));
        }

        return conditions;
    }

    /// <summary>The same requirement, written as Stratum keeps it.</summary>
    public static string Normalize(string requires) => string.Join(" and ", Parse(requires));

    /// <summary>The types a condition can look at (the events carry an enum as its text).</summary>
    public static bool CanCheck(PropertyDefinition p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return !p.IsList && p.Type is "string" or "bool" or "int" or "long" or "decimal";
    }

    /// <summary>What's wrong with the requirement of a reference, given what the local copy has.</summary>
    public static IEnumerable<string> Problems(string where, string requires, ReplicaDefinition replica)
    {
        ArgumentNullException.ThrowIfNull(replica);
        IReadOnlyList<ReferenceCondition> conditions;
        string? error = null;
        try
        {
            conditions = Parse(requires);
        }
        catch (StratumException ex)
        {
            conditions = [];
            error = ex.Message;
        }

        if (error is not null)
        {
            yield return $"{where}: {error}";
        }

        foreach (var c in conditions)
        {
            if (Find(replica, c) is not { } p)
            {
                yield return $"{where}: la copia de {replica.Entity} no tiene {c.Property}, que hace falta para exigir «{c}». Tiene {string.Join(", ", replica.Properties.Select(x => x.Name))}; añádelo a la copia (stratum replica fields <carpeta de {replica.Service}> {replica.Entity} --fields …) o cambia la condición.";
            }
            else if (!CanCheck(p))
            {
                yield return $"{where}: {c.Property} no se puede usar en una condición: valen textos, sí/no y números.";
            }
            else if (c.Operator is ">=" or "<=" && p.Type is "string" or "bool")
            {
                yield return $"{where}: {c.Operator} es para números, y {c.Property} es {p.Type}.";
            }
            else if (c.Values.FirstOrDefault(v => !Fits(p, v)) is { } wrong)
            {
                yield return $"{where}: '{wrong}' no es un valor de {c.Property} ({(p.Type == "bool" ? "true o false" : p.Type)}).";
            }
        }
    }

    /// <summary>The conditions as C# over the row of the copy: e.Status == "Active" &amp;&amp; e.Level &gt;= 3.</summary>
    public static string Predicate(string requires, ReplicaDefinition replica, string row = "e")
    {
        ArgumentNullException.ThrowIfNull(replica);
        return string.Join(" && ", Parse(requires).Select(c =>
        {
            var p = Find(replica, c)!;
            var tests = c.Values.Select(v => $"{row}.{p.Name} {(c.Operator == "=" ? "==" : c.Operator)} {Literal(p, v)}").ToList();
            return tests.Count == 1 ? tests[0] : $"({string.Join(c.Operator == "=" ? " || " : " && ", tests)})";
        }));
    }

    /// <summary>A value of <paramref name="property"/> that meets the condition (or doesn't), as C#; null when it can't be told.</summary>
    public static string? Sample(PropertyDefinition property, ReferenceCondition condition, bool meets)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(condition);
        return Raw(property, condition, meets) is { } value ? Literal(property, value) : null;
    }

    /// <summary>
    /// A value that meets everything the references ask of that field, as C# (for the row the tests use); null when nothing is
    /// asked. If they can't be met at once (one wants Active and another one Blocked), it meets the first.
    /// </summary>
    public static string? Sample(PropertyDefinition property, IEnumerable<ReferenceCondition> conditions)
    {
        ArgumentNullException.ThrowIfNull(property);
        var mine = conditions.Where(c => c.Property.Equals(property.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var candidates = mine.SelectMany(c => (c.Operator == "=" ? c.Values : []).Append(Raw(property, c, meets: true))).OfType<string>().ToList();
        return candidates.Count == 0 ? null : Literal(property, candidates.FirstOrDefault(v => mine.All(c => Meets(property, c, v))) ?? candidates[0]);
    }

    private static bool Meets(PropertyDefinition property, ReferenceCondition condition, string value)
    {
        if (property.Type is "string" or "bool")
        {
            return condition.Values.Contains(value) == (condition.Operator == "=");
        }

        var number = decimal.Parse(value, CultureInfo.InvariantCulture);
        var given = condition.Values.Select(v => decimal.Parse(v, CultureInfo.InvariantCulture)).ToList();
        return condition.Operator switch
        {
            "=" => given.Contains(number),
            "!=" => !given.Contains(number),
            ">=" => number >= given[0],
            _ => number <= given[0],
        };
    }

    private static string? Raw(PropertyDefinition property, ReferenceCondition condition, bool meets)
    {
        var given = condition.Values;
        if (condition.Operator is ">=" or "<=")
        {
            var limit = decimal.Parse(given[0], CultureInfo.InvariantCulture);
            return ValueRules.Number(meets ? limit : condition.Operator == ">=" ? limit - 1 : limit + 1);
        }

        if (condition.Operator == "=" == meets)
        {
            return given[0];
        }

        // Any value but those.
        return property.Type switch
        {
            "bool" => given.Distinct().Count() > 1 ? null : given[0] == "true" ? "false" : "true",
            "string" => new[] { "sample" }.Concat(Enumerable.Range(1, given.Count).Select(n => $"other{n}")).First(v => !given.Contains(v)),
            _ => ValueRules.Number(given.Max(v => decimal.Parse(v, CultureInfo.InvariantCulture)) + 1),
        };
    }

    /// <summary>The requirements of the service on a copy: what its references to it ask for.</summary>
    public static IEnumerable<(string Owner, PropertyDefinition Property, string Requires)> On(ServiceDefinition definition, string entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.Entities.SelectMany(e => e.Properties.Select(p => (Owner: e.Name, Property: p)))
            .Concat((definition.Types ?? []).SelectMany(t => t.Properties.Select(p => (Owner: t.Name, Property: p))))
            .Where(x => x.Property.ReplicaOf == entity && x.Property.Rules?.Requires is not null)
            .Select(x => (x.Owner, x.Property, x.Property.Rules!.Requires!));
    }

    /// <summary>
    /// Values that the publisher will never send, so the rule would refuse everything ("Activo", when its enum has Active).
    /// </summary>
    public static IEnumerable<string> Warnings(ServiceDefinition definition, IEnumerable<ServiceDefinition> system)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var services = system.ToList();
        foreach (var replica in definition.Replicas ?? [])
        {
            foreach (var (owner, property, requires) in On(definition, replica.Entity))
            {
                foreach (var c in Parse(requires))
                {
                    if (ValuesOf(services, replica, c.Property) is { Count: > 0 } known && c.Values.FirstOrDefault(v => !known.Contains(v)) is { } unknown)
                    {
                        yield return $"{owner}.{property.Name} exige {c}, pero en {replica.Service} {replica.Entity}.{c.Property} nunca vale {unknown}: puede ser {string.Join(", ", known)}.";
                    }
                }
            }
        }
    }

    /// <summary>The values a field of the copy can have when its publisher keeps an enum there (empty: any).</summary>
    public static IReadOnlyList<string> ValuesOf(IEnumerable<ServiceDefinition> system, ReplicaDefinition replica, string property)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(replica);
        var publisher = system.FirstOrDefault(s => s.Service.Name == replica.Service);
        var name = publisher?.Entities.FirstOrDefault(e => e.Name == replica.Entity)?.Properties.FirstOrDefault(p => p.Name.Equals(property, StringComparison.OrdinalIgnoreCase))?.Enum;
        return publisher?.Enums?.FirstOrDefault(e => e.Name == name)?.Values ?? [];
    }

    private static PropertyDefinition? Find(ReplicaDefinition replica, ReferenceCondition c) =>
        replica.Properties.FirstOrDefault(p => p.Name.Equals(c.Property, StringComparison.OrdinalIgnoreCase));

    private static bool Fits(PropertyDefinition p, string value) => p.Type switch
    {
        "bool" => value is "true" or "false",
        "int" => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        "long" => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        "decimal" => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
        _ => true,
    };

    private static string Literal(PropertyDefinition p, string value) => p.Type switch
    {
        "string" => PropertyTypes.CSharpString(value),
        "decimal" => value + "m",
        "long" => value + "L",
        _ => value,
    };

    [GeneratedRegex(@"\s+(?:and|y|&&)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex And();

    [GeneratedRegex(@"^\s*(?<property>[A-Za-z_]\w*)\s*(?<op>==|=|!=|>=|<=)\s*(?<values>[^=<>!].*?)\s*$")]
    private static partial Regex Condition();
}
