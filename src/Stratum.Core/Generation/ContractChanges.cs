using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>What a change of the published events means for one service that listens to them.</summary>
/// <param name="Consumer">The service that listens.</param>
/// <param name="EventClass">The event (CustomerUpdated).</param>
/// <param name="Breaking">True when what it receives no longer matches what it expects (it fails or gets empty data).</param>
/// <param name="Detail">What changes, in words.</param>
/// <param name="Gone">True when the event is no longer published at all.</param>
public sealed record ContractImpact(string Consumer, string EventClass, bool Breaking, string Detail, bool Gone = false)
{
    /// <summary>The field of the event it's about (its name in the consumer's copy); null for the whole event.</summary>
    public string? Field { get; init; }

    /// <summary>The consumer's own files (not generated) that seem to use <see cref="Field"/>: they stop compiling or get empty data.</summary>
    public IReadOnlyList<string> Uses { get; init; } = [];
}

/// <summary>
/// Compares the events a service publishes before and after a change with what each service of the system that
/// listens to them expects (its copy of the contract in stratum.json): removed or retyped fields it uses, events that
/// are no longer published, and new fields it won't receive until it updates its copy.
/// </summary>
public static class ContractChanges
{
    public static IReadOnlyList<ContractImpact> Impacts(ServiceDefinition before, ServiceDefinition after, IEnumerable<ServiceDefinition> system)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(system);
        var service = before.Service.Name;
        var old = Contracts(before);
        var now = Contracts(after);
        if (Same(old, now))
        {
            return [];
        }

        system = [.. system];
        var renames = ConsumerFollowing.Renames(before, after);

        var impacts = new List<ContractImpact>();
        foreach (var consumer in system.Where(s => s.Service.Name != service))
        {
            foreach (var subscription in (consumer.Subscriptions ?? []).Where(s => s.Service == service))
            {
                if (!old.TryGetValue(subscription.Topic, out var was))
                {
                    continue;   // it didn't match before either: not this change's doing
                }

                var replica = Subscription.Events.Contains(subscription.Event)
                    ? (consumer.Replicas ?? []).FirstOrDefault(r => r.Service == service && r.Entity == subscription.Entity)
                    : null;
                var name = consumer.Service.Name;
                var eventClass = subscription.Entity + subscription.Event;
                if (!now.TryGetValue(subscription.Topic, out var fields))
                {
                    impacts.Add(new(name, eventClass, true,
                        $"{service} deja de publicar {eventClass} y {name} lo escucha{(replica is null ? string.Empty : " (también su réplica)")}: no le llegará nada más.", Gone: true));
                    continue;
                }

                foreach (var expected in subscription.Properties)
                {
                    var before1 = was.FirstOrDefault(p => p.Name == expected.Name);
                    var after1 = fields.FirstOrDefault(p => p.Name == expected.Name);
                    var copied = replica?.Properties.Any(p => p.Name == expected.Name) == true ? " (lo copia su réplica)" : string.Empty;
                    if (before1 is null)
                    {
                        continue;
                    }

                    if (after1 is null && renames.TryGetValue((subscription.Entity, expected.Name), out var newName) && fields.Any(p => p.Name == newName))
                    {
                        impacts.Add(new(name, eventClass, true, $"{eventClass}.{expected.Name} pasa a llamarse {newName} y {name} lo usa{copied}: le llegará vacío hasta que se actualice.") { Field = expected.Name });
                    }
                    else if (after1 is null)
                    {
                        impacts.Add(new(name, eventClass, true, $"{eventClass} deja de llevar {expected.Name}, que {name} usa{copied}: le llegará vacío.") { Field = expected.Name });
                    }
                    else if (Shape(before1) != Shape(after1))
                    {
                        impacts.Add(Retyped(name, eventClass, expected.Name, before1, after1, copied));
                    }
                }

                var added = fields.Where(p => !was.Any(x => x.Name == p.Name) && !subscription.Properties.Any(x => x.Name == p.Name)
                                             && !renames.Any(r => r.Key.Entity == subscription.Entity && r.Value == p.Name)).Select(p => p.Name).ToList();
                if (added.Count > 0)
                {
                    impacts.Add(new(name, eventClass, false,
                        $"{eventClass} añade {string.Join(", ", added)}: {name} lo ignora hasta que actualice su copia del contrato."));
                }
            }
        }

