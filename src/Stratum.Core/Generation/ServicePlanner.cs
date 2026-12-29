using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Computes what Stratum would change in a service folder, without touching the disk. Used by the CLI
/// ("stratum add entity") and by the Studio's review screen, so both always agree.
/// Ownership rules, so user code is never overwritten:
/// <list type="bullet">
/// <item><c>*.g.cs</c> and <c>stratum.json</c> belong to Stratum and are regenerated.</item>
/// <item>Entity, persistence and test-infrastructure files are created only if they don't exist.</item>
/// <item>Project files and appsettings only get the missing entries added.</item>
/// <item>Everything else is left untouched.</item>
/// </list>
/// </summary>
public static class ServicePlanner
{
    private static readonly HashSet<string> ReservedEntityNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ping", "Feature", "Features", "Data", "PagedResponse", "PagedResult", "Service", "Database",
    };

    /// <summary>A brand-new service: every file is created.</summary>
    public static ChangePlan NewService(string directory, ServiceDefinition definition, GenerationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
        {
            throw new StratumException($"La carpeta '{Path.GetFullPath(directory)}' ya existe y no está vacía.");
        }

        ModelRules.Validate(definition);
        CheckNewService(definition);
        var changes = ServiceGenerator.Generate(definition, options)
            .Select(f => new FileChange(f.Path, ChangeKind.Create, f.Content, null))
            .ToList();

        return new ChangePlan(directory, changes, []);
    }

    /// <summary>
    /// The classes new in <paramref name="updated"/> (entities, enums, item types) can't take a name the compiler would
    /// confuse (the service's namespace, a .NET type). Only the new ones: a service that already has one keeps working.
    /// </summary>
    /// <summary>A new service: its name and its classes' names (<see cref="NameClashes"/>).</summary>
    public static void CheckNewService(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        NameClashes.CheckServiceName(definition.Service.Name);
        CheckNewNames(null, definition);
    }

    private static void CheckNewNames(ServiceDefinition? current, ServiceDefinition updated)
    {
        var before = current is null ? new HashSet<string>(StringComparer.Ordinal)
            : current.Entities.Select(e => e.Name).Concat(current.EnumNames).Concat(current.TypeNames).ToHashSet(StringComparer.Ordinal);
        var service = updated.Service.Name;
        foreach (var name in updated.Entities.Select(e => e.Name).Where(n => !before.Contains(n)))
        {
            NameClashes.CheckModelName(name, "la entidad", service);
        }

        foreach (var name in updated.EnumNames.Where(n => !before.Contains(n)))
        {
            NameClashes.CheckModelName(name, "el enumerado", service);
        }

        foreach (var name in updated.TypeNames.Where(n => !before.Contains(n)))
        {
            NameClashes.CheckModelName(name, "el tipo", service);
        }
    }

    /// <summary>Normalizes and validates a new entity against the service it is added to.</summary>
    public static EntityDefinition ValidateEntity(EntityDefinition entity, ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(definition);

        var name = ServiceName.Normalize(entity.Name);
        if (ReservedEntityNames.Contains(name))
        {
            throw new StratumException($"'{name}' es un nombre reservado para entidades. Elige otro.");
        }

        if (!definition.Entities.Any(e => e.Name == name))
        {
            NameClashes.CheckModelName(name, "la entidad", definition.Service.Name);
        }

        var plural = string.IsNullOrWhiteSpace(entity.Plural) ? PropertyTypes.Pluralize(name) : ServiceName.Normalize(entity.Plural);
        if (plural == name)
        {
            throw new StratumException($"El plural de '{name}' no puede ser igual al singular.");
        }

        var clash = definition.Entities.FirstOrDefault(e =>
            e.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || e.Plural.Equals(plural, StringComparison.OrdinalIgnoreCase));
        if (clash is not null)
        {
            throw new StratumException($"Ya existe la entidad '{clash.Name}' ({clash.Plural}).");
        }

        if (entity.Properties.Count == 0)
        {
            throw new StratumException($"La entidad '{name}' necesita al menos una propiedad.");
        }

        // Re-parse through the same rules as --props (names, types, reserved, duplicates).
        // The options of a relation (1–1, on delete) aren't part of --props: they come from the entity as given.
        var spec = PropertyTypes.Spec(entity.Properties);
        // So are the validation rules (length, format, range…).
        var properties = PropertyTypes.Parse(spec, definition.EnumNames, definition.TypeNames).Select(p =>
            (p.References is not null && entity.Properties.FirstOrDefault(x => x.Name == p.Name) is { } given
                ? p with { Unique = given.Unique == true ? true : null, OnDelete = DeleteBehaviors.Normalize(given.OnDelete) is DeleteBehaviors.Restrict or null ? null : DeleteBehaviors.Normalize(given.OnDelete) }
                : p) with { Rules = entity.Properties.FirstOrDefault(x => x.Name == p.Name)?.Rules?.OrNull() }).ToList();
        return new EntityDefinition { Name = name, Plural = plural, Properties = properties, Layout = EntityDefinition.CurrentLayout };
    }

    public static string ResolveProvider(string? requested, PersistenceSettings? current)
    {
        if (requested is not null && !PersistenceSettings.Providers.Contains(requested))
        {
            throw new StratumException($"Base de datos '{requested}' no soportada. Opciones: {string.Join(", ", PersistenceSettings.Providers)}.");
        }

        if (current is null)
        {
            return requested ?? PersistenceSettings.Postgres;
        }

        if (requested is not null && requested != current.Provider)
        {
            throw new StratumException($"Este servicio ya usa '{current.Provider}'. No se puede cambiar de base de datos.");
        }

        return current.Provider;
    }

    /// <summary>Adds entities (already validated) to an existing service.</summary>
    public static ChangePlan AddEntities(string directory, ServiceDefinition current, IReadOnlyList<EntityDefinition> entities, string provider, GenerationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(entities);

        var updated = current with
        {
            Persistence = current.Persistence is { } persistence ? persistence with { Provider = provider } : PersistenceSettings.For(provider, current.Service.Name),
            Entities = [.. current.Entities, .. entities],
        };

        return Plan(directory, current, updated, options);
    }

    /// <summary>
    /// New properties for an existing entity. <paramref name="renames"/> says which new names are old
    /// properties renamed (so the migration keeps the data); every other missing property is removed.
    /// </summary>
    public static ServiceDefinition UpdateEntity(
        ServiceDefinition current,
        string entityName,
        IReadOnlyList<PropertyDefinition> properties,
        IReadOnlyList<PropertyRename>? renames = null,
        bool keepRelationOptions = true)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(properties);

        var entity = FindEntity(current, entityName);
        RequireEditable(entity);

        if (properties.Count == 0)
        {
            throw new StratumException($"La entidad '{entity.Name}' necesita al menos una propiedad.");
        }

        var spec = PropertyTypes.Spec(properties);
        var parsed = PropertyTypes.Parse(spec, current.EnumNames, current.TypeNames);

        var pending = (current.PendingRenames ?? []).ToList();
        foreach (var rename in renames ?? [])
        {
            var from = entity.Properties.FirstOrDefault(p => p.Name.Equals(rename.From, StringComparison.OrdinalIgnoreCase))?.Name
                ?? throw new StratumException($"No se puede renombrar '{rename.From}': no es una propiedad de {entity.Name}.");
            var to = parsed.FirstOrDefault(p => p.Name.Equals(rename.To, StringComparison.OrdinalIgnoreCase))?.Name
                ?? throw new StratumException($"Renombrado {from} → {rename.To}: falta la propiedad '{rename.To}' en la nueva lista.");

            if (parsed.Any(p => p.Name == from))
            {
                throw new StratumException($"Renombrado {from} → {to}: '{from}' sigue en la lista de propiedades.");
            }

            if (entity.Properties.Any(p => p.Name == to))
            {
                throw new StratumException($"Renombrado {from} → {to}: '{to}' ya existe en {entity.Name}.");
            }

            // Chain with a rename not yet migrated: A → B, then B → C, is A → C.
            var previous = pending.FirstOrDefault(r => r.Entity == entity.Name && r.To == from);
            if (previous is not null)
            {
                pending.Remove(previous);
                from = previous.From;
            }

            if (from != to)
            {
                pending.Add(new PropertyRename { Entity = entity.Name, From = from, To = to });
            }
        }

        // A renamed property that is now removed: the column is dropped anyway.
        pending.RemoveAll(r => r.Entity == entity.Name && !parsed.Any(p => p.Name == r.To));

        // --props doesn't carry the options of a relation (1–1, on delete): the ones given win (Studio, designer:
        // false / "restrict" to turn them off); otherwise a reference that stays keeps its own.
        // The validation rules too, as long as the type stays (a rule of a text means nothing for a number).
        parsed = [.. parsed.Select(p =>
        {
            var before = renames?.FirstOrDefault(r => r.To.Equals(p.Name, StringComparison.OrdinalIgnoreCase))?.From ?? p.Name;
            var givenAny = properties.FirstOrDefault(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
            var oldAny = entity.Properties.FirstOrDefault(o => o.Name.Equals(before, StringComparison.OrdinalIgnoreCase));
            var rules = keepRelationOptions ? givenAny?.Rules ?? (oldAny?.Type == p.Type && oldAny?.IsList == p.IsList ? oldAny.Rules : null) : givenAny?.Rules;
            p = p with { Rules = rules?.OrNull() };
            if (p.References is null)
            {
                return p;
            }

            var given = properties.FirstOrDefault(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase) && x.References == p.References);
            var old = entity.Properties.FirstOrDefault(o => o.Name.Equals(before, StringComparison.OrdinalIgnoreCase) && o.References == p.References);
            var unique = keepRelationOptions ? given?.Unique ?? old?.Unique : given?.Unique;
            var onDelete = DeleteBehaviors.Normalize(keepRelationOptions ? given?.OnDelete ?? old?.OnDelete : given?.OnDelete);
            if (onDelete == DeleteBehaviors.SetNull && !p.Nullable)
            {
                onDelete = null;   // no longer optional: back to the default
            }

            return p with { Unique = unique == true ? true : null, OnDelete = onDelete is null or DeleteBehaviors.Restrict ? null : onDelete };
        })];

        // The backoffice's settings follow the renames (its columns, labels... keep pointing at the same fields).
        var renamed = (renames ?? [])
            .Select(r => (From: entity.Properties.FirstOrDefault(p => p.Name.Equals(r.From, StringComparison.OrdinalIgnoreCase))?.Name, To: parsed.FirstOrDefault(p => p.Name.Equals(r.To, StringComparison.OrdinalIgnoreCase))?.Name))
            .Where(r => r.From is not null && r.To is not null)
            .GroupBy(r => r.From!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().To!, StringComparer.Ordinal);
        return current with
        {
            Entities = [.. current.Entities.Select(e => e == entity ? entity with
            {
                Properties = parsed,
                Backoffice = entity.Backoffice?.Renamed(renamed),
                Access = Permissions.Follow(entity.Access, renamed),
                Lifecycle = entity.Lifecycle is { } lifecycle && renamed.TryGetValue(lifecycle.Property, out var renamedState) ? lifecycle with { Property = renamedState } : entity.Lifecycle,
            } : e)],
            PendingRenames = pending.Count == 0 ? null : pending,
        };
    }

    /// <summary>Creates or replaces an enumeration. Removed values are returned so the caller can warn about stored data.</summary>
    public static ServiceDefinition SetEnum(ServiceDefinition current, string name, IReadOnlyList<string> values, out IReadOnlyList<string> removedValues)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(values);
        var normalized = ServiceName.Normalize(name);
        var existing = (current.Enums ?? []).FirstOrDefault(e => e.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        removedValues = existing is null ? [] : [.. existing.Values.Where(v => !values.Contains(v, StringComparer.Ordinal))];
        var updated = current with
        {
            Enums = [.. (current.Enums ?? []).Where(e => e != existing), new EnumDefinition { Name = existing?.Name ?? normalized, Values = values }],
        };
        ModelRules.Validate(updated);
        return updated;
    }

    public static ServiceDefinition RemoveEnum(ServiceDefinition current, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        var existing = (current.Enums ?? []).FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"No existe el enumerado '{name}'. Enumerados: {string.Join(", ", current.EnumNames.DefaultIfEmpty("ninguno"))}.");
        if (ModelRules.EnumUsages(current, existing.Name) is { Count: > 0 } usages)
        {
            throw new StratumException($"No se puede eliminar {existing.Name}: lo usan {string.Join(", ", usages)}. Cambia antes esas propiedades.");
        }

        var remaining = current.Enums!.Where(e => e != existing).ToList();
        return current with { Enums = remaining.Count == 0 ? null : remaining };
    }

    /// <summary>Adds an item type, or replaces the properties of an existing one ("stratum type add|update").</summary>
    /// <param name="keepRules">Fields without rules keep the ones they had (--props carries none).</param>
    /// <param name="valueObject">A value object ("stratum valueobject add|update"); null keeps what it was (a new one: an item type).</param>
    public static ServiceDefinition SetType(ServiceDefinition current, string name, IReadOnlyList<PropertyDefinition> properties, bool keepRules = true, bool? valueObject = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(properties);
        var normalized = ServiceName.Normalize(name);
        var existing = (current.Types ?? []).FirstOrDefault(t => t.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && valueObject is { } wanted && existing.IsValueObject != wanted)
        {
            throw new StratumException(existing.IsValueObject
                ? $"{existing.Name} es un value object: cámbialo con stratum valueobject update {existing.Name} --props \"...\"."
                : $"{existing.Name} es un tipo de elemento: cámbialo con stratum type update {existing.Name} --props \"...\" (o elige otro nombre para el value object).");
        }

        if (keepRules && existing is not null)
        {
            properties = [.. properties.Select(p => p.Rules is null && existing.Properties.FirstOrDefault(o => o.Name == p.Name && o.Type == p.Type) is { Rules: { } rules }
                ? p with { Rules = rules } : p)];
        }

        var type = new ItemTypeDefinition
        {
            Name = existing?.Name ?? normalized,
            Properties = properties,
            ValueObject = (valueObject ?? existing?.IsValueObject) == true ? true : null,
        };
        var updated = current with
        {
            Types = existing is null ? [.. current.Types ?? [], type] : [.. current.Types!.Select(t => t == existing ? type : t)],
        };
        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>
    /// Sets (or, with null, removes) the validation rules of a property of an entity or a field of an item type
    /// ("stratum rule set Customer.Email --format email").
    /// </summary>
    public static ServiceDefinition SetRules(ServiceDefinition current, string owner, string property, PropertyRules? rules)
    {
        ArgumentNullException.ThrowIfNull(current);
        rules = rules?.OrNull();
        if (rules?.Requires is { } requires)
        {
            rules = rules with { Requires = ReferenceRequirement.Normalize(requires) };
        }

        PropertyDefinition Apply(PropertyDefinition p) => p with { Rules = rules };

        ServiceDefinition updated;
        if (current.Entities.FirstOrDefault(e => e.Name.Equals(owner, StringComparison.OrdinalIgnoreCase)) is { } entity)
        {
            RequireEditable(entity);
            var target = entity.Properties.FirstOrDefault(p => p.Name.Equals(property, StringComparison.OrdinalIgnoreCase))
                ?? throw new StratumException($"{entity.Name} no tiene la propiedad '{property}'. Propiedades: {string.Join(", ", entity.Properties.Select(p => p.Name))}.");
            updated = current with
            {
                Entities = [.. current.Entities.Select(e => e != entity ? e
                    : e with { Properties = [.. e.Properties.Select(p => p == target ? Apply(p) : p)] })],
            };
        }
        else if ((current.Types ?? []).FirstOrDefault(t => t.Name.Equals(owner, StringComparison.OrdinalIgnoreCase)) is { } type)
        {
            var target = type.Properties.FirstOrDefault(p => p.Name.Equals(property, StringComparison.OrdinalIgnoreCase))
                ?? throw new StratumException($"{type.Name} no tiene el campo '{property}'. Campos: {string.Join(", ", type.Properties.Select(p => p.Name))}.");
            updated = current with
            {
                Types = [.. current.Types!.Select(t => t != type ? t
                    : t with { Properties = [.. t.Properties.Select(p => p == target ? Apply(p) : p)] })],
            };
        }
        else
        {
            throw new StratumException($"No existe la entidad ni el tipo de elemento '{owner}'.");
        }

        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>
    /// "ProductId:guid, Quantity:int, UnitPrice:Money" → properties of an item type: basic types, enumerations and (in an
    /// item type, not in a value object) value objects. The model rules say which of the service's types fit where.
    /// </summary>
    public static IReadOnlyList<PropertyDefinition> ParseTypeProperties(ServiceDefinition current, string spec)
    {
        ArgumentNullException.ThrowIfNull(current);
        return PropertyTypes.Parse(spec, current.EnumNames, current.TypeNames);
    }

    public static ServiceDefinition RemoveType(ServiceDefinition current, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        var existing = (current.Types ?? []).FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"No existe el tipo '{name}'. Tipos: {string.Join(", ", current.TypeNames.DefaultIfEmpty("ninguno"))}.");
        if (ModelRules.TypeUsages(current, existing.Name) is { Count: > 0 } usages)
        {
            throw new StratumException($"No se puede eliminar {existing.Name}: lo usan {string.Join(", ", usages)}. Cambia antes esas propiedades.");
        }

        var remaining = current.Types!.Where(t => t != existing).ToList();
        return current with { Types = remaining.Count == 0 ? null : remaining };
    }

    public static ServiceDefinition AddOperation(ServiceDefinition current, string entityName, EntityOperation operation)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(operation);
        var entity = FindEntity(current, entityName);
        RequireEditable(entity);

        // Adding again the same operation (a design applied twice) changes nothing; one with that name but different,
        // is said as such (not as a clash of events further down).
        if ((entity.Operations ?? []).FirstOrDefault(o => o.Name.Equals(operation.Name, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            static string Signature(EntityOperation o) =>
                $"{o.Event}|{o.Publishes}|{string.Join(",", o.Parameters.Select(p => $"{p.Name}:{p.Type}"))}";
            if (string.Equals(Signature(existing), Signature(operation), StringComparison.Ordinal))
            {
                return current;
            }

            static string Describe(EntityOperation o) =>
                $"evento {o.Event}{(o.Publishes ? ", publicada" : string.Empty)}{(o.Parameters.Count > 0 ? ", parámetros " + string.Join(", ", o.Parameters.Select(p => $"{p.Name}:{p.Type}")) : string.Empty)}";
            throw new StratumException($"{entity.Name} ya tiene la operación {existing.Name} ({Describe(existing)}), distinta de la que pides ({Describe(operation)}). "
                + $"Cámbiala en el Studio o quítala antes (stratum entity operation remove {entity.Name} {existing.Name}); para publicarla, stratum entity operation publish {entity.Name} {existing.Name}.");
        }

        var updated = current with
        {
            Entities = [.. current.Entities.Select(e => e == entity ? e with { Operations = [.. e.Operations ?? [], operation] } : e)],
        };
        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>Replaces the operations of an entity (Studio): validated with the rest of the model in Plan.</summary>
    public static ServiceDefinition SetOperations(ServiceDefinition current, string entityName, IReadOnlyList<EntityOperation>? operations)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        // A transition of an operation that is no longer there goes with it.
        var names = (operations ?? []).Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        return current with
        {
            Entities = [.. current.Entities.Select(e => e == entity ? e with
            {
                Operations = operations is { Count: > 0 } ? operations : null,
                Access = Permissions.Follow(e.Access, operations: names),
                Lifecycle = e.Lifecycle is { } lifecycle ? lifecycle with { Transitions = [.. lifecycle.Transitions.Where(t => names.Contains(t.Operation))] } : null,
            } : e)],
        };
    }

    /// <summary>Publishes (or stops publishing) an operation as an integration event of its own (OrderShipped).</summary>
    public static ServiceDefinition PublishOperation(ServiceDefinition current, string entityName, string operationName, bool publish)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        var operation = (entity.Operations ?? []).FirstOrDefault(o => o.Name.Equals(operationName, StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"{entity.Name} no tiene la operación '{operationName}'. Operaciones: {string.Join(", ", (entity.Operations ?? []).Select(o => o.Name).DefaultIfEmpty("ninguna"))}.");
        var updated = current with
        {
            Entities = [.. current.Entities.Select(e => e != entity ? e : e with
            {
                Operations = [.. e.Operations!.Select(o => o == operation ? o with { Publish = publish ? true : null } : o)],
            })],
        };
        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>Turns the history of an entity's changes on or off ("stratum entity audit").</summary>
    public static ServiceDefinition SetAudit(ServiceDefinition current, string entityName, bool audit)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        return current with { Entities = [.. current.Entities.Select(e => e == entity ? e with { Audit = audit ? true : null } : e)] };
    }

    /// <summary>Sets (or, with null, removes) the lifecycle of an entity ("stratum entity lifecycle").</summary>
    public static ServiceDefinition SetLifecycle(ServiceDefinition current, string entityName, LifecycleDefinition? lifecycle)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        var updated = current with { Entities = [.. current.Entities.Select(e => e == entity ? e with { Lifecycle = lifecycle } : e)] };
        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>
    /// A transition as people write it: "Confirm: Draft -> Confirmed", "Cancel: Draft, Confirmed -> Cancelled" (also →).
    /// </summary>
    public static LifecycleTransition ParseTransition(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var arrow = text.Replace("→", "->", StringComparison.Ordinal);
        var to = arrow.LastIndexOf("->", StringComparison.Ordinal);
        if (colon <= 0 || to < 0 || to < colon)
        {
            throw new StratumException($"'{text}': una transición se escribe «Operación: Origen, Origen -> Destino» (Confirm: Draft -> Confirmed).");
        }

        static string[] Names(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new LifecycleTransition
        {
            Operation = arrow[..colon].Trim(),
            From = Names(arrow[(colon + 1)..to]),
            To = arrow[(to + 2)..].Trim(),
        };
    }

    public static ServiceDefinition RemoveOperation(ServiceDefinition current, string entityName, string operationName)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        var operation = (entity.Operations ?? []).FirstOrDefault(o => o.Name.Equals(operationName, StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"{entity.Name} no tiene la operación '{operationName}'. Operaciones: {string.Join(", ", (entity.Operations ?? []).Select(o => o.Name).DefaultIfEmpty("ninguna"))}.");
        if (Flows.UsingOperation(current, entity.Name, operation.Name).Select(p => p.Name).ToList() is { Count: > 0 } processes)
        {
            throw new StratumException($"No se puede quitar {entity.Name}.{operation.Name}: la usa el proceso {string.Join(", ", processes)}. Cámbialo antes (stratum process set), o quítalo (stratum process remove).");
        }

        var remaining = entity.Operations!.Where(o => o != operation).ToList();
        return current with
        {
            Entities = [.. current.Entities.Select(e => e == entity ? e with
            {
                Operations = remaining.Count == 0 ? null : remaining,
                Access = Permissions.Follow(e.Access, operations: remaining.Select(o => o.Name).ToHashSet(StringComparer.Ordinal)),
                Lifecycle = e.Lifecycle is { } lifecycle ? lifecycle with { Transitions = [.. lifecycle.Transitions.Where(t => t.Operation != operation.Name)] } : null,
            } : e)],
        };
    }

    public static ServiceDefinition RemoveEntity(ServiceDefinition current, string entityName)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        if (ModelRules.Dependents(current, entity.Name) is { Count: > 0 } dependents)
        {
            throw new StratumException($"No se puede eliminar {entity.Name}: la usan {string.Join(", ", dependents.Select(d => $"{d.Entity.Name}.{d.Property.Name}"))}. Quita antes esas referencias.");
        }

        foreach (var process in (current.Processes ?? []).Where(p => p.Entity == entity.Name).ToList())
        {
            current = Flows.Remove(current, process.Name);
        }

        var pending = (current.PendingRenames ?? []).Where(r => r.Entity != entity.Name).ToList();

        // Persistence stays: the database (and its migrations) still exist.
        return current with
        {
            Entities = [.. current.Entities.Where(e => e != entity)],
            PendingRenames = pending.Count == 0 ? null : pending,
        };
    }

    /// <summary>An entity created before Stratum 0.10 moves to the editable layout (*.g.cs + partial classes).</summary>
    public static ServiceDefinition ConvertEntity(ServiceDefinition current, string entityName)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        if (entity.IsEditable)
        {
            throw new StratumException($"La entidad '{entity.Name}' ya tiene el formato editable.");
        }

        return current with
        {
            Entities = [.. current.Entities.Select(e => e == entity ? e with { Layout = EntityDefinition.CurrentLayout } : e)],
        };
    }

    /// <summary>True when Program.cs delegates to the generated StratumWiring.g.cs (services from Stratum 0.12 on, or converted).</summary>
    public static bool UsesStratumWiring(string directory, ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var program = Path.Combine(directory, "src", $"{definition.Service.Name}.Api", "Program.cs");
        return File.Exists(program) && File.ReadAllText(program).Contains("AddStratumWiring()", StringComparison.Ordinal);
    }

    /// <summary>Turns features on or off in an existing service (the wiring lives in StratumWiring.g.cs).</summary>
    public static ServiceDefinition SetFeatures(string directory, ServiceDefinition current, FeatureSet features)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(features);

        if (features != current.Features && !UsesStratumWiring(directory, current))
        {
            throw new StratumException(
                $"src/{current.Service.Name}.Api/Program.cs es de una versión de Stratum anterior a la 0.12 y configura las features a mano, " +
                "así que Stratum no puede activarlas ni desactivarlas sin pisarlo. Pásalo a StratumWiring.g.cs primero " +
                "(stratum feature convert --dry-run, o desde el Studio); Stratum te enseñará el cambio antes de escribir nada.");
        }

        return current with { Features = features };
    }

    /// <summary>Turns messaging on (with a broker) or off (<paramref name="broker"/> null). Lives in StratumWiring.g.cs, like the features.</summary>
    public static ServiceDefinition SetMessaging(string directory, ServiceDefinition current, string? broker)
    {
        ArgumentNullException.ThrowIfNull(current);
        var messaging = broker is null ? null : new MessagingSettings { Broker = MessagingSettings.Validate(broker) };
        if (messaging == current.Messaging)
        {
            return current;
        }

        if (!UsesStratumWiring(directory, current))
        {
            throw new StratumException(
                $"src/{current.Service.Name}.Api/Program.cs es de una versión de Stratum anterior a la 0.12: pásalo a StratumWiring.g.cs " +
                "primero (stratum feature convert --dry-run, o desde el Studio) para que Stratum pueda configurar la mensajería.");
        }

        return current with { Messaging = messaging };
    }

    /// <summary>
    /// Turns messaging on when something needs it (publishing or listening to events), instead of failing: with
    /// <paramref name="broker"/>, else the one most services of the system use, else Kafka. Null note when it was on.
    /// </summary>
    public static ServiceDefinition EnsureMessaging(string directory, ServiceDefinition current, string? broker, out string? note)
    {
        ArgumentNullException.ThrowIfNull(current);
        note = null;
        if (current.Messaging is not null)
        {
            return current;
        }

        var chosen = broker ?? SystemBroker(directory) ?? MessagingSettings.Kafka;
        note = $"Mensajería activada en {current.Service.Name} con {chosen} (outbox e inbox): hace falta para publicar o escuchar eventos. Necesita una migración nueva.";
        return SetMessaging(directory, current, chosen);
    }

    /// <summary>The broker most services next to this one use (its system), if any.</summary>
    public static string? SystemBroker(string serviceDirectory)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(serviceDirectory));
        if (parent is null || !Directory.Exists(parent))
        {
            return null;
        }

        try
        {
            return EventMapEditor.SystemBroker(AspireGenerator.Discover(parent, maxDepth: 2).Select(s => s.Definition));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or StratumException)
        {
            return null;
        }
    }

    /// <summary>
    /// Publishes (or stops publishing) one event of an entity: Created / Updated / Deleted, or the event of an
    /// operation (Shipped). The other events of the entity stay as they were. Messaging must be on to publish.
    /// </summary>
    public static ServiceDefinition SetPublishedEvent(ServiceDefinition current, string entityName, string eventName, bool publish)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        if (IntegrationEvents.Possible(current, entity).FirstOrDefault(e => e.Name.Equals(eventName, StringComparison.OrdinalIgnoreCase)) is not { } possible)
        {
            throw new StratumException($"{entity.Name} no tiene un evento '{eventName}'. Puede publicar: {string.Join(", ", IntegrationEvents.Possible(current, entity).Select(e => e.Name))}.");
        }

        if (possible.Operation is { } operation)
        {
            return PublishOperation(current, entity.Name, operation.Name, publish);
        }

        if (publish && current.Messaging is null)
        {
            throw new StratumException($"{current.Service.Name} no tiene mensajería: actívala antes de publicar {entity.Name}{possible.Name}.");
        }

        var set = Subscription.Events.Where(entity.PublishesEvent).ToHashSet(StringComparer.Ordinal);
        if (publish)
        {
            set.Add(possible.Name);
        }
        else
        {
            set.Remove(possible.Name);
        }

        var updated = entity with
        {
            PublishEvents = set.Count == 0 ? null : true,
            PublishedEvents = set.Count is 0 or 3 ? null : [.. Subscription.Events.Where(set.Contains)],
        };
        return current with { Entities = [.. current.Entities.Select(e => e == entity ? updated : e)] };
    }

    /// <summary>Publish (or stop publishing) the Created/Updated/Deleted integration events of an entity.</summary>
    public static ServiceDefinition SetPublishEvents(ServiceDefinition current, string entityName, bool publish)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = FindEntity(current, entityName);
        RequireEditable(entity);

        if (publish && current.Messaging is null)
        {
            throw new StratumException(
                "Para publicar eventos el servicio necesita mensajería. Actívala antes: stratum messaging on --broker kafka");
        }

        return current with
        {
            Entities = [.. current.Entities.Select(e => e == entity ? e with { PublishEvents = publish ? true : null, PublishedEvents = null } : e)],
        };
    }

    /// <summary>The subscription to one event of <paramref name="publisher"/>, with the event's current data.</summary>
    public static Subscription SubscriptionTo(ServiceDefinition publisher, string entityName, string eventName)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        var entity = FindEntity(publisher, entityName);
        var events = IntegrationEvents.Of(publisher, entity);
        var published = events.FirstOrDefault(e => e.Name.Equals(eventName?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (published is null)
        {
            if (events.Count == 0)
            {
                throw new StratumException(
                    $"{publisher.Service.Name} no publica eventos de {entity.Name}. Actívalo en ese servicio: " +
                    $"stratum events on {entity.Name} (y stratum messaging on si no tiene mensajería), o publica una operación (--publish).");
            }

            throw new StratumException($"{publisher.Service.Name} no publica {entity.Name}{eventName}. Publica: {string.Join(", ", events.Select(e => e.Name))}.");
        }

        return new Subscription
        {
            Service = publisher.Service.Name,
            Entity = entity.Name,
            Event = published.Name,
            Properties = IntegrationEvents.Payload(publisher, published),
        };
    }

    public static ServiceDefinition Subscribe(ServiceDefinition current, Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(subscription);

        if (current.Messaging is null)
        {
            throw new StratumException($"{current.Service.Name} necesita mensajería para escuchar eventos: stratum messaging on --broker kafka");
        }

        var existing = current.Subscriptions ?? [];
        if (existing.FirstOrDefault(subscription.Matches) is { } already)
        {
            // A replica listened already, without a handler of yours: now you get one too.
            return already.HasHandler || !subscription.HasHandler
                ? current
                : current with { Subscriptions = [.. existing.Select(s => s == already ? s with { Handler = null } : s)] };
        }

        return current with { Subscriptions = [.. existing, subscription] };
    }

    public static ServiceDefinition Unsubscribe(ServiceDefinition current, string service, string entity, string eventName)
    {
        ArgumentNullException.ThrowIfNull(current);
        var existing = current.Subscriptions ?? [];
        bool Same(Subscription s) => s.Service.Equals(service, StringComparison.OrdinalIgnoreCase)
                                     && s.Entity.Equals(entity, StringComparison.OrdinalIgnoreCase)
                                     && s.Event.Equals(eventName, StringComparison.OrdinalIgnoreCase);
        if (!existing.Any(Same))
        {
            throw new StratumException($"{current.Service.Name} no escucha {service} {entity}{eventName}.");
        }

        // A replica still needs the event (Created, Updated or Deleted): only your handler goes. Any other event (an
        // operation's: Confirmed, Expired...) the replica doesn't read, so the subscription goes (before 0.81 it stayed).
        // A process waits for it: the same.
        if (existing.Any(s => Same(s) && Flows.Uses(current, s))
            || Subscription.Events.Contains(eventName, StringComparer.OrdinalIgnoreCase)
            && (current.Replicas ?? []).Any(r => r.Service.Equals(service, StringComparison.OrdinalIgnoreCase) && r.Entity.Equals(entity, StringComparison.OrdinalIgnoreCase)))
        {
            return current with { Subscriptions = [.. existing.Select(s => Same(s) ? s with { Handler = false } : s)] };
        }

        var remaining = existing.Where(s => !Same(s)).ToList();
        return current with { Subscriptions = remaining.Count == 0 ? null : remaining };
    }

    /// <summary>Subscriptions whose copied contract no longer matches the publisher (or that it no longer publishes).</summary>
    public static IReadOnlyList<(Subscription Subscription, Subscription? Current, string Problem)> CheckSubscriptions(
        ServiceDefinition consumer, IEnumerable<ServiceDefinition> services)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var all = services.ToList();
        var result = new List<(Subscription, Subscription?, string)>();
        foreach (var subscription in consumer.Subscriptions ?? [])
        {
            var publisher = all.FirstOrDefault(s => s.Service.Name == subscription.Service);
            if (publisher is null)
            {
                continue;   // not in this workspace: nothing to compare with
            }

            try
            {
                var latest = SubscriptionTo(publisher, subscription.Entity, subscription.Event);
                if (!SameProperties(latest.Properties, subscription.Properties))
                {
                    result.Add((subscription, latest, ContractChanges.SameOnTheWire(latest.Properties, subscription.Properties)
                        ? $"copia anticuada de {subscription.EventClass}: lo que llega es igual, solo cambian las reglas o los ejemplos para los tests"
                        : $"{subscription.Service} ha cambiado los datos de {subscription.EventClass}"));
                }
            }
            catch (StratumException ex)
            {
                result.Add((subscription, null, ex.Message));
            }
        }

        return result;
    }

    /// <summary>Copies again the contracts of the subscriptions from their publishers.</summary>
    /// <param name="prune">Also drop subscriptions to events their publisher no longer publishes (entity removed, events off).</param>
    public static ServiceDefinition SyncSubscriptions(ServiceDefinition consumer, IEnumerable<ServiceDefinition> services, bool prune = false)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var all = services.ToList();
        consumer = Replicas.WithRoutes(consumer, all);
        var checks = CheckSubscriptions(consumer, all);
        var updates = checks.Where(c => c.Current is not null).ToList();
        var gone = prune ? checks.Where(c => c.Current is null).Select(c => c.Subscription).ToHashSet() : [];
        if (updates.Count == 0 && gone.Count == 0)
        {
            return consumer;
        }

        var remaining = (consumer.Subscriptions ?? [])
            .Where(s => !gone.Contains(s))
            .Select(s => updates.FirstOrDefault(u => u.Subscription == s).Current is { } latest ? latest with { Handler = s.Handler } : s)
            .ToList();
        return Flows.Follow(Replicas.Refresh(consumer with { Subscriptions = remaining.Count == 0 ? null : remaining }));
    }

    internal static bool SameProperties(IReadOnlyList<PropertyDefinition>? a, IReadOnlyList<PropertyDefinition>? b) =>
        a is null || b is null ? a is null && b is null
            : a.Count == b.Count && a.Zip(b).All(p => p.First with { Fields = null } == p.Second with { Fields = null } && SameProperties(p.First.Fields, p.Second.Fields));

    /// <summary>
    /// Rewrites a Program.cs from before Stratum 0.12 so it delegates to StratumWiring.g.cs. The user's own lines must be
    /// added back (the plan shows the previous file).
    /// </summary>
    public static ChangePlan ConvertWiring(string directory, ServiceDefinition current, GenerationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (UsesStratumWiring(directory, current))
        {
            throw new StratumException("Program.cs ya usa StratumWiring: las features se pueden cambiar con 'stratum feature on|off'.");
        }

        var service = current.Service.Name;
        var files = ServiceGenerator.Generate(current, options);
        var changes = new List<FileChange>();
        foreach (var relative in new[] { $"src/{service}.Api/Program.cs", $"src/{service}.Api/StratumWiring.g.cs" })
        {
            var file = files.First(f => f.Path == relative);
            var target = Path.Combine(directory, relative);
            var previous = File.Exists(target) ? File.ReadAllText(target) : null;
            if (previous is null || !Same(previous, file.Content))
            {
                var kind = previous is null ? ChangeKind.Create : relative.EndsWith(".g.cs", StringComparison.Ordinal) ? ChangeKind.Regenerate : ChangeKind.Replace;
                changes.Add(new FileChange(relative, kind, file.Content, previous));
            }
        }

        return new ChangePlan(directory, changes,
        [
            "Program.cs pasa a llamar a builder.AddStratumWiring() y app.UseStratumWiring(). Si habías añadido servicios o middleware " +
            "propios, vuelve a ponerlos (después de AddStratumWiring y de UseStratumWiring): el diff muestra tu versión anterior.",
        ]);
    }

    public static EntityDefinition FindEntity(ServiceDefinition definition, string name)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.Entities.FirstOrDefault(e => e.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException(
                $"No existe la entidad '{name}'. Entidades: {(definition.Entities.Count == 0 ? "(ninguna)" : string.Join(", ", definition.Entities.Select(e => e.Name)))}.");
    }

    internal static void RequireEditable(EntityDefinition entity)
    {
        if (!entity.IsEditable)
        {
            throw new StratumException(
                $"La entidad '{entity.Name}' se creó con una versión de Stratum anterior a la 0.10: su código es tuyo y Stratum no puede " +
                $"cambiarla sin pisarlo. Conviértela primero al formato editable (stratum entity convert {entity.Name}, o desde el Studio); " +
                "Stratum te enseñará qué archivos cambia antes de escribir nada.");
        }
    }

    /// <summary>
    /// Everything Stratum has to write, replace or delete to go from <paramref name="current"/> to
    /// <paramref name="updated"/> (the stratum.json on disk and the one designed in the CLI or Studio).
    /// </summary>
    /// <remarks>
    /// Rules: *.g.cs are always rewritten (with a warning if edited by hand). Any other file Stratum generated is
    /// updated or deleted only while it is exactly as Stratum left it; once the user changed it, Stratum reports instead.
    /// Project files get missing items added and the items of disabled features removed.
    /// </remarks>
    /// <param name="deleteOwnFiles">Also delete the user's (modified) files of removed entities.</param>
    /// <summary>
    /// The services next to this one (its system: the folder that holds it, as "stratum aspire" sees it), to warn the
    /// ones that listen to its events. Empty when it can't be read.
    /// </summary>
    public static IReadOnlyList<ServiceDefinition> SystemAround(string directory)
    {
        try
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(directory));
            return parent is null ? [] : [.. AspireGenerator.Discover(parent, 3).Select(s => s.Definition)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StratumException)
        {
            return [];
        }
    }

    public static ChangePlan Plan(string directory, ServiceDefinition current, ServiceDefinition updated, GenerationOptions? options = null, bool deleteOwnFiles = false,
        IEnumerable<ServiceDefinition>? system = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(updated);
        updated = Replicas.LinkReferences(updated);   // references to replicas, as stratum.json keeps them (replicaOf)
        ModelRules.Validate(updated);
        CheckNewNames(current, updated);

        var files = ServiceGenerator.Generate(updated, options);
        var newPaths = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var oldFiles = ServiceGenerator.Generate(current, options).ToDictionary(f => f.Path, f => f.Content, StringComparer.Ordinal);
        var service = current.Service.Name;
        var changes = new List<FileChange>();
        var warnings = new List<string>();
        var handled = new HashSet<string>(StringComparer.Ordinal);
        var ownLeft = new List<string>();
        var modifiedLeft = new List<string>();
        var obsoleteLeft = new List<string>();

        string[] projectFiles =
        [
            "Directory.Packages.props",
            $"src/{service}.Api/{service}.Api.csproj",
            $"src/{service}.Infrastructure/{service}.Infrastructure.csproj",
            $"src/{service}.Application/{service}.Application.csproj",
            $"src/{service}.Domain/{service}.Domain.csproj",
            $"tests/{service}.Api.Tests/{service}.Api.Tests.csproj",
        ];
        var appSettingsDevelopment = $"src/{service}.Api/appsettings.Development.json";
        var merged = new HashSet<string>([.. projectFiles, appSettingsDevelopment, ServiceGenerator.DefinitionFileName], StringComparer.Ordinal);

        // 1. Entities converted to the editable layout: their old files are replaced or deleted (the user asked for it).
        foreach (var entity in updated.Entities.Where(e => e.IsEditable))
        {
            if (current.Entities.FirstOrDefault(e => e.Name == entity.Name) is not { IsEditable: false } legacy)
            {
                continue;
            }

            var entityFiles = ServiceGenerator.GenerateEntity(updated, entity, options).ToDictionary(f => f.Path, StringComparer.Ordinal);
            foreach (var path in ServiceGenerator.LegacyEntityPaths(current, legacy))
            {
                if (Read(path) is not { } previous)
                {
                    continue;
                }

                handled.Add(path);
                if (!entityFiles.TryGetValue(path, out var file))
                {
                    changes.Add(new FileChange(path, ChangeKind.Delete, string.Empty, previous));
                }
                else if (!KeptOnConversion(path))
                {
                    changes.Add(new FileChange(path, ChangeKind.Replace, file.Content, previous));
                }
            }
        }

        // 2. Generated files.
        foreach (var file in files)
        {
            var previous = Read(file.Path);
            if (handled.Contains(file.Path) || file.Path == ServiceGenerator.DefinitionFileName || (merged.Contains(file.Path) && previous is not null))
            {
                continue;
            }

            oldFiles.TryGetValue(file.Path, out var oldRender);

            if (file.Path.EndsWith(".g.cs", StringComparison.Ordinal))
            {
                if (previous is null || !Same(previous, file.Content))
                {
                    var edited = previous is not null && GeneratedFileHash.IsHandEdited(previous);
                    changes.Add(new FileChange(file.Path, previous is null ? ChangeKind.Create : ChangeKind.Regenerate, file.Content, previous) { HandEdited = edited });
                }
            }
            else if (previous is null)
            {
                // New in this generation (new entity, feature turned on). A file the user deleted on purpose
                // (e.g. an event handler) was already in the previous generation, so it is not brought back.
                if (oldRender is null)
                {
                    changes.Add(new FileChange(file.Path, ChangeKind.Create, file.Content, null));
                }
            }
            else if (oldRender is not null && !Same(oldRender, file.Content))
            {
                // The change affects this file (e.g. appsettings.json when auth is turned on).
                if (Same(previous, oldRender))
                {
                    changes.Add(new FileChange(file.Path, ChangeKind.Regenerate, file.Content, previous));
                }
                else if (file.Path != "README.md")
                {
                    modifiedLeft.Add(file.Path);
                }
            }
        }

        if (current.Features.Auth != updated.Features.Auth && updated.Features.Tests)
        {
            AuthInOwnTests(updated.Features.Auth);
        }

        // 3. Files no longer generated (removed entities, features turned off).
        foreach (var (path, oldRender) in oldFiles.Where(f => !newPaths.Contains(f.Key) && f.Key != ServiceGenerator.DefinitionFileName).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (Read(path) is not { } previous)
            {
                continue;
            }

            if (path.EndsWith(".g.cs", StringComparison.Ordinal) || Same(previous, oldRender))
            {
                // Generated, or exactly as Stratum left it: nothing of the user's is lost.
                changes.Add(new FileChange(path, ChangeKind.Delete, string.Empty, previous) { IsUnchangedDelete = true });
            }
            else if (IsCreateOnce(path, service))
            {
                DeleteOwn(path, previous);
            }
            else
            {
                obsoleteLeft.Add(path);
            }
        }

        foreach (var legacy in current.Entities.Where(e => !e.IsEditable && !updated.Entities.Any(u => u.Name == e.Name)))
        {
            foreach (var path in ServiceGenerator.LegacyEntityPaths(current, legacy))
            {
                if (Read(path) is { } previous)
                {
                    DeleteOwn(path, previous);
                }
            }
        }

        if (ownLeft.Count > 0)
        {
            warnings.Add(
                "Estos archivos tuyos son de entidades eliminadas y los has modificado, así que Stratum no los borra: probablemente ya no compilen. " +
                "Bórralos tú o marca \"borrar también mis archivos\":\n" + string.Join("\n", ownLeft.Select(p => "      " + p)));
        }

        if (modifiedLeft.Count > 0)
        {
            warnings.Add(
                "Estos archivos cambiarían con este cambio, pero los has modificado y Stratum no los pisa. Revisa a mano lo que necesitan " +
                "(la vista previa muestra cómo los generaría Stratum):\n" + string.Join("\n", modifiedLeft.Select(p => "      " + p)));
        }

        if (obsoleteLeft.Count > 0)
        {
            warnings.Add(
                "Estos archivos ya no hacen falta, pero los has modificado y Stratum no los borra. Bórralos tú si ya no los usas:\n" +
                string.Join("\n", obsoleteLeft.Select(p => "      " + p)));
        }

        // 4. Project files: missing items added, items of what was turned off removed. appsettings: connection strings.
        var packagesUpgraded = false;
        foreach (var projectFile in projectFiles)
        {
            if (Read(projectFile) is not { } previous)
            {
                continue;
            }

            var rendered = files.FirstOrDefault(f => f.Path == projectFile)?.Content;
            if (rendered is null)
            {
                // The whole project is gone (e.g. tests turned off) and handled as a deleted file above.
                continue;
            }

            var renamedPrevious = ProjectFileMerger.RenameStratumPackages(previous) ?? previous;   // Stratum.* → StratumKit.*
            var text = oldFiles.TryGetValue(projectFile, out var oldRender)
                ? ProjectFileMerger.RemoveItems(renamedPrevious, oldRender, rendered) ?? renamedPrevious
                : renamedPrevious;
            text = ProjectFileMerger.MergeItems(text, rendered) ?? text;
            if (Path.GetFileName(projectFile) == ServiceUpgrader.PackagesFileName
                && ProjectFileMerger.AlignStratumVersions(text, StratumInfo.Version) is { } aligned)
            {
                text = aligned;
                packagesUpgraded = true;
            }

            if (text != previous)
            {
                changes.Add(new FileChange(projectFile, ChangeKind.Merge, text, previous));
            }
        }

        // nuget.config from before 0.36.1: its local source maps Stratum.*, the packages are StratumKit.* now.
        if (Read("nuget.config") is { } nugetConfig && ProjectFileMerger.RenameStratumPackages(nugetConfig) is { } renamedConfig
            && !changes.Any(c => c.Path == "nuget.config"))
        {
            changes.Add(new FileChange("nuget.config", ChangeKind.Merge, renamedConfig, nugetConfig));
        }

        if (files.FirstOrDefault(f => f.Path == appSettingsDevelopment) is { } settings
            && Read(appSettingsDevelopment) is { } settingsPrevious
            && ProjectFileMerger.MergeConnectionStrings(settingsPrevious, settings.Content) is { } settingsMerged)
        {
            changes.Add(new FileChange(appSettingsDevelopment, ChangeKind.Merge, settingsMerged, settingsPrevious));
        }

        // 5. stratum.json. stratumVersion follows the Stratum.* packages: it only changes when they were brought to this
        //    version above (the generated code goes with its packages; the plan shows Directory.Packages.props).
        //    (Renames wait there for the migration that does them: MongoDB has none, the plan says the command.)
        var definition = ServiceGenerator.Serialize(updated with
        {
            StratumVersion = packagesUpgraded ? StratumInfo.Version : current.StratumVersion,
            PendingRenames = updated.UsesMongo ? null : updated.PendingRenames,
        });
        var definitionPrevious = Read(ServiceGenerator.DefinitionFileName);
        if (definitionPrevious is null || !Same(definition, definitionPrevious) || changes.Count > 0)
        {
            changes.Add(new FileChange(ServiceGenerator.DefinitionFileName, ChangeKind.Regenerate, definition, definitionPrevious));
        }

        // 6. The documentation (docs/), once the service has it: the specification follows the model, and the new
        //    operations and subscriptions get their user story.
        if (SpecGenerator.HasDocs(directory))
        {
            changes.AddRange(SpecGenerator.Changes(directory, SpecGenerator.ForService(directory, updated)));
        }

        var handEdited = changes.Where(c => c.HandEdited).Select(c => c.Path).ToList();
        if (handEdited.Count > 0)
        {
            warnings.Add(
                "Has editado a mano estos archivos generados; al aplicar se pierden esos cambios. Pásalos a la clase partial " +
                "(el archivo sin .g), o a las plantillas del equipo si son para todos los servicios:\n" +
                string.Join("\n", handEdited.Select(p => "      " + p)));
        }

        // Optimistic concurrency (0.73): the entities get their row version. A service that already has migrations
        // needs one more (EF 9+ doesn't migrate with pending model changes).
        if (changes.Any(c => c.Path.EndsWith("Configuration.g.cs", StringComparison.Ordinal) && c.Previous is { } before
                             && !before.Contains("IsRowVersion()", StringComparison.Ordinal) && c.Content.Contains("IsRowVersion()", StringComparison.Ordinal))
            && Path.Combine(directory, MigrationReviewer.MigrationsProject(updated), "Migrations") is var migrations
            && Directory.Exists(migrations) && Directory.EnumerateFiles(migrations, "*ModelSnapshot.cs").Any())
        {
            warnings.Add(
                "Concurrencia optimista (0.73): sus entidades tienen ahora versión de fila (RowVersion, el ETag de la API). Crea una migración " +
                (updated.Persistence?.Provider == PersistenceSettings.SqlServer
                    ? "(añade la columna rowversion a sus tablas)."
                    : "(en PostgreSQL es la columna de sistema xmin: la migración no cambia la base de datos, pero EF la necesita para arrancar)."));
        }

        // History (0.76): the first audited entity brings the audit_entries table, which needs its migration.
        if (!ServiceGenerator.Conditions(current)("audit") && ServiceGenerator.Conditions(updated)("audit")
            && Path.Combine(directory, MigrationReviewer.MigrationsProject(updated), "Migrations") is var auditMigrations
            && Directory.Exists(auditMigrations) && Directory.EnumerateFiles(auditMigrations, "*ModelSnapshot.cs").Any())
        {
            warnings.Add("Historial de cambios: crea una migración (añade la tabla audit_entries) antes de arrancar el servicio.");
        }

        // Processes (1.6): the first one brings msg_processes; and what can surprise of the ones that change.
        if (current.Processes is null && updated is { Processes: not null, HasMigrations: true }
            && Path.Combine(directory, MigrationReviewer.MigrationsProject(updated), "Migrations") is var processMigrations
            && Directory.Exists(processMigrations) && Directory.EnumerateFiles(processMigrations, "*ModelSnapshot.cs").Any())
        {
            warnings.Add("Su primer proceso: crea una migración (añade la tabla msg_processes) antes de arrancar el servicio.");
        }

        if ((updated.Processes ?? []).Where(p => current.Processes?.FirstOrDefault(x => x.Name == p.Name) is not { } was || !Flows.Arguments(was).SequenceEqual(Flows.Arguments(p))).ToList() is { Count: > 0 } changed)
        {
            var around = system ?? SystemAround(directory);
            warnings.AddRange(changed.SelectMany(p => Flows.Warnings(updated, p, around).Select(w => $"Proceso {p.Name}: {w}")));
        }

        // The roles the permissions name for the first time: the system's Keycloak gets them with the AppHost.
        if (Permissions.Roles([updated]).Except(Permissions.Roles([current]), StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } roles)
        {
            warnings.Add(IdentityGenerator.UsedAround(directory)
                ? $"Roles nuevos: {string.Join(", ", roles)}. Regenera el AppHost (stratum aspire, o en Ejecutar) para que el Keycloak local los tenga. En el que ya está desplegado los crea el despliegue desde GitHub; a tus usuarios se los das tú en su consola (Users → Role mapping)."
                : $"Roles nuevos: {string.Join(", ", roles)}. Créalos en tu proveedor de identidad con ese nombre y dáselos a quien le toque.");
        }

        warnings.AddRange(CheckReferences(directory, current, updated));
        warnings.AddRange(Relations.Warnings(current, updated));
        if ((updated.Replicas ?? []).Any(r => ReferenceRequirement.On(updated, r.Entity).Any() || Replicas.Gains(current, r).Count > 0))
        {
            var around = system ?? SystemAround(directory);
            warnings.AddRange(ReferenceRequirement.Warnings(updated, around));
            warnings.AddRange(Replicas.LoadWarnings(current, updated, around, IdentityGenerator.UsedAround(directory)));
        }

        IReadOnlyList<ConsumerUpdate> consumers = [];
        IReadOnlyList<ContractImpact> impacts = [];
        if (ContractChanges.Changed(current, updated))
        {
            // The services that listen follow the change (contracts, replicas, renames): applied with this plan.
            consumers = ConsumerFollowing.Plan(directory, current, updated);
            impacts = ContractChanges.Impacts(current, updated, system ?? SystemAround(directory));
            if (Path.GetDirectoryName(Path.GetFullPath(directory)) is { } systemRoot)
            {
                impacts = ContractChanges.WithUses(impacts, systemRoot);   // the consumers' handlers that read what breaks
            }

            // First, before any other warning: it's what can break another team's service.
            warnings.InsertRange(0, ContractChanges.Warnings(impacts, [.. consumers.Select(c => c.Service)]));
        }
        else if (ContractChanges.CopiesChange(current, updated))
        {
            // The same data with other rules (1.3): nothing breaks, but the copies (and the test data that come from them) follow.
            consumers = ConsumerFollowing.Plan(directory, current, updated);
        }
        if (!updated.IsWorker)
        {
            warnings.AddRange(CheckWiring(directory, service, current.Features));   // a worker has no API to map
        }

        return new ChangePlan(directory, changes, warnings) { Consumers = consumers, Impacts = impacts };

        string? Read(string relative)
        {
            var target = Path.Combine(directory, relative);
            return File.Exists(target) ? File.ReadAllText(target) : null;
        }

        // Your tests and the sign-in (1.2). On: the ones that call the API without a user will get a 401. Off: before 1.2 the
        // test user was in ApiFactory.cs, which is yours: only that part of it goes away.
        void AuthInOwnTests(bool on)
        {
            var tests = Path.Combine(directory, "tests", $"{service}.Api.Tests");
            if (on)
            {
                var calls = !Directory.Exists(tests) ? [] : Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(directory, f).Replace('\\', '/'))
                    .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal) && !f.EndsWith(".g.cs", StringComparison.Ordinal)
                                && !oldFiles.ContainsKey(f) && File.ReadAllText(Path.Combine(directory, f)).Contains(".CreateClient()", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal).ToList();
                if (calls.Count > 0)
                {
                    warnings.Add(
                        "Con la autenticación, la API responde 401 a quien no ha iniciado sesión. Estos tests tuyos la llaman sin usuario: cambia en ellos " +
                        "CreateClient() por CreateAuthenticatedClient():\n" + string.Join("\n", calls.Select(p => "      " + p)));
                }

                return;
            }

            var path = $"tests/{service}.Api.Tests/ApiFactory.cs";
            if (Read(path) is not { } previous || !previous.Contains("TestAuthHandler", StringComparison.Ordinal))
            {
                return;
            }

            var content = OwnTestUser.Aggregate(previous.Replace("\r\n", "\n", StringComparison.Ordinal), (text, part) => text.Replace(part, string.Empty, StringComparison.Ordinal));
            if (content.Contains("TestAuthHandler", StringComparison.Ordinal))
            {
                warnings.Add($"{path} usa TestAuthHandler, que ya no estará: quita de él el usuario de los tests.");
                return;
            }

            changes.Add(new FileChange(path, ChangeKind.Merge, previous.Contains("\r\n", StringComparison.Ordinal) ? content.Replace("\n", "\r\n", StringComparison.Ordinal) : content, previous));
        }

        void DeleteOwn(string path, string previous)
        {
            if (deleteOwnFiles)
            {
                changes.Add(new FileChange(path, ChangeKind.Delete, string.Empty, previous));
            }
            else
            {
                ownLeft.Add(path);
            }
        }
    }

    /// <summary>What ApiFactory.cs had for the test user before 1.2 (now in ApiFactory.g.cs).</summary>
    private static readonly string[] OwnTestUser =
    [
        "using Microsoft.AspNetCore.Authentication;\n",
        """
            /// <summary>A client that is authenticated as a test user (see <see cref="TestAuthHandler"/>).</summary>
            public HttpClient CreateAuthenticatedClient(string user = "test-user")
            {
                var client = CreateClient();
                client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, user);
                return client;
            }


        """,
        """
                    // Real JWT validation needs an identity provider; tests use a header-based scheme instead.
                    services.AddAuthentication()
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                    services.PostConfigure<AuthenticationOptions>(options =>
                    {
                        options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    });


        """,
    ];

    /// <summary>Same text ignoring line endings (git may check files out with CRLF on Windows).</summary>
    internal static bool Same(string a, string b) =>
        a.Replace("\r\n", "\n", StringComparison.Ordinal) == b.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>On conversion these keep their path and content (they don't depend on the properties).</summary>
    private static bool KeptOnConversion(string path) =>
        path.EndsWith("Events.cs", StringComparison.Ordinal)
        || path.EndsWith("Repository.cs", StringComparison.Ordinal)
        || path.EndsWith("EventHandlers.cs", StringComparison.Ordinal);

    /// <summary>Removed or renamed properties still used in the user's files of that entity.</summary>
    private static List<string> CheckReferences(string root, ServiceDefinition current, ServiceDefinition updated)
    {
        var warnings = new List<string>();
        foreach (var entity in updated.Entities.Where(e => e.IsEditable))
        {
            if (current.Entities.FirstOrDefault(e => e.Name == entity.Name) is not { IsEditable: true } before)
            {
                continue;
            }

            var gone = before.Properties.Where(p => !entity.Properties.Any(n => n.Name == p.Name)).ToList();
            if (updated.UsesMongo)
            {
                warnings.AddRange(DocumentsLeftBehind(before, entity, [.. (updated.PendingRenames ?? []).Where(r => r.Entity == entity.Name)]));
            }

            if (gone.Count == 0)
            {
                continue;
            }

            // Renames of this change: new entries in pendingRenames (stored with the original name, A → C after A → B → C).
            var renamedTo = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rename in (updated.PendingRenames ?? []).Where(r => r.Entity == entity.Name && !(current.PendingRenames ?? []).Contains(r)))
            {
                var name = before.Properties.Any(p => p.Name == rename.From)
                    ? rename.From
                    : (current.PendingRenames ?? []).FirstOrDefault(r => r.Entity == entity.Name && r.From == rename.From)?.To;
                if (name is not null)
                {
                    renamedTo[name] = rename.To;
                }
            }

            var userFiles = ServiceGenerator.GenerateEntity(updated, entity)
                .Select(f => f.Path)
                .Where(p => !p.EndsWith(".g.cs", StringComparison.Ordinal) && File.Exists(Path.Combine(root, p)))
                .ToList();

            foreach (var property in gone)
            {
                var pattern = new System.Text.RegularExpressions.Regex($@"\b{property.Name}\b");
                var usedIn = userFiles.Where(p => pattern.IsMatch(File.ReadAllText(Path.Combine(root, p)))).ToList();
                var change = Renamed(property.Name) is { } to ? $"se renombra a {to}" : "se elimina";

                if (usedIn.Count > 0)
                {
                    warnings.Add($"{entity.Name}.{property.Name} {change}, pero tu código la usa en:\n" +
                                 string.Join("\n", usedIn.Select(p => "      " + p)) + "\n    Actualízalo para que compile.");
                }

                if (Renamed(property.Name) is null && updated.HasMigrations)
                {
                    warnings.Add($"{entity.Name}.{property.Name} se elimina: la próxima migración borrará su columna y los datos que tenga.");
                }
            }

            string? Renamed(string name) => renamedTo.TryGetValue(name, out var to) ? to : null;
        }

        return warnings;
    }

    /// <summary>
    /// MongoDB: what a change leaves behind in the documents that already exist. EF Core refuses to read a document
    /// without a required field, so a new one (or a rename) would break the list of the entity until they have it.
    /// </summary>
    private static IEnumerable<string> DocumentsLeftBehind(EntityDefinition before, EntityDefinition after, IReadOnlyList<PropertyRename> renames)
    {
        var collection = EntityCodeGen.Collection(after);
        foreach (var rename in renames.Where(r => before.Properties.Any(p => p.Name == r.From) && after.Properties.Any(p => p.Name == r.To)))
        {
            yield return $"{after.Name}.{rename.From} pasa a {rename.To}: los documentos que ya existen siguen con el nombre de antes. Antes de arrancar esta versión, en mongosh:\n" +
                         $"      db.{collection}.updateMany({{}}, {{ $rename: {{ \"{rename.From}\": \"{rename.To}\" }} }})";
        }

        foreach (var property in after.Properties.Where(p => !p.Nullable && !p.IsList && !before.Properties.Any(b => b.Name == p.Name) && !renames.Any(r => r.To == p.Name)))
        {
            yield return $"{after.Name}.{property.Name} es obligatorio y los documentos que ya existen no lo tienen: no se podrían leer. Hazlo opcional, o antes de arrancar esta versión, en mongosh:\n" +
                         $"      db.{collection}.updateMany({{ \"{property.Name}\": {{ $exists: false }} }}, {{ $set: {{ \"{property.Name}\": <valor> }} }})";
        }

        foreach (var property in after.Properties.Where(p => !p.Nullable && before.Properties.Any(b => b.Name == p.Name && b.Nullable)))
        {
            yield return $"{after.Name}.{property.Name} pasa a ser obligatorio: los documentos que lo tengan vacío no se podrían leer. Antes de arrancar esta versión, en mongosh:\n" +
                         $"      db.{collection}.updateMany({{ \"{property.Name}\": null }}, {{ $set: {{ \"{property.Name}\": <valor> }} }})";
        }
    }

    public static ServiceDefinition Load(string directory)
    {
        var path = Path.Combine(directory, ServiceGenerator.DefinitionFileName);
        if (!File.Exists(path))
        {
            throw new StratumException(ServiceGenerator.IsLegacyService(directory)
                ? $"'{Path.GetFullPath(directory)}' es un servicio de una versión anterior (msg.json, paquetes Msg.*). Pásalo a Stratum antes de cambiarlo: stratum upgrade --path \"{directory}\""
                : $"No hay {ServiceGenerator.DefinitionFileName} en '{Path.GetFullPath(directory)}'. ¿Es un servicio generado con Stratum?");
        }

        return ServiceGenerator.Deserialize(File.ReadAllText(path));
    }

    private static bool IsCreateOnce(string path, string service) =>
        path.StartsWith($"src/{service}.Api/Features/", StringComparison.Ordinal)
        || path.StartsWith($"src/{service}.Api/Data/", StringComparison.Ordinal)
        || path.StartsWith($"src/{service}.Api/Events/", StringComparison.Ordinal)
        || path.StartsWith($"src/{service}.Domain/", StringComparison.Ordinal)
        || path.StartsWith($"src/{service}.Application/", StringComparison.Ordinal)
        || path.StartsWith($"src/{service}.Infrastructure/", StringComparison.Ordinal)
        || path.StartsWith($"tests/{service}.Api.Tests/Features/", StringComparison.Ordinal)
        || path.StartsWith($"tests/{service}.Api.Tests/Domain/", StringComparison.Ordinal)
        || path == $"tests/{service}.Api.Tests/ApiFactory.cs"
        || path == $"tests/{service}.Api.Tests/TestAuthHandler.cs"
        || path == "compose.yaml";

    /// <summary>Services generated before 0.3.0 don't call the generated registration: tell the user what to add.</summary>
    private static List<string> CheckWiring(string root, string service, FeatureSet features)
    {
        var warnings = new List<string>();
        var program = Path.Combine(root, "src", $"{service}.Api", "Program.cs");
        var code = File.Exists(program) ? File.ReadAllText(program) : string.Empty;

        var wired = code.Contains("AddStratumWiring()", StringComparison.Ordinal) || code.Contains("AddFeatures()", StringComparison.Ordinal);
        if (!wired || !code.Contains("MapFeatures()", StringComparison.Ordinal))
        {
            warnings.Add(
                $"src/{service}.Api/Program.cs no registra las entidades. Añade:\n" +
                $"      using {service}.Api.Features;\n" +
                "      builder.Services.AddValidation();\n" +
                "      builder.AddFeatures();       // después de AddValidatedOptions\n" +
                "      v1.MapFeatures();            // después de MapPingEndpoints");
        }
        else if (!code.Contains("AddStratumWiring()", StringComparison.Ordinal) && !code.Contains("AddValidation()", StringComparison.Ordinal))
        {
            warnings.Add($"src/{service}.Api/Program.cs: añade builder.Services.AddValidation(); para validar las peticiones.");
        }

        var defaultsTests = Path.Combine(root, "tests", $"{service}.Api.Tests", "ServiceDefaultsTests.cs");
        if (features.Tests && File.Exists(defaultsTests)
            && File.ReadAllText(defaultsTests).Contains("WebApplicationFactory<Program>", StringComparison.Ordinal))
        {
            warnings.Add(
                $"tests/{service}.Api.Tests/ServiceDefaultsTests.cs usa WebApplicationFactory<Program>: cámbialo por ApiFactory " +
                "para que los tests usen la base de datos SQLite en memoria.");
        }

        return warnings;
    }
}
