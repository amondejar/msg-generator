using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Who can do what with each entity ("stratum access", 1.7): the roles of each action, who only sees theirs and what anyone can read. The
/// service checks it (StratumKit.ServiceDefaults.Authentication); the code comes from <see cref="AccessCodeGen"/>.
/// </summary>
public static partial class Permissions
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,60}$")]
    private static partial Regex RoleName();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.:/-]{0,120}$")]
    private static partial Regex ClaimName();

    // ---- What there is to allow --------------------------------------------------------------------------------------

    /// <summary>Why the service can't have permissions, or null.</summary>
    public static string? Support(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.IsWorker ? $"{definition.Service.Name} no tiene API pública: no hay a quién dar permiso." : null;
    }

    /// <summary>read, create, update, delete and the entity's operations.</summary>
    public static IReadOnlyList<string> Actions(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        return definition.Architecture == Architectures.CleanDdd ? [.. AccessActions.Crud, .. (entity.Operations ?? []).Select(o => o.Name)] : AccessActions.Crud;
    }

    /// <summary>
    /// The rule of an action. Without access: whoever signs in. An operation added afterwards without its own rule: who can update every
    /// row (never more open than what there was).
    /// </summary>
    public static AccessRuleSettings Effective(EntityDefinition entity, string action)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return entity.Access is not { } access ? new AccessRuleSettings { Action = action, All = [AccessRuleSettings.SignedIn] }
            : access.Rules.FirstOrDefault(r => r.Action == action)
              ?? new AccessRuleSettings { Action = action, All = access.Rules.FirstOrDefault(r => r.Action == AccessActions.Update)?.All };
    }

    /// <summary>Whether some role is limited to its own rows in some action.</summary>
    public static bool Owned(EntityDefinition entity) => entity?.Access is { Owner: not null } access && access.Rules.Any(r => r.Own is { Count: > 0 });

    /// <summary>The roles the permissions of these services name (not "*"), in order.</summary>
    public static IReadOnlyList<string> Roles(IEnumerable<ServiceDefinition> services) =>
        [.. services.SelectMany(s => s.Entities).SelectMany(e => e.Access?.Rules ?? []).SelectMany(r => (r.All ?? []).Concat(r.Own ?? []))
            .Where(r => r != AccessRuleSettings.SignedIn).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The roles that some action gives every row to: the people of the business (employees), not its customers.</summary>
    public static IReadOnlyList<string> StaffRoles(IEnumerable<ServiceDefinition> services) =>
        [.. services.SelectMany(s => s.Entities).SelectMany(e => e.Access?.Rules ?? []).SelectMany(r => r.All ?? [])
            .Where(r => r != AccessRuleSettings.SignedIn).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    // ---- Whose each row is -------------------------------------------------------------------------------------------

    /// <summary>A field that can say whose a row is, and the claim it's compared with by default.</summary>
    public sealed record OwnerOption(string Property, string? Match, string Claim)
    {
        /// <summary>"CustomerEmail", or "PlayerId.Email" (the Email of its Player).</summary>
        public string Text => Match is null ? Property : $"{Property}.{Match}";
    }

    /// <summary>The fields of the entity that can say whose it is: its texts and ids, and the texts of what its references point to.</summary>
    public static IReadOnlyList<OwnerOption> OwnerOptions(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        definition = Replicas.LinkReferences(definition);
        entity = definition.Entities.FirstOrDefault(e => e.Name == entity.Name) ?? entity;
        var options = new List<OwnerOption>();
        foreach (var p in entity.Properties.Where(p => !p.IsList))
        {
            if (Target(definition, p) is { } target)
            {
                options.AddRange(target.Where(IsPlainText).Select(t => new OwnerOption(p.Name, t.Name, DefaultClaim(t))));
            }
            else if (IsPlainText(p) || p is { Type: "guid", References: null, ReplicaOf: null })
            {
                options.Add(new OwnerOption(p.Name, null, DefaultClaim(p)));
            }
        }

        // First what looks like a person: an address, a user.
        return [.. options.OrderBy(o => o.Claim == OwnerSettings.Subject && !(o.Match ?? o.Property).Contains("User", StringComparison.OrdinalIgnoreCase) ? 1 : 0)];
    }

    /// <summary>
    /// The service with the address (or the user) of the people its copies of other services are about, when their service has it and
    /// the copy doesn't bring it: Booking.PlayerId → Player, whose Email only Players had. <paramref name="only"/>: just the copy of that entity.
    /// </summary>
    public static ServiceDefinition Reaching(ServiceDefinition definition, EntityDefinition entity, IEnumerable<ServiceDefinition> system, string? only = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(system);
        var known = Replicas.LinkReferences(definition).Entities.FirstOrDefault(e => e.Name == entity.Name) ?? entity;
        foreach (var replica in known.Properties.Select(p => p.ReplicaOf).OfType<string>().Distinct().Where(r => only is null || r == only)
                     .Select(r => (definition.Replicas ?? []).FirstOrDefault(x => x.Entity == r)).OfType<ReplicaDefinition>().ToList())
        {
            var publisher = system.FirstOrDefault(s => s.Service.Name == replica.Service);
            var missing = publisher?.Entities.FirstOrDefault(e => e.Name == replica.Entity)?.Properties
                .Where(p => IsPlainText(p) && DefaultClaim(p) != OwnerSettings.Subject && replica.Properties.All(x => x.Name != p.Name)).Select(p => p.Name).ToList();
            if (missing is not { Count: > 0 })
            {
                continue;
            }

            try
            {
                definition = Replicas.SetFields(definition, publisher!, replica.Entity, [.. replica.Properties.Select(p => p.Name), .. missing]);
            }
            catch (StratumException)
            {
                // Its copy can't be brought up to date now (its own problem, said where the copies are).
            }
        }

        return definition;
    }

    private static bool IsPlainText(PropertyDefinition p) => p.Type == "string" && !p.IsList && p.Enum is null;

    /// <summary>The fields of what a reference points to (an entity of the service or a local copy); null when it isn't one.</summary>
    internal static IReadOnlyList<PropertyDefinition>? Target(ServiceDefinition definition, PropertyDefinition p) =>
        p.IsList ? null
        : p.References is { } entity ? definition.Entities.FirstOrDefault(e => e.Name == entity)?.Properties
        : p.ReplicaOf is { } replica ? (definition.Replicas ?? []).FirstOrDefault(r => r.Entity == replica)?.Properties
        : null;

    internal static string DefaultClaim(PropertyDefinition p) =>
        p.Type == "guid" ? OwnerSettings.Subject
        : p.Rules?.Format == TextFormats.Email || p.Name.Contains("mail", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Correo", StringComparison.OrdinalIgnoreCase) ? OwnerSettings.Email
        : p.Name.EndsWith("UserName", StringComparison.OrdinalIgnoreCase) || p.Name.EndsWith("Login", StringComparison.OrdinalIgnoreCase) ? OwnerSettings.UserName
        : OwnerSettings.Subject;

    // ---- In the model ------------------------------------------------------------------------------------------------

    /// <summary>Sets the permissions of an entity (null: whoever signs in, everything). Turns the service's authentication on: without it there is nobody to check.</summary>
    public static ServiceDefinition Set(ServiceDefinition current, string entityName, AccessSettings? access)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = ServicePlanner.FindEntity(current, entityName);
        if (access is not null && Support(current) is { } problem)
        {
            throw new StratumException(problem);
        }

        if (access is not null)
        {
            ServicePlanner.RequireEditable(entity);
            access = Ordered(current, entity, access);
        }

        var updated = current with
        {
            Features = access is null ? current.Features : current.Features with { Auth = true },
            Entities = [.. current.Entities.Select(e => e == entity ? e with { Access = access } : e)],
        };
        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>Changes the rule of some actions; the rest stay as they are ("*", as before, the first time).</summary>
    public static ServiceDefinition SetRules(ServiceDefinition current, string entityName, IReadOnlyList<string> actions, bool isPublic, IReadOnlyList<string> all, IReadOnlyList<string> own)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(actions);
        var entity = ServicePlanner.FindEntity(current, entityName);
        var chosen = actions.SelectMany(a => a.Equals("all", StringComparison.OrdinalIgnoreCase) || a.Equals("todo", StringComparison.OrdinalIgnoreCase)
            ? Actions(current, entity) : [Action(current, entity, a)]).Distinct(StringComparer.Ordinal).ToList();
        var rules = Actions(current, entity).Select(a => chosen.Contains(a)
            ? new AccessRuleSettings { Action = a, Public = isPublic ? true : null, All = Clean(all), Own = Clean(own) }
            : entity.Access is null || entity.Access.Rules.Any(r => r.Action == a) ? Effective(entity, a) : null).OfType<AccessRuleSettings>();
        return Set(current, entityName, (entity.Access ?? new AccessSettings { Rules = [] }) with { Rules = [.. rules] });
    }

    /// <summary>Says whose each row is ("PlayerId.Email", "CustomerEmail"); null: nobody's (only when no role is limited to its own).</summary>
    public static ServiceDefinition SetOwner(ServiceDefinition current, string entityName, string? field, string? claim = null, IEnumerable<ServiceDefinition>? system = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        var entity = ServicePlanner.FindEntity(current, entityName);
        if (field is not null && system is not null && OwnerOptions(current, entity).All(o => !o.Text.Equals(field.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            // The address of the person is in the other service: its copy brings it from now on.
            var known = Replicas.LinkReferences(current).Entities.First(e => e.Name == entity.Name);
            var reached = known.Properties.FirstOrDefault(p => p.Name.Equals(field.Split('.')[0].Trim(), StringComparison.OrdinalIgnoreCase))?.ReplicaOf is { } copy ? Reaching(current, entity, system, copy) : current;
            if (OwnerOptions(reached, entity).Any(o => o.Text.Equals(field.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                current = reached;
                entity = ServicePlanner.FindEntity(current, entityName);
            }
        }

        var access = entity.Access ?? new AccessSettings { Rules = [.. Actions(current, entity).Select(a => Effective(entity, a))] };
        return Set(current, entityName, access with { Owner = field is null ? null : Owner(current, entity, field, claim) });
    }

    public static OwnerSettings Owner(ServiceDefinition definition, EntityDefinition entity, string field, string? claim = null)
    {
        ArgumentNullException.ThrowIfNull(field);
        var options = OwnerOptions(definition, entity);
        var chosen = options.FirstOrDefault(o => o.Text.Equals(field.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"{entity.Name}: '{field}' no puede decir de quién es. Opciones: {string.Join(", ", options.Select(o => o.Text).DefaultIfEmpty("ninguna (hace falta un texto, como el correo, o una referencia a algo que lo tenga)"))}.");
        return new OwnerSettings { Property = chosen.Property, Match = chosen.Match, Claim = string.IsNullOrWhiteSpace(claim) ? chosen.Claim : claim.Trim() };
    }

    private static IReadOnlyList<string>? Clean(IReadOnlyList<string>? roles)
    {
        var clean = (roles ?? []).Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return clean.Count == 0 ? null : clean.Contains(AccessRuleSettings.SignedIn) ? [AccessRuleSettings.SignedIn] : clean;
    }

    /// <summary>"confirm", "leer", "borrar"... → the action's name.</summary>
    public static string Action(ServiceDefinition definition, EntityDefinition entity, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var actions = Actions(definition, entity);
        var name = text.Trim();
        return actions.Skip(AccessActions.Crud.Count).FirstOrDefault(a => a.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? name.ToLowerInvariant() switch
            {
                "read" or "leer" or "ver" or "get" or "list" => AccessActions.Read,
                "create" or "crear" or "post" => AccessActions.Create,
                "update" or "modificar" or "cambiar" or "put" => AccessActions.Update,
                "delete" or "borrar" or "eliminar" => AccessActions.Delete,
                _ => throw new StratumException($"{entity.Name} no tiene la acción '{text}'. Acciones: {string.Join(", ", actions)}, o all."),
            };
    }

    // Always the same order (and without empty lists), so that the file only changes when the permissions do.
    private static AccessSettings Ordered(ServiceDefinition definition, EntityDefinition entity, AccessSettings access)
    {
        var actions = Actions(definition, entity).ToList();
        return access with
        {
            Rules = [.. access.Rules.OrderBy(r => actions.IndexOf(r.Action) is var at && at < 0 ? int.MaxValue : at).Select(r =>
                r.IsPublic ? new AccessRuleSettings { Action = r.Action, Public = true }
                : r with { Public = null, All = Clean(r.All), Own = Clean(r.All)?.Contains(AccessRuleSettings.SignedIn) == true ? null : Clean([.. (r.Own ?? []).Except(r.All ?? [], StringComparer.OrdinalIgnoreCase)]) })],
        };
    }

    /// <summary>The permissions after renaming properties or changing the operations: they keep pointing at the same things.</summary>
    public static AccessSettings? Follow(AccessSettings? access, IReadOnlyDictionary<string, string>? renamed = null, IReadOnlySet<string>? operations = null) =>
        access is null ? null : access with
        {
            Owner = access.Owner is { } owner && renamed?.TryGetValue(owner.Property, out var name) == true ? owner with { Property = name } : access.Owner,
            Rules = operations is null ? access.Rules : [.. access.Rules.Where(r => AccessActions.Crud.Contains(r.Action) || operations.Contains(r.Action))],
        };

    /// <summary>Says who can enter the backoffice (empty: whoever signs in) and brings the gateway and the realm up to date.</summary>
    public static IReadOnlyList<string> SetBackoffice(string root, string appHostName, IReadOnlyList<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (!BackofficeGenerator.Enabled(root, appHostName))
        {
            throw new StratumException("El sistema no tiene backoffice (stratum backoffice on).");
        }

        if (roles.Count > 0 && GatewayGenerator.Mode(root, appHostName) != GatewayGenerator.Bff)
        {
            throw new StratumException("El gateway no guarda la sesión (modo proxy): no sabe quién entra. Pásalo a BFF (stratum gateway on bff). Lo que cada uno puede hacer lo comprueban los servicios igualmente.");
        }

        if (roles.FirstOrDefault(r => !RoleName().IsMatch(r)) is { } bad)
        {
            throw new StratumException($"'{bad}' no vale como nombre de rol (letras, números, punto, guion y guion bajo; sin espacios).");
        }

        WorkspaceFile.SaveBackofficeRoles(root, roles);
        var result = AspireGenerator.Generate(root, appHostName, AspireGenerator.Discover(root));
        return [.. result.Created.Concat(result.Updated)];
    }

    // ---- What's wrong with them --------------------------------------------------------------------------------------

    public static IEnumerable<string> Problems(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        foreach (var entity in definition.Entities.Where(e => e.Access is not null))
        {
            var access = entity.Access!;
            if (!definition.Features.Auth)
            {
                yield return $"{entity.Name} tiene permisos y {definition.Service.Name} no tiene Autenticación: sin ella no se sabe quién llama. Quita antes los permisos (stratum access off {entity.Name}).";
            }

            var actions = Actions(definition, entity);
            foreach (var rule in access.Rules)
            {
                if (!actions.Contains(rule.Action))
                {
                    yield return $"Permisos de {entity.Name}: no tiene la acción '{rule.Action}' (tiene {string.Join(", ", actions)}).";
                }

                if (rule.IsPublic && rule.Action != AccessActions.Read)
                {
                    yield return $"Permisos de {entity.Name}: sin iniciar sesión solo se puede leer; {ActionText(rule.Action)} necesita saber quién es.";
                }

                foreach (var role in (rule.All ?? []).Concat(rule.Own ?? []).Where(r => r != AccessRuleSettings.SignedIn && !RoleName().IsMatch(r)))
                {
                    yield return $"Permisos de {entity.Name}: '{role}' no vale como nombre de rol (letras, números, punto, guion y guion bajo; sin espacios).";
                }

                if (rule.Own is { Count: > 0 } own && access.Owner is null)
                {
                    yield return $"Permisos de {entity.Name}: {RoleText(own)} solo puede con lo suyo, y falta decir de quién es cada {entity.Name} (stratum access owner {entity.Name} <campo>).";
                }
            }

            if (access.Rules.GroupBy(r => r.Action, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
            {
                yield return $"Permisos de {entity.Name}: '{twice.Key}' está dos veces.";
            }

            if (access.Owner is { } owner)
            {
                if (OwnerOptions(definition, entity).All(o => o.Property != owner.Property || o.Match != owner.Match))
                {
                    yield return $"Permisos de {entity.Name}: ya no se sabe de quién es cada uno, falta {owner.Property}{(owner.Match is null ? string.Empty : "." + owner.Match)}. Elige otro campo (stratum access owner {entity.Name}) o quita los permisos.";
                }

                if (!ClaimName().IsMatch(owner.Claim))
                {
                    yield return $"Permisos de {entity.Name}: '{owner.Claim}' no es un dato del token (sub, email, preferred_username...).";
                }
            }
        }
    }

    /// <summary>What works and probably isn't what's wanted.</summary>
    public static IEnumerable<string> Warnings(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Access is not { } access)
        {
            yield break;
        }

        var read = Effective(entity, AccessActions.Read);
        foreach (var action in Actions(definition, entity))
        {
            var rule = Effective(entity, action);
            if (!rule.IsPublic && rule.All is not { Count: > 0 } && rule.Own is not { Count: > 0 })
            {
                yield return $"Nadie puede {ActionText(action)}: solo los propios servicios.";
            }

            if (action != AccessActions.Read && action != AccessActions.Create && !read.IsPublic && read.All?.Contains(AccessRuleSettings.SignedIn) != true)
            {
                var blind = (rule.All ?? []).Concat(rule.Own ?? []).Where(r => r != AccessRuleSettings.SignedIn).Except((read.All ?? []).Concat(read.Own ?? []), StringComparer.OrdinalIgnoreCase).ToList();
                if (blind.Count > 0 && read.Own?.Contains(AccessRuleSettings.SignedIn) != true)
                {
                    yield return $"{RoleText(blind)} puede {ActionText(action)} y no puede ver.";
                }
            }
        }

        // Some actions with roles and others still open: in a system with customers, "whoever signs in" is a customer too.
        if (access.Rules.Any(r => (r.All ?? []).Concat(r.Own ?? []).Any(x => x != AccessRuleSettings.SignedIn))
            && Actions(definition, entity).Where(a => a != AccessActions.Read && Effective(entity, a).All?.Contains(AccessRuleSettings.SignedIn) == true).Select(ActionText).ToList() is { Count: > 0 } open)
        {
            yield return $"Cualquiera con sesión, también un cliente, puede {string.Join(", ", open)}.";
        }

        if (read.IsPublic)
        {
            yield return $"Cualquiera, sin iniciar sesión, ve todos los datos de cada {entity.Name}: {string.Join(", ", entity.Properties.Select(p => p.Name))}.";
        }

        // The body of a new one is whole: what a customer shouldn't choose (its price) is for the service's own code.
        if (Effective(entity, AccessActions.Create).Own is { Count: > 0 } creators
            && entity.Properties.Where(p => p.Type == "decimal" || p.Enum is not null && entity.Lifecycle?.Property != p.Name).Select(p => p.Name).ToList() is { Count: > 0 } chosen)
        {
            yield return $"{RoleText(creators)} manda todos los datos al crear, también {string.Join(", ", chosen)}: lo que no deba elegir, compruébalo o calcúlalo en tu código.";
        }

        if (access.Owner is { Claim: OwnerSettings.Email } && Owned(entity))
        {
            yield return "Se reconoce a cada persona por su correo: cuenta solo si el proveedor dice que está verificado (en Keycloak, Verify email).";
        }

        if (entity.IsAudited && access.Rules.Any(r => r.Own is { Count: > 0 }))
        {
            yield return "El historial de cambios lo ve solo quien puede modificarlos todos: lleva los nombres de quien los hizo.";
        }
    }

    // ---- In words ----------------------------------------------------------------------------------------------------

    public static string ActionText(string action) => action switch
    {
        AccessActions.Read => "ver", AccessActions.Create => "crear", AccessActions.Update => "modificar", AccessActions.Delete => "borrar", _ => action,
    };

    private static string RoleText(IReadOnlyList<string> roles) => string.Join(", ", roles.Select(r => r == AccessRuleSettings.SignedIn ? "cualquiera con sesión" : r));

    /// <summary>"empleado; cliente, solo lo suyo", "cualquiera, sin iniciar sesión", "nadie".</summary>
    public static string Who(AccessRuleSettings rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return rule.IsPublic ? "cualquiera, sin iniciar sesión"
            : string.Join("; ", new[] { rule.All is { Count: > 0 } all ? RoleText(all) : null, rule.Own is { Count: > 0 } own ? RoleText(own) + " (solo lo suyo)" : null }.OfType<string>().DefaultIfEmpty("nadie"));
    }

    /// <summary>One line per action, and whose each row is.</summary>
    public static IEnumerable<string> Describe(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Access is null)
        {
            yield return "Cualquiera con sesión puede todo.";
            yield break;
        }

        foreach (var action in Actions(definition, entity))
        {
            yield return $"{ActionText(action)}: {Who(Effective(entity, action))}{(entity.Access.Rules.Any(r => r.Action == action) ? string.Empty : " (como modificar)")}";
        }

        if (OwnerText(definition, entity) is { } owner)
        {
            yield return owner;
        }
    }

    /// <summary>"Cada Booking es de quien tenga el Email de su Player (email del token)."</summary>
    public static string? OwnerText(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Access?.Owner is not { } owner)
        {
            return null;
        }

        var property = Replicas.LinkReferences(definition).Entities.FirstOrDefault(e => e.Name == entity.Name)?.Properties.FirstOrDefault(p => p.Name == owner.Property);
        return owner.Match is null
            ? $"Cada {entity.Name} es de quien tenga su {owner.Property} ({owner.Claim} del token)."
            : $"Cada {entity.Name} es de quien tenga el {owner.Match} de su {property?.References ?? property?.ReplicaOf ?? owner.Property} ({owner.Claim} del token).";
    }

    /// <summary>The commands that leave the entity as it is (a design, the assistant).</summary>
    public static IReadOnlyList<string> Commands(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Access is not { } access)
        {
            return [$"stratum access off {entity.Name}"];
        }

        var commands = new List<string>();
        if (access.Owner is { } owner)
        {
            var text = owner.Match is null ? owner.Property : $"{owner.Property}.{owner.Match}";
            var usual = OwnerOptions(definition, entity).FirstOrDefault(o => o.Text == text)?.Claim == owner.Claim;
            commands.Add($"stratum access owner {entity.Name} {text}{(usual ? string.Empty : $" --claim {owner.Claim}")}");
        }

        foreach (var same in access.Rules.GroupBy(r => $"{r.IsPublic}|{string.Join(',', r.All ?? [])}|{string.Join(',', r.Own ?? [])}"))
        {
            var rule = same.First();
            commands.Add($"stratum access set {entity.Name} {string.Join(",", same.Select(r => r.Action))}{Options(rule)}");
        }

        return commands;
    }

    private static string Options(AccessRuleSettings rule)
    {
        static string List(IReadOnlyList<string> roles) => roles.Contains(AccessRuleSettings.SignedIn) ? "signed-in" : string.Join(",", roles);
        return rule.IsPublic ? " --public"
            : rule.All is not { Count: > 0 } && rule.Own is not { Count: > 0 } ? " --nobody"
            : (rule.All is { Count: > 0 } all ? $" --roles {List(all)}" : string.Empty) + (rule.Own is { Count: > 0 } own ? $" --own {List(own)}" : string.Empty);
    }

    /// <summary>"employee, admin" → roles; "signed-in", "sesión" → any signed-in user.</summary>
    public static IReadOnlyList<string> ParseRoles(string? text) =>
        [.. (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => r is "*" || r.ToLowerInvariant() is "signed-in" or "signedin" or "sesion" or "sesión" ? AccessRuleSettings.SignedIn : r)];

    /// <summary>One text with everything, to tell whether two models have the same permissions.</summary>
    internal static string Signature(AccessSettings? access) =>
        access is null ? string.Empty
            : $"{access.Owner?.Property}.{access.Owner?.Match}={access.Owner?.Claim}|{string.Join("|", access.Rules.Select(r => $"{r.Action}:{r.IsPublic}:{string.Join(',', r.All ?? [])}:{string.Join(',', r.Own ?? [])}"))}";
}