        return impacts;
    }

    /// <summary>A field whose type changes: looser (now optional) or stricter (now required), or another type.</summary>
    private static ContractImpact Retyped(string consumer, string eventClass, string field, PropertyDefinition was, PropertyDefinition now, string copied)
    {
        var looser = Shape(was with { Nullable = true }) == Shape(now with { Nullable = true });
        return (looser && now.Nullable
            ? new ContractImpact(consumer, eventClass, true, $"{eventClass}.{field} pasa a ser opcional y {consumer} lo espera siempre{copied}: puede llegarle vacío.")
            : looser
                ? new ContractImpact(consumer, eventClass, false, $"{eventClass}.{field} pasa a ser obligatorio: {consumer} lo admite igual.")
                : new ContractImpact(consumer, eventClass, true,
                    $"{eventClass}.{field} cambia de {Shape(was)} a {Shape(now)} y {consumer} lo usa{copied}: no podrá leer el evento (irá a dead-letter).")) with { Field = field };
    }

    /// <summary>
    /// The system as it is now: what each service that listens expects (its copy of the contract) against what its
    /// publisher publishes today. Catches what no single change shows: a consumer left behind (--no-consumers, an edit
    /// by hand, another branch), a publisher that stopped publishing. Services whose publisher isn't in the system are
    /// skipped (nothing to compare with).
    /// </summary>
    public static IReadOnlyList<ContractImpact> Check(IEnumerable<ServiceDefinition> system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var all = system.ToList();
        var impacts = new List<ContractImpact>();
        foreach (var consumer in all)
        {
            var name = consumer.Service.Name;
            foreach (var subscription in consumer.Subscriptions ?? [])
            {
                var publisher = all.FirstOrDefault(s => s.Service.Name == subscription.Service);
                if (publisher is null || publisher.Service.Name == name)
                {
                    continue;
                }

                var now = publisher.Messaging is null ? null : Contracts(publisher).GetValueOrDefault(subscription.Topic);
                var replica = Subscription.Events.Contains(subscription.Event)
                    ? (consumer.Replicas ?? []).FirstOrDefault(r => r.Service == publisher.Service.Name && r.Entity == subscription.Entity)
                    : null;
                if (now is null)
                {
                    impacts.Add(new(name, subscription.EventClass, true,
                        $"{publisher.Service.Name} no publica {subscription.EventClass} y {name} lo escucha{(replica is null ? string.Empty : " (también su réplica)")}: no le llega nada.", Gone: true));
                    continue;
                }

                foreach (var expected in subscription.Properties)
                {
                    var copied = replica?.Properties.Any(p => p.Name == expected.Name) == true ? " (lo copia su réplica)" : string.Empty;
                    var current = now.FirstOrDefault(p => p.Name == expected.Name);
                    if (current is null)
                    {
                        impacts.Add(new(name, subscription.EventClass, true, $"{subscription.EventClass} ya no lleva {expected.Name}, que {name} usa{copied}: le llega vacío.") { Field = expected.Name });
                    }
                    else if (Shape(expected) != Shape(current))
                    {
                        impacts.Add(Retyped(name, subscription.EventClass, expected.Name, expected, current, copied));
                    }
                }

                var added = now.Where(p => !subscription.Properties.Any(x => x.Name == p.Name)).Select(p => p.Name).ToList();
                if (added.Count > 0)
                {
                    impacts.Add(new(name, subscription.EventClass, false,
                        $"{subscription.EventClass} lleva también {string.Join(", ", added)}: {name} lo ignora hasta que actualice su copia del contrato."));
                }
            }
        }

        return impacts;
    }

    /// <summary>
    /// Adds to each breaking impact on a field the consumer's own files that seem to use it (a .cs that isn't generated,
    /// names the event and reads ".Field"): those are what stop compiling, or start getting empty data, after the change.
    /// </summary>
    /// <param name="systemRoot">The folder that holds the services.</param>
    public static IReadOnlyList<ContractImpact> WithUses(IReadOnlyList<ContractImpact> impacts, string systemRoot)
    {
        ArgumentNullException.ThrowIfNull(impacts);
        if (!impacts.Any(i => i.Breaking && i.Field is not null))
        {
            return impacts;
        }

        Dictionary<string, string> folders;
        try
        {
            folders = AspireGenerator.Discover(systemRoot, 3)
                .GroupBy(s => s.Definition.Service.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => Path.Combine(Path.GetFullPath(systemRoot), g.First().RelativeDirectory), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StratumException)
        {
            return impacts;
        }

        var sources = new Dictionary<string, IReadOnlyList<(string Path, string Text)>>(StringComparer.Ordinal);
        return [.. impacts.Select(impact =>
        {
            if (!impact.Breaking || impact.Field is not { } field || !folders.TryGetValue(impact.Consumer, out var folder))
            {
                return impact;
            }

            if (!sources.TryGetValue(folder, out var files))
            {
                sources[folder] = files = OwnSources(folder);
            }

            var reads = new System.Text.RegularExpressions.Regex(@"\.\s*" + System.Text.RegularExpressions.Regex.Escape(field) + @"\b");
            var uses = files.Where(f => f.Text.Contains(impact.EventClass, StringComparison.Ordinal) && reads.IsMatch(f.Text)).Select(f => f.Path).Take(5).ToList();
            return uses.Count == 0 ? impact : impact with { Uses = uses };
        })];
    }

    /// <summary>The consumer's own C# files (not *.g.cs, not bin/obj), relative to its folder.</summary>
    private static IReadOnlyList<(string Path, string Text)> OwnSources(string folder)
    {
        try
        {
            return [.. Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
                .Where(f => !f.Split('/').Any(part => part is "bin" or "obj" or "node_modules"))
                .Select(f => (f, File.ReadAllText(Path.Combine(folder, f))))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Whether the change touches the published events at all (cheap: no need to look at the system otherwise).</summary>
    public static bool Changed(ServiceDefinition before, ServiceDefinition after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return !Same(Contracts(before), Contracts(after));
    }

    /// <summary>One warning per consumer, with what to do after applying (<paramref name="followed"/>: updated with it).</summary>
    public static IEnumerable<string> Warnings(IReadOnlyList<ContractImpact> impacts, IReadOnlyCollection<string>? followed = null)
    {
        ArgumentNullException.ThrowIfNull(impacts);
        foreach (var consumer in impacts.GroupBy(i => i.Consumer))
        {
            var breaking = consumer.Any(i => i.Breaking);
            if (followed?.Contains(consumer.Key) == true)
            {
                // Updated with this change (contracts, replica): what's left is the user's code and deploying both.
                yield return $"{consumer.Key} escucha estos eventos: se actualiza también al aplicar (lo que copia de ellos).\n"
                             + string.Join("\n", consumer.Select(i => (i.Breaking ? "  ✕ " : "  · ") + i.Detail.Split(':')[0] + "." + UsesText(i)))
                             + (breaking ? $"\n  Revisa los handlers de {consumer.Key} que usen esos campos, y despliega los dos servicios a la vez." : string.Empty);
                continue;
            }

            yield return (breaking ? $"Cambio que rompe el contrato con {consumer.Key}:\n" : $"Cambio compatible para {consumer.Key}:\n")
                         + string.Join("\n", consumer.Select(i => (i.Breaking ? "  ✕ " : "  · ") + i.Detail + UsesText(i)))
                         + (consumer.Any(i => i.Gone)
                             ? $"\n  Después: stratum subscribe --sync --prune en {consumer.Key} (deja de escuchar lo que ya no se publica; si su réplica lo necesita, se quita)"
                             : $"\n  Después: stratum subscribe --sync en {consumer.Key} (o «Actualizar contrato» en su Mensajería)")
                         + (breaking ? ", y revisa sus handlers. Hasta entonces, despliega los dos servicios a la vez." : ".");
        }
    }

    private static string UsesText(ContractImpact impact) =>
        impact.Uses.Count == 0 ? string.Empty : $"\n      lo usa: {string.Join(", ", impact.Uses)}";

    private static Dictionary<string, IReadOnlyList<PropertyDefinition>> Contracts(ServiceDefinition definition) =>
        IntegrationEvents.Of(definition).GroupBy(e => e.Topic).ToDictionary(g => g.Key, g => IntegrationEvents.Payload(definition, g.First()), StringComparer.Ordinal);

    private static bool Same(Dictionary<string, IReadOnlyList<PropertyDefinition>> a, Dictionary<string, IReadOnlyList<PropertyDefinition>> b) =>
        a.Count == b.Count && a.All(x => b.TryGetValue(x.Key, out var other)
                                         && x.Value.Count == other.Count
                                         && x.Value.Zip(other).All(p => p.First.Name == p.Second.Name && Shape(p.First) == Shape(p.Second)));

    /// <summary>The type of a field as it travels (what decides whether a consumer can read it).</summary>
    private static string Shape(PropertyDefinition p)
    {
        var type = p.Fields is { Count: > 0 } fields ? "{" + string.Join(", ", fields.Select(f => f.Name + ": " + Shape(f))) + "}" : p.Of ?? p.Type;
        return (p.IsList ? $"lista de {type}" : type) + (p.Nullable ? "?" : string.Empty);
    }
}
