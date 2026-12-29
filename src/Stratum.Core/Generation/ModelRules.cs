using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>Rules between entities of a service: references (foreign keys) and aggregate operations.</summary>
public static partial class ModelRules
{
    private static readonly HashSet<string> ReservedOperations = new(StringComparer.OrdinalIgnoreCase)
    {
        "Create", "Update", "Delete", "Get", "List", "Apply", "Raise", "EnsureInvariants", "Customize",
    };

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,63}$")]
    private static partial Regex Pascal();

    /// <summary>A worker has no public API: no entities (their CRUD is an API), no OpenAPI, MCP or authentication.</summary>
    /// <summary>
    /// What's wrong with how the backoffice shows an entity ("stratum backoffice entity"): names that aren't its
    /// properties, a hidden required one (a new row couldn't be created), a display that isn't a simple value.
    /// Not strict (any change of the service): a name that's gone (a property removed or renamed) is ignored, the
    /// backoffice leaves it out; strict ("stratum backoffice entity"): it's a mistake.
    /// </summary>
    public static IEnumerable<string> BackofficeProblems(EntityDefinition entity, bool strict = true)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Backoffice is not { } settings)
        {
            yield break;
        }

        var names = entity.Properties.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        string Known(string where) => $"{entity.Name} (backoffice, {where}): las propiedades son {string.Join(", ", names)}";
        if (settings.Display is { } display)
        {
            var property = entity.Properties.FirstOrDefault(p => p.Name == display);
            if (property is null)
            {
                if (strict)
                {
                    yield return $"{Known("--display")}; no hay '{display}'.";
                }
            }
            else if (property.IsList || property.Type == PropertyTypes.ObjectType)
            {
                yield return $"{entity.Name}.{display} no puede nombrar las filas en el backoffice (--display): es una lista o un objeto. Elige un dato simple (un texto, un número...).";
            }
        }

        foreach (var column in settings.Columns ?? [])
        {
            if (strict && !names.Contains(column) && column is not ("Id" or "CreatedAt" or "UpdatedAt"))
            {
                yield return $"{Known("--columns")} (y Id, CreatedAt, UpdatedAt); no hay '{column}'.";
            }
        }

        foreach (var hidden in settings.Hidden ?? [])
        {
            var property = entity.Properties.FirstOrDefault(p => p.Name == hidden);
            if (property is null)
            {
                if (strict)
                {
                    yield return $"{Known("--hide")}; no hay '{hidden}'.";
                }
            }
            else if (!property.Nullable && !property.IsList && property.Type != "bool")
            {
                yield return $"{entity.Name}.{hidden} es obligatoria: el backoffice no puede ocultarla (no se podrían crear {entity.Plural}). Hazla opcional o no la ocultes.";
            }
        }

        foreach (var group in settings.Groups ?? [])
        {
            foreach (var name in group.Fields.Where(f => strict && !names.Contains(f)))
            {
                yield return $"{Known($"--groups '{group.Title}'")}; no hay '{name}'.";
            }
        }
    }

    private static void ValidateKind(ServiceDefinition definition)
    {
        if (definition.Kind is { } kind)
        {
            ServiceKinds.Validate(kind);
        }

        if (!definition.IsWorker)
        {
            return;
        }

        var name = definition.Service.Name;
        if (definition.Entities.Count > 0)
        {
            throw new StratumException(
                $"{name} es un worker: no tiene entidades propias, porque una entidad es una API (su CRUD). Lo que hace un worker va en " +
                "sus handlers de eventos (stratum subscribe), sus réplicas (stratum replica add) y sus tareas programadas (stratum job add). " +
                "Si necesita datos con API, ponlos en un servicio normal.");
        }

        if (Architectures.Validate(definition.Architecture) != Architectures.VerticalSlice)
        {
            throw new StratumException($"{name} es un worker: su estructura es la de vertical slice (sin entidades no hay capas que separar).");
        }

        var api = new[] { ("openApi", definition.Features.OpenApi), ("mcp", definition.Features.Mcp), ("auth", definition.Features.Auth) }
            .Where(f => f.Item2).Select(f => f.Item1).ToList();
        if (api.Count > 0)
        {
            throw new StratumException($"{name} es un worker, no tiene API pública: {string.Join(", ", api)} no aplica.");
        }
    }

    /// <summary>Throws <see cref="StratumException"/> with the first broken rule.</summary>
    public static void Validate(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition = Replicas.LinkReferences(definition);   // "CustomerId:Customer" with Customer a replica: checked as such
        var names = definition.Entities.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        ValidateEnums(definition, names);
        ValidateTypes(definition, names);
        ValidatePublishedOperations(definition);
        ValidatePropertyRules(definition);
        if (definition.Entities.SelectMany(e => BackofficeProblems(e, strict: false)).ToList() is { Count: > 0 } backofficeProblems)
        {
            throw new StratumException(string.Join("\n", backofficeProblems));
        }

        if (Replicas.Problems(definition).Concat(Replicas.ReferenceProblems(definition)).ToList() is { Count: > 0 } replicaProblems)
        {
            throw new StratumException(string.Join("\n", replicaProblems));
        }

        if (Flows.Problems(definition).ToList() is { Count: > 0 } processProblems)
        {
            throw new StratumException(string.Join("\n", processProblems));
        }

        if (Permissions.Problems(definition).ToList() is { Count: > 0 } accessProblems)
        {
            throw new StratumException(string.Join("\n", accessProblems));
        }

        if (Jobs.Problems(definition).ToList() is { Count: > 0 } jobProblems)
        {
            throw new StratumException(string.Join("\n", jobProblems));
        }

        ValidateKind(definition);

        foreach (var entity in definition.Entities)
        {
            foreach (var link in entity.Links)
            {
                if (!names.Contains(link.References!))
                {
                    var similar = definition.Entities.FirstOrDefault(e => e.Name.Equals(link.References, StringComparison.OrdinalIgnoreCase));
                    throw new StratumException(similar is not null
                        ? $"{entity.Name}.{link.Name} apunta a '{link.References}': ¿querías decir '{similar.Name}'?"
                        : $"{entity.Name}.{link.Name}: no hay ninguna entidad ni tipo de elemento '{link.References}' " +
                          $"(entidades: {(names.Count == 0 ? "ninguna" : string.Join(", ", names))}; tipos: {string.Join(", ", (definition.Types ?? []).Select(t => t.Name).DefaultIfEmpty("ninguno"))}). " +
                          $"Una lista de otra entidad es una relación N–M ({link.Name}:{link.References}[]); una lista de objetos propios necesita antes su tipo (stratum type add).");
                }

                if (link.Unique == true)
                {
                    throw new StratumException($"{entity.Name}.{link.Name}: una relación N–M no puede ser 1–1.");
                }

                if (link.DeleteBehavior is not (DeleteBehaviors.Restrict or DeleteBehaviors.Cascade))
                {
                    throw new StratumException($"{entity.Name}.{link.Name}: al borrar un {link.References}, una relación N–M puede impedirlo (restrict) o quitarlo de la lista (cascade).");
                }
            }

            foreach (var reference in entity.References)
            {
                if (!names.Contains(reference.References!))
                {
                    var similar = definition.Entities.FirstOrDefault(e => e.Name.Equals(reference.References, StringComparison.OrdinalIgnoreCase));
                    throw new StratumException(similar is not null
                        ? $"{entity.Name}.{reference.Name} apunta a '{reference.References}': ¿querías decir '{similar.Name}'?"
                        : $"{entity.Name}.{reference.Name} apunta a '{reference.References}', que no es una entidad ni un enumerado de este servicio " +
                          $"(entidades: {(names.Count == 0 ? "ninguna" : string.Join(", ", names))}; enumerados: {string.Join(", ", definition.EnumNames.DefaultIfEmpty("ninguno"))}). " +
                          "Para un enumerado, créalo antes (stratum enum add). Para una entidad de otro servicio, añade antes su réplica " +
                          $"(stratum replica add <carpeta del servicio> {reference.References}) y apunta a ella: Stratum comprueba que el id está en la réplica.");
                }

                if (reference.References == entity.Name && !reference.Nullable)
                {
                    throw new StratumException($"{entity.Name}.{reference.Name} apunta a la propia entidad: tiene que ser opcional ({reference.Name}:{entity.Name}?), si no, el primer {entity.Name} no se podría crear.");
                }

                if (reference.OnDelete is { } onDelete && !DeleteBehaviors.All.Contains(onDelete))
                {
                    throw new StratumException($"{entity.Name}.{reference.Name}: '{onDelete}' no es un comportamiento al borrar. Usa {string.Join(", ", DeleteBehaviors.All)}.");
                }

                if (definition.UsesMongo && reference.DeleteBehavior != DeleteBehaviors.Restrict)
                {
                    throw new StratumException($"{entity.Name}.{reference.Name}: MongoDB no borra ni vacía en cascada. Déjalo en restrict (no se puede borrar mientras se use) y borra lo demás en tu código, o guarda {entity.Name} dentro de {reference.References} como un tipo (stratum type add, \"{entity.Plural}:{entity.Name}[]\").");
                }

                if (reference.DeleteBehavior == DeleteBehaviors.SetNull && !reference.Nullable)
                {
                    throw new StratumException($"{entity.Name}.{reference.Name}: «vaciar al borrar» (setNull) solo vale para una relación opcional ({reference.Name}:{reference.References}?).");
                }

                if (reference.References == entity.Name && reference.DeleteBehavior != DeleteBehaviors.Restrict)
                {
                    throw new StratumException($"{entity.Name}.{reference.Name} apunta a la propia entidad: solo puede impedir el borrado (restrict); en cascada o vaciando, SQL Server lo rechaza por ciclos.");
                }
            }

            foreach (var p in entity.Properties.Where(p => p.References is null && (p.Unique == true || p.OnDelete is not null)))
            {
                throw new StratumException($"{entity.Name}.{p.Name}: 1–1 (unique) y el comportamiento al borrar (onDelete) son de las relaciones; {p.Name} no apunta a otra entidad.");
            }

            if (definition.UsesMongo && entity.Properties.FirstOrDefault(p => p.IsList && p.Type == PropertyTypes.EnumType) is { } enums)
            {
                throw new StratumException($"{entity.Name}.{enums.Name}: con MongoDB una lista de enumerados se guardaría como números, y al añadir un valor en medio cambiaría lo que ya hay guardado. Usa {enums.Name}:string[], o un tipo con el enumerado dentro (stratum type add).");
            }

            ValidateOperations(definition, entity);
            ValidateLifecycle(definition, entity);
        }

        // Required references can't form a cycle: none of those rows could ever be created.
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entity in definition.Entities)
        {
            Visit(entity.Name, []);
        }

        void Visit(string name, List<string> path)
        {
            if (state.GetValueOrDefault(name) == 2)
            {
                return;
            }

            if (state.GetValueOrDefault(name) == 1)
            {
                var cycle = path.SkipWhile(n => n != name).Append(name);
                throw new StratumException($"Referencias obligatorias en círculo ({string.Join(" → ", cycle)}): haz opcional (?) al menos una.");
            }

            state[name] = 1;
            path.Add(name);
            var entity = definition.Entities.First(e => e.Name == name);
            foreach (var target in entity.References.Where(r => !r.Nullable && r.References != name).Select(r => r.References!).Distinct())
            {
                Visit(target, path);
            }

            path.RemoveAt(path.Count - 1);
            state[name] = 2;
        }
    }

    private static void ValidateEnums(ServiceDefinition definition, HashSet<string> entityNames)
    {
        var enums = definition.Enums ?? [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in enums)
        {
            if (!Pascal().IsMatch(e.Name) || PropertyTypes.All.Contains(e.Name.ToLowerInvariant()) || e.Name is "Enum" or "Guid" or "String")
            {
                throw new StratumException($"'{e.Name}' no vale como nombre de enumerado: PascalCase, p. ej. OrderStatus.");
            }

            if (!seen.Add(e.Name) || entityNames.Contains(e.Name))
            {
                throw new StratumException($"Ya hay una entidad o un enumerado que se llama '{e.Name}'.");
            }

            if (e.Values.Count == 0)
            {
                throw new StratumException($"El enumerado {e.Name} necesita al menos un valor.");
            }

            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in e.Values)
            {
                if (!Pascal().IsMatch(value))
                {
                    throw new StratumException($"'{value}' no vale como valor de {e.Name}: PascalCase, sin espacios (p. ej. InProgress).");
                }

                if (!values.Add(value))
                {
                    throw new StratumException($"{e.Name} repite el valor '{value}'.");
                }
            }
        }

        var known = enums.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var type in definition.Types ?? [])
        {
            foreach (var p in type.Properties.Where(p => p.Type == PropertyTypes.EnumType && (p.Enum is null || !known.Contains(p.Enum))))
            {
                throw new StratumException($"{type.Name}.{p.Name} usa el enumerado '{p.Enum}', que no existe en este servicio.");
            }
        }

        foreach (var entity in definition.Entities)
        {
            foreach (var p in entity.Properties.Concat((entity.Operations ?? []).SelectMany(o => o.Parameters)).Where(p => p.Type == PropertyTypes.EnumType))
            {
                if (p.Enum is null || !known.Contains(p.Enum))
                {
                    throw new StratumException($"{entity.Name}.{p.Name} usa el enumerado '{p.Enum}', que no existe en este servicio.");
                }
            }
        }
    }

    /// <summary>Members of a value object's record: its fields can't be called like them.</summary>
    private static readonly HashSet<string> ValueObjectMembers = new(StringComparer.Ordinal)
    {
        "Validate", "Check", "EqualityContract", "Deconstruct", "Equals", "GetHashCode", "ToString", "PrintMembers", "ToItem",
    };

    private static void ValidateTypes(ServiceDefinition definition, HashSet<string> entityNames)
    {
        var types = definition.Types ?? [];
        var enumNames = definition.EnumNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var valueObjects = types.Where(t => t.IsValueObject).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in types)
        {
            if (!Pascal().IsMatch(type.Name) || PropertyTypes.All.Contains(type.Name.ToLowerInvariant()) || type.Name is "Object" or "Guid" or "String" or "List")
            {
                throw new StratumException($"'{type.Name}' no vale como nombre de tipo: PascalCase, p. ej. OrderItem.");
            }

            if (!seen.Add(type.Name) || entityNames.Contains(type.Name) || enumNames.Contains(type.Name))
            {
                throw new StratumException($"Ya hay una entidad, un enumerado o un tipo que se llama '{type.Name}'.");
            }

            if (type.Properties.Count == 0)
            {
                throw new StratumException($"El tipo {type.Name} necesita al menos una propiedad.");
            }

            foreach (var p in type.Properties)
            {
                if (p.IsList)
                {
                    throw new StratumException($"{type.Name}.{p.Name}: un tipo de elemento no puede tener listas dentro (una sola capa de anidamiento).");
                }

                if (p.References is not null)
                {
                    throw new StratumException($"{type.Name}.{p.Name}: un tipo de elemento no puede apuntar a otra entidad del servicio (guarda el id como guid: {p.Name}:guid); sí a una réplica de otro servicio (stratum replica add <carpeta del servicio> {p.References}).");
                }

                // A value object inside an item (OrderLine.UnitPrice:Money); not inside another value object (one level).
                if (p.Type == PropertyTypes.ObjectType && type.IsValueObject)
                {
                    throw new StratumException($"{type.Name}.{p.Name}: un value object solo tiene campos de tipos básicos y enumerados (no otro value object ni un tipo de elemento).");
                }

                if (p.Type == PropertyTypes.ObjectType && (p.Of is null || !valueObjects.Contains(p.Of)))
                {
                    throw new StratumException($"{type.Name}.{p.Name}: dentro de un tipo de elemento solo caben tipos básicos, enumerados y value objects ◆ " +
                                               $"({(valueObjects.Count == 0 ? "el servicio no tiene ninguno" : string.Join(", ", valueObjects.Order(StringComparer.Ordinal)))}); '{p.Of}' no es un value object.");
                }

                if (p.Name is "Id" && !type.IsValueObject)
                {
                    throw new StratumException($"{type.Name}: 'Id' lo usa Stratum para la fila de cada elemento. Usa otro nombre (p. ej. ProductId).");
                }

                if (type.IsValueObject && (p.Name == type.Name || ValueObjectMembers.Contains(p.Name)))
                {
                    throw new StratumException($"{type.Name}.{p.Name}: ese nombre no vale para un campo de un value object (lo usa el propio record o sus comprobaciones). Usa otro.");
                }
            }

            if (type.IsSingleValue && type.Properties[0] is { } single && (single.Nullable || single.Type == PropertyTypes.EnumType))
            {
                throw new StratumException($"{type.Name}: un value object de un solo campo es ese valor, así que su campo es obligatorio y de un tipo básico " +
                                           $"(p. ej. \"Value:string\"). Para un enumerado usa el enumerado directamente.");
            }
        }

        var known = types.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var entity in definition.Entities)
        {
            foreach (var p in entity.Properties.Where(p => p.IsObjectList))
            {
                if (p.Of is null || !known.Contains(p.Of))
                {
                    throw new StratumException($"{entity.Name}.{p.Name} usa el tipo '{p.Of}', que no existe en este servicio.");
                }

                var owner = $"{entity.Name}Id";
                if (types.First(t => t.Name == p.Of) is { IsValueObject: false } listed && listed.Properties.Any(x => x.Name == owner))
                {
                    throw new StratumException($"{p.Of}.{owner}: ese nombre lo usa Stratum para enlazar cada elemento con su {entity.Name}.");
                }
            }

            foreach (var p in entity.Properties.Where(p => p.IsObject))
            {
                if (p.Of is null || !known.Contains(p.Of))
                {
                    throw new StratumException($"{entity.Name}.{p.Name} usa el tipo '{p.Of}', que no existe en este servicio.");
                }

                // EF Core tells an empty optional value object from a missing one by a required field.
                if (p.Nullable && types.First(t => t.Name == p.Of) is { IsValueObject: true, IsSingleValue: false } valueObject && valueObject.Properties.All(f => f.Nullable))
                {
                    throw new StratumException($"{entity.Name}.{p.Name} es un {p.Of} opcional, y para eso {p.Of} necesita al menos un campo obligatorio (si todos son opcionales, no se distingue \"sin {p.Of}\" de \"un {p.Of} vacío\").");
                }
            }

            foreach (var o in entity.Operations ?? [])
            {
                foreach (var p in o.Parameters.Where(p => p.Type == PropertyTypes.ObjectType && (p.Of is null || !known.Contains(p.Of))))
                {
                    throw new StratumException($"{entity.Name}.{o.Name}({p.Name}) usa el tipo '{p.Of}', que no existe en este servicio.");
                }
            }
        }
    }

    /// <summary>Length, format, pattern and range of properties, item fields and operation parameters.</summary>
    private static void ValidatePropertyRules(ServiceDefinition definition)
    {
        var problems = definition.Entities
            .SelectMany(e => e.Properties.SelectMany(p => ValueRules.Problems(p, e.Name))
                .Concat((e.Operations ?? []).SelectMany(o => o.Parameters.SelectMany(p => ValueRules.Problems(p, $"{e.Name}.{o.Name}")))))
            .Concat((definition.Types ?? []).SelectMany(t => t.Properties.SelectMany(p => ValueRules.Problems(p, t.Name))))
            .Concat((definition.Types ?? []).SelectMany(t => t.Properties.Select(p => (Owner: t.Name, Property: p)))
                .Concat(definition.Entities.SelectMany(e => (e.Operations ?? []).SelectMany(o => o.Parameters.Select(p => (Owner: $"{e.Name}.{o.Name}", Property: p)))))
                .Where(x => x.Property.Rules?.Unique == true).Select(x => $"{x.Owner}.{x.Property.Name}: «único» es para los datos de una entidad."))
            .ToList();
        if (problems.Count > 0)
        {
            throw new StratumException(string.Join("\n", problems));
        }
    }

    private static void ValidatePublishedOperations(ServiceDefinition definition)
    {
        foreach (var entity in definition.Entities)
        {
            foreach (var o in (entity.Operations ?? []).Where(o => o.Publishes))
            {
                if (definition.Messaging is null)
                {
                    throw new StratumException($"Para publicar {entity.Name}.{o.Name} como evento de integración, activa la mensajería del servicio (stratum messaging on).");
                }

                var name = o.Event.StartsWith(entity.Name, StringComparison.Ordinal) ? o.Event[entity.Name.Length..] : string.Empty;
                if (name.Length == 0)
                {
                    throw new StratumException($"{entity.Name}.{o.Name}: para publicarlo, su evento tiene que empezar por {entity.Name} (ahora es {o.Event}; p. ej. {DefaultEvent(entity.Name, o.Name)}).");
                }

                if (Subscription.Events.Contains(name))
                {
                    throw new StratumException($"{entity.Name}.{o.Name}: el evento {o.Event} choca con el {name} que ya publica Stratum. Usa otro nombre de evento.");
                }

                if ((entity.Operations ?? []).Count(x => x.Publishes && x.Event == o.Event) > 1)
                {
                    throw new StratumException($"{entity.Name}: dos operaciones publicadas con el mismo evento {o.Event}.");
                }
            }
        }
    }

    /// <summary>What uses the item type or value object: "Order.Items", "Order.Ship(Lines)", "OrderLine.UnitPrice".</summary>
    public static IReadOnlyList<string> TypeUsages(ServiceDefinition definition, string typeName)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return [.. definition.Entities.SelectMany(e => e.Properties.Where(p => p.Of == typeName).Select(p => $"{e.Name}.{p.Name}")
            .Concat((e.Operations ?? []).SelectMany(o => o.Parameters.Where(p => p.Of == typeName).Select(p => $"{e.Name}.{o.Name}({p.Name})"))))
            .Concat((definition.Types ?? []).SelectMany(t => t.Properties.Where(p => p.Of == typeName).Select(p => $"{t.Name}.{p.Name}")))];
    }

    /// <summary>Properties and operation parameters that use the enumeration: "Order.Status".</summary>
    public static IReadOnlyList<string> EnumUsages(ServiceDefinition definition, string enumName)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return [.. definition.Entities.SelectMany(e =>
            e.Properties.Where(p => p.Enum == enumName).Select(p => $"{e.Name}.{p.Name}")
                .Concat((e.Operations ?? []).SelectMany(o => o.Parameters.Where(p => p.Enum == enumName).Select(p => $"{e.Name}.{o.Name}({p.Name})")))),
            .. (definition.Types ?? []).SelectMany(t => t.Properties.Where(p => p.Enum == enumName).Select(p => $"{t.Name}.{p.Name}"))];
    }

    /// <summary>"Draft, Confirmed, Shipped" → values (PascalCase).</summary>
    public static IReadOnlyList<string> ParseEnumValues(string values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(values);
        return [.. values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => v.Length > 0 ? char.ToUpperInvariant(v[0]) + v[1..] : v)];
    }

    /// <summary>
    /// Entities whose properties point to <paramref name="entity"/>: "Order.CustomerId". With
    /// <paramref name="includeSelf"/>, also its own self-references (Order.ParentId), which block a delete too.
    /// </summary>
    /// <param name="blockingOnly">Only the references that refuse the delete (restrict): cascade and setNull ones don't.</param>
    public static IReadOnlyList<(EntityDefinition Entity, PropertyDefinition Property)> Dependents(ServiceDefinition definition, string entity, bool includeSelf = false, bool blockingOnly = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return [.. definition.Entities
            .Where(e => includeSelf || e.Name != entity)
            .SelectMany(e => e.References.Concat(e.Links).Where(r => r.References == entity && (!blockingOnly || r.DeleteBehavior == DeleteBehaviors.Restrict)).Select(r => (e, r)))];
    }

    /// <summary>"Confirm" + no event name → "OrderConfirmed". Parameters with the same rules as --props.</summary>
    /// <param name="types">Item types of the service: a parameter can be one item ("Item:OrderItem") or a list of them.</param>
    public static EntityOperation ParseOperation(string entity, string name, string? parameters, string? eventName, IReadOnlyCollection<string>? enums = null, IReadOnlyCollection<string>? types = null)
    {
        var operation = ServiceName.Normalize(name);
        return new EntityOperation
        {
            Name = operation,
            Parameters = string.IsNullOrWhiteSpace(parameters) ? [] : PropertyTypes.Parse(parameters, enums, types, singleItems: true),
            Event = string.IsNullOrWhiteSpace(eventName) ? DefaultEvent(entity, operation) : ServiceName.Normalize(eventName),
        };
    }

    /// <summary>
    /// Order + Confirm → OrderConfirmed; with an object after the verb, the verb goes last:
    /// Order + AddItem → OrderItemAdded, Order + ChangeAddress → OrderAddressChanged.
    /// </summary>
    public static string DefaultEvent(string entity, string operation)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        var split = 1;
        while (split < operation.Length && !char.IsUpper(operation[split]))
        {
            split++;
        }

        return entity + operation[split..] + PastTense(operation[..split]);
    }

    /// <summary>
    /// A verb that is already in the past tense (Expired, Completed): long enough and ending in "ed", but not "eed"
    /// (Proceed, Exceed) or a short one (Embed, Shred). Operations are named in the present (Expire, Complete).
    /// </summary>
    public static bool LooksPast(string verb)
    {
        ArgumentNullException.ThrowIfNull(verb);
        return verb.Length > 5 && verb.EndsWith("ed", StringComparison.Ordinal) && !verb.EndsWith("eed", StringComparison.Ordinal);
    }

    /// <summary>Good enough for event names: Confirm → Confirmed, Ship → Shipped, Pay → Paid, Cancel → Cancelled.</summary>
    public static string PastTense(string verb)
    {
        ArgumentException.ThrowIfNullOrEmpty(verb);
        var irregular = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Pay"] = "Paid", ["Send"] = "Sent", ["Buy"] = "Bought", ["Sell"] = "Sold", ["Cancel"] = "Cancelled",
            ["Begin"] = "Begun", ["Hold"] = "Held", ["Pick"] = "Picked", ["Fix"] = "Fixed", ["Lend"] = "Lent",
            ["Spend"] = "Spent", ["Build"] = "Built", ["Put"] = "Put", ["Set"] = "Set", ["Reset"] = "Reset",
            ["Freeze"] = "Frozen", ["Choose"] = "Chosen", ["Write"] = "Written", ["Give"] = "Given", ["Take"] = "Taken",
            ["Lock"] = "Locked", ["Unlock"] = "Unlocked", ["Submit"] = "Submitted", ["Refund"] = "Refunded",
            ["Add"] = "Added", ["Remove"] = "Removed", ["Replace"] = "Replaced", ["Change"] = "Changed", ["Clear"] = "Cleared",
        };
        if (irregular.TryGetValue(verb, out var past))
        {
            return past;
        }

        if (LooksPast(verb))
        {
            return verb;   // Expired → Expired, not Expireded (an operation named in the past tense)
        }

        if (verb.EndsWith('e'))
        {
            return verb + "d";
        }

        if (verb.EndsWith('y') && verb.Length > 1 && !"aeiou".Contains(verb[^2], StringComparison.Ordinal))
        {
            return verb[..^1] + "ied";
        }

        // Ship → Shipped, Stop → Stopped (short consonant-vowel-consonant verbs).
        if (verb.Length is >= 3 and <= 4 && !"aeiouwxy".Contains(verb[^1], StringComparison.Ordinal)
            && "aeiou".Contains(verb[^2], StringComparison.Ordinal) && !"aeiou".Contains(verb[^3], StringComparison.Ordinal))
        {
            return verb + verb[^1] + "ed";
        }

        return verb + "ed";
    }

    /// <summary>The lifecycle: an enum state, existing operations and states, one transition per operation.</summary>
    private static void ValidateLifecycle(ServiceDefinition definition, EntityDefinition entity)
    {
        if (entity.Lifecycle is not { } lifecycle)
        {
            return;
        }

        if (definition.Architecture != Architectures.CleanDdd)
        {
            throw new StratumException($"El ciclo de vida de {entity.Name} es de la arquitectura clean-ddd (sus transiciones son operaciones del agregado).");
        }

        var state = entity.Properties.FirstOrDefault(p => p.Name == lifecycle.Property);
        if (state is not { Type: PropertyTypes.EnumType, Enum: { } enumName } || state.Nullable || state.IsList)
        {
            throw new StratumException($"El estado del ciclo de vida de {entity.Name} ('{lifecycle.Property}') tiene que ser una propiedad suya de tipo enumerado, no opcional (Status:{entity.Name}Status).");
        }

        var values = definition.Enums?.FirstOrDefault(e => e.Name == enumName)?.Values ?? [];
        var operations = (entity.Operations ?? []).Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transition in lifecycle.Transitions)
        {
            var where = $"{entity.Name}: {transition.Operation} ({string.Join(", ", transition.From)} → {transition.To})";
            if (!operations.Contains(transition.Operation))
            {
                throw new StratumException($"{where}: {entity.Name} no tiene la operación {transition.Operation} (añádela antes).");
            }

            if (!seen.Add(transition.Operation))
            {
                throw new StratumException($"{where}: {transition.Operation} ya tiene su transición (una por operación; varios estados de origen en From).");
            }

            if (transition.From.Count == 0)
            {
                throw new StratumException($"{where}: falta desde qué estados se puede hacer.");
            }

            foreach (var name in transition.From.Append(transition.To).Where(n => !values.Contains(n)))
            {
                throw new StratumException($"{where}: '{name}' no es un valor de {enumName} ({string.Join(", ", values)}).");
            }
        }
    }

    private static void ValidateOperations(ServiceDefinition definition, EntityDefinition entity)
    {
        var operations = entity.Operations ?? [];
        if (operations.Count == 0)
        {
            return;
        }

        if (definition.Architecture != Architectures.CleanDdd)
        {
            throw new StratumException($"Las operaciones de agregado ({entity.Name}.{operations[0].Name}) son de la arquitectura clean-ddd. En vertical-slice añade tus endpoints en {entity.Name}Endpoints.cs.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var events = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            entity.Name + "Created", entity.Name + "Updated", entity.Name + "Deleted",
        };
        foreach (var operation in operations)
        {
            if (!Pascal().IsMatch(operation.Name) || ReservedOperations.Contains(operation.Name))
            {
                throw new StratumException($"'{operation.Name}' no vale como operación de {entity.Name}: un verbo en PascalCase que no sea {string.Join(", ", ReservedOperations)}.");
            }

            if (!seen.Add(operation.Name))
            {
                throw new StratumException($"{entity.Name} ya tiene la operación '{operation.Name}'.");
            }

            if (!Pascal().IsMatch(operation.Event) || !events.Add(operation.Event))
            {
                throw new StratumException($"El evento '{operation.Event}' de {entity.Name}.{operation.Name} no es válido o ya existe.");
            }

            if (entity.Properties.Any(p => p.Name == operation.Name))
            {
                throw new StratumException($"{entity.Name} tiene una propiedad '{operation.Name}': la operación necesita otro nombre.");
            }

            foreach (var parameter in operation.Parameters.Where(p => p.References is not null))
            {
                if (parameter.IsList)
                {
                    throw new StratumException($"{entity.Name}.{operation.Name}: el parámetro {parameter.Name} es una lista de {parameter.References}; las operaciones no admiten listas de referencias (usa una lista de guid).");
                }

                if (!definition.Entities.Any(e => e.Name == parameter.References))
                {
                    throw new StratumException($"{entity.Name}.{operation.Name}: el parámetro {parameter.Name} apunta a '{parameter.References}', que no es una entidad de este servicio.");
                }
            }
        }
    }
}
