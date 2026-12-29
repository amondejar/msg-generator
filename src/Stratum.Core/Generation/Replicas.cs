using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Local copies of entities of other services ("stratum replica"): a table kept up to date by a generated handler of
/// the publisher's Created, Updated and Deleted events. The three subscriptions are ordinary ones without a handler of
/// yours (Handler = false); if you already listen to one of them, your handler stays and runs too.
/// </summary>
public static class Replicas
{
    /// <summary>Types a replica can copy: plain values (enumerations travel as text).</summary>
    private static readonly HashSet<string> CopiableTypes = new(StringComparer.Ordinal) { "string", "int", "long", "decimal", "bool", "guid", "date", "datetime" };

    /// <summary>Fields of the publisher's events a replica can copy (Id aside).</summary>
    public static IReadOnlyList<PropertyDefinition> Copiable(Subscription created)
    {
        ArgumentNullException.ThrowIfNull(created);
        return [.. created.Properties.Where(p => !p.IsList && CopiableTypes.Contains(p.Type))];
    }

    /// <summary>
    /// Adds the replica of <paramref name="entityName"/> of <paramref name="publisher"/> to <paramref name="current"/>,
    /// with the given fields (all the copiable ones when null).
    /// </summary>
    public static ServiceDefinition Add(ServiceDefinition current, ServiceDefinition publisher, string entityName, IReadOnlyList<string>? fields = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(publisher);
        if (current.Messaging is null)
        {
            throw new StratumException($"{current.Service.Name} necesita mensajería para tener réplicas: stratum messaging on --broker kafka");
        }

        if (current.Persistence is null)
        {
            throw new StratumException($"{current.Service.Name} necesita base de datos para guardar la réplica: añade antes una entidad (o elige la base de datos).");
        }

        if (publisher.Service.Name == current.Service.Name)
        {
            throw new StratumException("Una réplica es de una entidad de otro servicio: dentro del mismo servicio usa una relación (stratum relation add).");
        }

        var entity = ServicePlanner.FindEntity(publisher, entityName);
        var missing = Subscription.Events.Where(e => !entity.PublishesEvent(e)).ToList();
        if (missing.Count > 0)
        {
            throw new StratumException(
                $"{publisher.Service.Name} no publica {string.Join(", ", missing.Select(e => entity.Name + e))}: la réplica necesita los tres eventos. " +
                $"Actívalos en {publisher.Service.Name} (stratum events on {entity.Name}, o «Publicar» en el Studio).");
        }

        if ((current.Replicas ?? []).Any(r => r.Entity == entity.Name))
        {
            throw new StratumException($"{current.Service.Name} ya tiene una réplica de {entity.Name}.");
        }

        if (current.Entities.Any(e => e.Name == entity.Name + "Replica" || e.Plural == entity.Name + "Replicas"))
        {
            throw new StratumException($"{current.Service.Name} ya tiene una entidad {entity.Name}Replica: renómbrala antes.");
        }

        var created = ServicePlanner.SubscriptionTo(publisher, entity.Name, Subscription.Created);
        var copiable = Copiable(created);
        var chosen = fields is null ? copiable : [.. fields.Select(f =>
            copiable.FirstOrDefault(p => p.Name.Equals(f.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException(created.Properties.Any(p => p.Name.Equals(f.Trim(), StringComparison.OrdinalIgnoreCase))
                ? $"{entity.Name}.{f.Trim()} no se puede copiar en una réplica (listas y elementos compuestos no)."
                : $"{entity.Name} no tiene '{f.Trim()}'. Datos que se pueden copiar: {string.Join(", ", copiable.Select(p => p.Name))}."))];

        var updated = current;
        foreach (var name in Subscription.Events)
        {
            var subscription = ServicePlanner.SubscriptionTo(publisher, entity.Name, name);
            var existing = (updated.Subscriptions ?? []).FirstOrDefault(subscription.Matches);
            if (existing is null)
            {
                updated = updated with { Subscriptions = [.. updated.Subscriptions ?? [], subscription with { Handler = false }] };
            }
        }

        var replica = new ReplicaDefinition
        {
            Service = publisher.Service.Name, Entity = entity.Name, Properties = chosen,
            Route = EntityCodeGen.Kebab(entity.Plural),
        };
        updated = updated with { Replicas = [.. updated.Replicas ?? [], replica] };
        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>
    /// Removes the replica and the subscriptions it alone used (the ones with a handler of yours stay).
    /// </summary>
    public static ServiceDefinition Remove(ServiceDefinition current, string service, string entity)
    {
        ArgumentNullException.ThrowIfNull(current);
        var replica = Find(current, service, entity);
        var subscriptions = (current.Subscriptions ?? [])
            .Where(s => !(s.Service == replica.Service && s.Entity == replica.Entity && !s.HasHandler) || Flows.Uses(current, s))
            .ToList();
        var replicas = current.Replicas!.Where(r => r != replica).ToList();
        return current with
        {
            Replicas = replicas.Count == 0 ? null : replicas,
            Subscriptions = subscriptions.Count == 0 ? null : subscriptions,
        };
    }

    /// <summary>Changes the fields a replica copies.</summary>
    public static ServiceDefinition SetFields(ServiceDefinition current, ServiceDefinition publisher, string entity, IReadOnlyList<string>? fields)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(publisher);
        var replica = Find(current, publisher.Service.Name, entity);
        var withoutIt = current with { Replicas = [.. current.Replicas!.Where(r => r != replica)] };
        var added = Add(withoutIt with { Replicas = withoutIt.Replicas!.Count == 0 ? null : withoutIt.Replicas }, publisher, replica.Entity, fields);
        // Keep the order of the replicas.
        var fresh = added.Replicas!.Last();
        return added with { Replicas = [.. current.Replicas!.Select(r => r == replica ? fresh : r)] };
    }

    public static ReplicaDefinition Find(ServiceDefinition current, string service, string entity)
    {
        ArgumentNullException.ThrowIfNull(current);
        return (current.Replicas ?? []).FirstOrDefault(r =>
                   r.Service.Equals(service, StringComparison.OrdinalIgnoreCase) && r.Entity.Equals(entity, StringComparison.OrdinalIgnoreCase))
               ?? throw new StratumException($"{current.Service.Name} no tiene una réplica de {service}.{entity}. " +
                                             $"Réplicas: {string.Join(", ", (current.Replicas ?? []).Select(r => $"{r.Service}.{r.Entity}").DefaultIfEmpty("ninguna"))}.");
    }

    /// <summary>The publisher's route of each replica (for the initial load), from the services of the workspace.</summary>
    public static ServiceDefinition WithRoutes(ServiceDefinition consumer, IEnumerable<ServiceDefinition> services)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(services);
        if (consumer.Replicas is not { Count: > 0 } replicas)
        {
            return consumer;
        }

        var all = services.ToList();
        var updated = replicas.Select(r =>
        {
            var entity = all.FirstOrDefault(s => s.Service.Name == r.Service)?.Entities.FirstOrDefault(e => e.Name == r.Entity);
            var route = entity is null ? r.Route : EntityCodeGen.Kebab(entity.Plural);
            return route == r.Route ? r : r with { Route = route };
        }).ToList();
        return updated.SequenceEqual(replicas) ? consumer : consumer with { Replicas = updated };
    }

    /// <summary>
    /// After the subscriptions were copied again from the publisher ("subscribe --sync"): the replica keeps the fields
    /// that still exist, with their new type.
    /// </summary>
    public static ServiceDefinition Refresh(ServiceDefinition consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        if (consumer.Replicas is not { Count: > 0 } replicas)
        {
            return consumer;
        }

        var refreshed = replicas.Where(r => Subscription.Events.All(e =>
            (consumer.Subscriptions ?? []).Any(s => s.Service == r.Service && s.Entity == r.Entity && s.Event == e))).Select(r =>
        {
            var created = (consumer.Subscriptions ?? []).FirstOrDefault(s => s.Service == r.Service && s.Entity == r.Entity && s.Event == Subscription.Created);
            if (created is null)
            {
                return r;
            }

            var copiable = Copiable(created);
            return r with { Properties = [.. r.Properties.Select(p => copiable.FirstOrDefault(c => c.Name == p.Name)).OfType<PropertyDefinition>()] };
        }).ToList();
        // A replica that lost one of its events goes, and so do the subscriptions only it used.
        var orphans = (consumer.Subscriptions ?? []).Where(s => !s.HasHandler && !Flows.Uses(consumer, s) && !refreshed.Any(r => r.Service == s.Service && r.Entity == s.Entity)).ToList();
        var subscriptions = (consumer.Subscriptions ?? []).Except(orphans).ToList();
        return consumer with
        {
            Replicas = refreshed.Count == 0 ? null : refreshed,
            Subscriptions = subscriptions.Count == 0 ? null : subscriptions,
        };
    }

    /// <summary>
    /// "CustomerId:Customer" when Customer is a replica of the service (and no entity of its own): a reference to the
    /// replica (<see cref="PropertyDefinition.ReplicaOf"/>), in the entities and in the item types. The parser can't know
    /// it (it gives <see cref="PropertyDefinition.References"/>); every change goes through here before it's checked and
    /// saved. A <see cref="PropertyDefinition.ReplicaOf"/> whose replica is now an entity of the service is a reference.
    /// </summary>
    public static ServiceDefinition LinkReferences(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var entities = definition.Entities.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var replicas = (definition.Replicas ?? []).Select(r => r.Entity).Where(e => !entities.Contains(e)).ToHashSet(StringComparer.Ordinal);
        PropertyDefinition Link(PropertyDefinition p) =>
            p.References is { } target && replicas.Contains(target)
                ? p with { References = null, ReplicaOf = target, Unique = p.Unique == true ? true : null, OnDelete = p.OnDelete is null or DeleteBehaviors.Restrict ? null : p.OnDelete }
            : p.ReplicaOf is { } replica && entities.Contains(replica) ? p with { References = replica, ReplicaOf = null }
            : p;

        bool Changes(IEnumerable<PropertyDefinition> properties) => properties.Any(p => !ReferenceEquals(Link(p), p));
        if (!definition.Entities.Any(e => Changes(e.Properties)) && !(definition.Types ?? []).Any(t => Changes(t.Properties)))
        {
            return definition;
        }

        return definition with
        {
            Entities = [.. definition.Entities.Select(e => Changes(e.Properties) ? e with { Properties = [.. e.Properties.Select(Link)] } : e)],
            Types = definition.Types is null ? null : [.. definition.Types.Select(t => Changes(t.Properties) ? t with { Properties = [.. t.Properties.Select(Link)] } : t)],
        };
    }

    /// <summary>Problems of the references to replicas (for <see cref="ModelRules.Validate"/>, after <see cref="LinkReferences"/>).</summary>
    public static IEnumerable<string> ReferenceProblems(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var replicas = (definition.Replicas ?? []).Select(r => r.Entity).ToHashSet(StringComparer.Ordinal);
        var owners = definition.Entities.Select(e => (Owner: e.Name, e.Properties, ValueObject: false))
            .Concat((definition.Types ?? []).Select(t => (Owner: t.Name, t.Properties, ValueObject: t.IsValueObject)));
        foreach (var (owner, properties, valueObject) in owners)
        {
            foreach (var p in properties.Where(p => p.ReplicaOf is not null))
            {
                if (!replicas.Contains(p.ReplicaOf!))
                {
                    yield return $"{owner}.{p.Name} apunta a la réplica de {p.ReplicaOf}, que el servicio ya no tiene: vuelve a añadirla (stratum replica add) o cambia {p.Name} a guid.";
                }
                else if (p.IsList)
                {
                    yield return $"{owner}.{p.Name}: una lista de ids de una réplica ({p.ReplicaOf}) aún no se puede; usa una lista de elementos con su {p.ReplicaOf}Id (p. ej. Lines:OrderLine[] con ProductId:Product).";
                }
                else if (valueObject)
                {
                    yield return $"{owner}.{p.Name}: un value object solo tiene campos de tipos básicos y enumerados; la referencia a {p.ReplicaOf} va en un tipo de elemento.";
                }
                else if (p.Unique is not null || p.OnDelete is not null)
                {
                    yield return $"{owner}.{p.Name}: 1–1 (unique) y el comportamiento al borrar (onDelete) no valen con una réplica ({p.ReplicaOf}): sin clave ajena, borrar en el otro servicio no puede impedirse ni propagarse.";
                }
                else if (p.Rules?.Requires is { } requires && definition.Replicas!.First(r => r.Entity == p.ReplicaOf) is var copy
                         && ReferenceRequirement.Problems($"{owner}.{p.Name}", requires, copy).FirstOrDefault() is { } unmet)
                {
                    yield return unmet;
                }
                else if (definition.Persistence is null)
                {
                    yield return $"{owner}.{p.Name}: comprobar la réplica de {p.ReplicaOf} necesita base de datos.";
                }
            }
        }
    }

    /// <summary>What a copy keeps that it didn't before (everything, for a new one).</summary>
    internal static IReadOnlyList<string> Gains(ServiceDefinition current, ReplicaDefinition replica)
    {
        var was = (current.Replicas ?? []).FirstOrDefault(r => r.Service == replica.Service && r.Entity == replica.Entity);
        return [.. replica.Properties.Where(p => was?.Properties.Any(x => x.Name == p.Name) != true).Select(p => p.Name)];
    }

    /// <summary>
    /// The new data of a copy is read from its owner's API when the service starts. If that API asks to sign in, the rows that
    /// already existed stay without it until they change; and with a condition on it, none of them could be chosen.
    /// </summary>
    internal static IEnumerable<string> LoadWarnings(ServiceDefinition current, ServiceDefinition updated, IEnumerable<ServiceDefinition> system, bool keycloak = false)
    {
        foreach (var replica in updated.Replicas ?? [])
        {
            if (Gains(current, replica) is not { Count: > 0 } gained || system.FirstOrDefault(s => s.Service.Name == replica.Service)?.Features.Auth != true)
            {
                continue;
            }

            // With the system's Keycloak, this service signs in on its own account: only its client is missing, which goes with the AppHost.
            if (keycloak)
            {
                yield return $"{replica.Service} pide iniciar sesión: para traer los {replica.Entity} que ya existen, {updated.Service.Name} se identifica con un cliente suyo de Keycloak. Regenera el AppHost (stratum aspire, o en Ejecutar) para que lo tenga.";
                continue;
            }

            var asked = ReferenceRequirement.On(updated, replica.Entity).SelectMany(x => ReferenceRequirement.Parse(x.Requires)).Any(c => gained.Contains(c.Property, StringComparer.OrdinalIgnoreCase));
            yield return $"{replica.Service} pide iniciar sesión, y {updated.Service.Name} no puede leer de su API los {replica.Entity} que ya existen: llegarán a la copia ({string.Join(", ", gained)}) cuando cambien. " +
                         $"Para traerlos al arrancar, dale una identidad (ServiceIdentity__Authority, __ClientId y __ClientSecret), o configura Replicas:{replica.Service}:Authorization{(asked ? "; hasta entonces, tu condición los rechaza" : string.Empty)}.";
        }
    }

    /// <summary>Problems of the replicas of a service (for <see cref="ModelRules.Validate"/>).</summary>
    public static IEnumerable<string> Problems(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        foreach (var replica in definition.Replicas ?? [])
        {
            foreach (var name in Subscription.Events)
            {
                if (!(definition.Subscriptions ?? []).Any(s => s.Service == replica.Service && s.Entity == replica.Entity && s.Event == name))
                {
                    yield return $"La réplica de {replica.Service}.{replica.Entity} necesita escuchar {replica.Entity}{name}.";
                }
            }

            if ((definition.Replicas ?? []).Count(r => r.Entity == replica.Entity) > 1)
            {
                yield return $"Dos réplicas de entidades llamadas {replica.Entity}: no pueden convivir en el mismo servicio.";
            }

            foreach (var p in replica.Properties.Where(p => p.IsList || !CopiableTypes.Contains(p.Type)))
            {
                yield return $"La réplica de {replica.Entity} no puede copiar {p.Name} (listas y elementos compuestos no).";
            }

            var created = (definition.Subscriptions ?? []).FirstOrDefault(s => s.Service == replica.Service && s.Entity == replica.Entity && s.Event == Subscription.Created);
            foreach (var p in created is null ? [] : replica.Properties.Where(p => !created.Properties.Any(c => c.Name == p.Name && c.Type == p.Type)))
            {
                yield return $"La réplica de {replica.Entity} copia {p.Name}, que {replica.Entity}Created no trae (o con otro tipo): stratum subscribe --sync la pone al día.";
            }
        }
    }
}
