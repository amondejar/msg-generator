using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>A service that listens to the events of the one being changed, updated with it.</summary>
/// <param name="Service">The consumer.</param>
/// <param name="Directory">Its folder.</param>
/// <param name="Plan">Its changes (its stratum.json, its contracts, its replica).</param>
/// <param name="Summary">What changes in it, in words.</param>
/// <param name="NeedsMigration">Its replica's table changes: it needs a migration too.</param>
public sealed record ConsumerUpdate(string Service, string Directory, ChangePlan Plan, IReadOnlyList<string> Summary, bool NeedsMigration);

/// <summary>
/// When the events a service publishes change, the services that listen to them follow: their copy of the contract
/// is copied again, their replicas keep the fields that still exist (with their new type), and a renamed field is
/// renamed in the replica too, recorded in its pendingRenames so its migration renames the column instead of dropping
/// it. New fields aren't added to a replica: what it copies is the consumer's choice ("stratum replica fields").
/// </summary>
public static class ConsumerFollowing
{
    private static readonly AsyncLocal<bool> Off = new();

    /// <summary>Turns the following off for this flow ("--no-consumers"): the consumers stay as they are.</summary>
    public static bool Enabled
    {
        get => !Off.Value;
        set => Off.Value = !value;
    }

    /// <summary>The consumers of <paramref name="before"/> that change with <paramref name="after"/>, with their plans.</summary>
    public static IReadOnlyList<ConsumerUpdate> Plan(string directory, ServiceDefinition before, ServiceDefinition after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var publisherDirectory = Path.GetFullPath(directory);
        var parent = Path.GetDirectoryName(publisherDirectory);
        if (parent is null || !Enabled)
        {
            return [];
        }

        List<AspireService> discovered;
        try
        {
            discovered = [.. AspireGenerator.Discover(parent, 3)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StratumException)
        {
            return [];
        }

        // The system as it will be: the publisher with its change.
        var services = discovered.Select(s => s.Definition.Service.Name == before.Service.Name ? after : s.Definition).ToList();
        var updates = new List<ConsumerUpdate>();
        foreach (var other in discovered)
        {
            var consumerDirectory = Path.GetFullPath(Path.Combine(parent, other.RelativeDirectory));
            var current = other.Definition;
            if (consumerDirectory == publisherDirectory || !(current.Subscriptions ?? []).Any(s => s.Service == before.Service.Name))
            {
                continue;
            }

            var summary = new List<string>();
            var updated = Follow(current, before, after, services, summary);
            if (updated == current)
            {
                continue;
            }

            ChangePlan plan;
            try
            {
                plan = ServicePlanner.Plan(consumerDirectory, current, updated,
                    new GenerationOptions { Team = Templating.TeamTemplates.Find(consumerDirectory) }, system: services);
            }
            catch (StratumException ex)
            {
                throw new StratumException($"{before.Service.Name} no puede cambiar así: {current.Service.Name} lo escucha y dejaría de ser válido. {ex.Message}");
            }

            var needsMigration = updated.HasMigrations && !SameReplicas(current, updated);
            updates.Add(new ConsumerUpdate(current.Service.Name, consumerDirectory, plan, summary, needsMigration));
        }

        return updates;
    }

    /// <summary>The consumer after the publisher's change (the same instance when nothing changes for it).</summary>
    public static ServiceDefinition Follow(ServiceDefinition consumer, ServiceDefinition before, ServiceDefinition after,
        IReadOnlyList<ServiceDefinition> services, List<string>? summary = null)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var publisher = before.Service.Name;
        var renames = Renames(before, after);
        var pending = (consumer.PendingRenames ?? []).ToList();
        var renamed = consumer;
        if (renames.Count > 0 && consumer.Replicas is { Count: > 0 } replicas)
        {
            var newReplicas = replicas.Select(replica =>
            {
                if (replica.Service != publisher)
                {
                    return replica;
                }

                var properties = replica.Properties.Select(p =>
                {
                    if (!renames.TryGetValue((replica.Entity, p.Name), out var to) || replica.Properties.Any(x => x.Name == to))
                    {
                        return p;
                    }

                    // Chain with a rename not migrated yet: A → B, then B → C, is A → C.
                    var from = p.Name;
                    var previous = pending.FirstOrDefault(r => r.Entity == replica.Name && r.To == from);
                    if (previous is not null)
                    {
                        pending.Remove(previous);
                        from = previous.From;
                    }

                    if (from != to)
                    {
                        pending.Add(new PropertyRename { Entity = replica.Name, From = from, To = to });
                    }

                    summary?.Add($"réplica de {replica.Entity}: {p.Name} → {to} (su migración renombra la columna: los datos se conservan)");
                    return p with { Name = to };
                }).ToList();
                return replica with { Properties = properties };
            }).ToList();
            renamed = consumer with { Replicas = newReplicas, PendingRenames = pending.Count == 0 ? null : pending };

            // What the references ask of the copy ("Status = Active") names the field as it's called now.
            PropertyDefinition Renamed(PropertyDefinition p) =>
                p.ReplicaOf is { } of && p.Rules?.Requires is { } requires && replicas.Any(r => r.Service == publisher && r.Entity == of)
                    ? p with
                    {
                        Rules = p.Rules with
                        {
                            Requires = string.Join(" and ", ReferenceRequirement.Parse(requires).Select(c => renames.TryGetValue((of, c.Property), out var to) ? c with { Property = to } : c)),
                        },
                    }
                    : p;
            if (replicas.Any(r => ReferenceRequirement.On(consumer, r.Entity).Any()))
            {
                renamed = renamed with
                {
                    Entities = [.. renamed.Entities.Select(e => e with { Properties = [.. e.Properties.Select(Renamed)] })],
                    Types = renamed.Types is null ? null : [.. renamed.Types.Select(t => t with { Properties = [.. t.Properties.Select(Renamed)] })],
                };
            }

            // The contracts of the renamed events too, so the sync below sees them as the same field.
            renamed = renamed with
            {
                Subscriptions = (renamed.Subscriptions ?? []).Select(s => s.Service != publisher ? s : s with
                {
                    Properties = [.. s.Properties.Select(p => renames.TryGetValue((s.Entity, p.Name), out var to) && !s.Properties.Any(x => x.Name == to) ? p with { Name = to } : p)],
                }).ToList(),
            };
        }

        // The contracts copied again from the publisher as it will be; the replicas keep what still exists.
        var others = services.Where(s => s.Service.Name != publisher).Append(after).ToList();
        var synced = ServicePlanner.SyncSubscriptions(renamed, others);
        if (synced == consumer || (renamed == consumer && SameModel(synced, consumer)))
        {
            return consumer;
        }

        foreach (var subscription in synced.Subscriptions ?? [])
        {
            var was = (consumer.Subscriptions ?? []).FirstOrDefault(s => s.Topic == subscription.Topic);
            if (subscription.Service == publisher && was is not null && !SameFields(was.Properties, subscription.Properties))
            {
                summary?.Add($"contrato de {subscription.EventClass} copiado de nuevo{(subscription.HasHandler ? " (revisa tu handler si usa un campo que cambia)" : string.Empty)}");
            }
            else if (subscription.Service == publisher && was is not null && !ServicePlanner.SameProperties(was.Properties, subscription.Properties))
            {
                summary?.Add($"datos de prueba de {subscription.EventClass}: siguen las reglas nuevas (lo que llega es igual)");
            }
        }

        foreach (var replica in consumer.Replicas ?? [])
        {
            if (replica.Service != publisher)
            {
                continue;
            }

            var now = (synced.Replicas ?? []).FirstOrDefault(r => r.Service == replica.Service && r.Entity == replica.Entity);
            if (now is null)
            {
                summary?.Add($"réplica de {replica.Entity}: se quita ({publisher} deja de publicar sus eventos)");
                continue;
            }

            var dropped = replica.Properties.Where(p => !now.Properties.Any(n => n.Name == (renames.TryGetValue((replica.Entity, p.Name), out var to) ? to : p.Name))).Select(p => p.Name).ToList();
            if (dropped.Count > 0)
            {
                summary?.Add($"réplica de {replica.Entity}: deja de copiar {string.Join(", ", dropped)} ({publisher} ya no lo publica)");
            }

            var retyped = now.Properties.Where(n => replica.Properties.FirstOrDefault(p => p.Name == n.Name) is { } p && PropertyTypes.EntityCSharp(p) != PropertyTypes.EntityCSharp(n))
                .Select(n => n.Name).ToList();
            if (retyped.Count > 0)
            {
                summary?.Add($"réplica de {replica.Entity}: {string.Join(", ", retyped)} cambia de tipo");
            }
        }

        // The pending renames of replicas that are gone don't apply any more.
        var kept = (synced.PendingRenames ?? []).Where(r => synced.Entities.Any(e => e.Name == r.Entity) || (synced.Replicas ?? []).Any(x => x.Name == r.Entity)).ToList();
        return synced with { PendingRenames = kept.Count == 0 ? null : kept };
    }

    /// <summary>
    /// The renames of this change, by (entity, name before the change): new entries in pendingRenames, stored with
    /// the original name (A → C after A → B → C), so the name before is B.
    /// </summary>
    public static IReadOnlyDictionary<(string Entity, string From), string> Renames(ServiceDefinition before, ServiceDefinition after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var renames = new Dictionary<(string, string), string>();
        foreach (var rename in (after.PendingRenames ?? []).Where(r => !(before.PendingRenames ?? []).Contains(r)))
        {
            var entity = before.Entities.FirstOrDefault(e => e.Name == rename.Entity);
            if (entity is null)
            {
                continue;
            }

            var name = entity.Properties.Any(p => p.Name == rename.From)
                ? rename.From
                : (before.PendingRenames ?? []).FirstOrDefault(r => r.Entity == rename.Entity && r.From == rename.From)?.To;
            if (name is not null && name != rename.To)
            {
                renames[(rename.Entity, name)] = rename.To;
            }
        }

        return renames;
    }

    private static bool SameReplicas(ServiceDefinition a, ServiceDefinition b)
    {
        var x = a.Replicas ?? [];
        var y = b.Replicas ?? [];
        return x.Count == y.Count && x.Zip(y).All(p => p.First.Service == p.Second.Service && p.First.Entity == p.Second.Entity
            && ReplicaCodeGen.Fingerprint(p.First) == ReplicaCodeGen.Fingerprint(p.Second));
    }

    private static bool SameModel(ServiceDefinition a, ServiceDefinition b) =>
        ServiceGenerator.Serialize(a) == ServiceGenerator.Serialize(b);

    private static bool SameFields(IReadOnlyList<PropertyDefinition> a, IReadOnlyList<PropertyDefinition> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Name == p.Second.Name && PropertyTypes.EntityCSharp(p.First) == PropertyTypes.EntityCSharp(p.Second));
}
