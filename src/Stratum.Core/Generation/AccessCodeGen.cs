using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>The code of the permissions of an entity (<see cref="Permissions"/>): its rules, whose each row is, and their tests.</summary>
internal static class AccessCodeGen
{
    /// <summary>The body that says whose the row is, for a role limited to its own: the owner's field can be left out there.</summary>
    public static string? OptionalOwner(EntityDefinition entity) =>
        entity.Access?.Owner is { } owner && (HasOwn(entity, AccessActions.Create) || HasOwn(entity, AccessActions.Update)) ? owner.Property : null;

    public static bool HasOwn(EntityDefinition entity, string action) => Permissions.Effective(entity, action).Own is { Count: > 0 };

    public static bool PublicRead(EntityDefinition entity) => entity.Access is not null && Permissions.Effective(entity, AccessActions.Read).IsPublic;

    /// <summary>The name of the rule in &lt;Entity&gt;Access: Read, Create... and the operations (CanConfirm: one could be called Read).</summary>
    public static string Rule(string action) => AccessActions.Crud.Contains(action) ? char.ToUpperInvariant(action[0]) + action[1..] : "Can" + action;

    private static string KeyType(PropertyDefinition p) => p.Type == "guid" ? "Guid" : "string";

    /// <summary>".Allow(BookingAccess.CanConfirm)" for the map of an operation; empty without permissions.</summary>
    public static string OfOperation(EntityDefinition entity, string operation) => One(entity, operation, string.Empty);

    private static string One(EntityDefinition entity, string action, string before) =>
        entity.Access is null ? string.Empty
            : HasOwn(entity, action) ? $"{before}.AllowOne({entity.Name}Access.{Rule(action)}, {entity.Name}Access.Owner)"
            : $"{before}.Allow({entity.Name}Access.{Rule(action)})";

    public static Dictionary<string, string> Tokens(ServiceDefinition definition, EntityDefinition entity)
    {
        const string Line = "\n            ";
        var access = entity.Access;
        var owner = access is null || !Permissions.Owned(entity) ? null : access.Owner;
        var linked = Replicas.LinkReferences(definition);
        var property = owner is null ? null : (linked.Entities.FirstOrDefault(e => e.Name == entity.Name) ?? entity).Properties.FirstOrDefault(p => p.Name == owner.Property);
        if (property is null)
        {
            owner = null;
        }

        var name = $"{entity.Name}Access";
        string Body(string action, string method) =>
            access is null ? string.Empty
            : owner is not null && property is not null && HasOwn(entity, action)
                ? $"{Line}.{method}<{KeyType(property)}, {entity.Name}Request>({name}.{Rule(action)}, {name}.Owner, \"{property.Name}\", required: {(property.Nullable || property.Type == "guid" ? "false" : "true")}, r => r.{property.Name}, (r, mine) => r with {{ {property.Name} = mine }})"
                : $"{Line}.Allow({name}.{Rule(action)})";

        var read = owner is not null && HasOwn(entity, AccessActions.Read);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AllowGroup"] = access is null ? string.Empty : $"\n            .AllowByDefault({name}.Update.OnlyAll())",
            ["AllowList"] = access is null ? string.Empty : read ? $"{Line}.AllowList({name}.Read, {name}.Owner)" : $"{Line}.Allow({name}.Read)",
            ["AllowGet"] = One(entity, AccessActions.Read, Line),
            ["AllowCreate"] = Body(AccessActions.Create, "AllowNew"),
            ["AllowUpdate"] = Body(AccessActions.Update, "AllowChange"),
            ["AllowDelete"] = One(entity, AccessActions.Delete, Line),
            ["AllowHistory"] = access is null ? string.Empty : $"{Line}.Allow({name}.Update.OnlyAll())",
            ["AccessRules"] = access is null ? string.Empty : string.Join("\n\n", Permissions.Actions(definition, entity).Select(a =>
                $"    /// <summary>{Text(entity, a)}: {Permissions.Who(Permissions.Effective(entity, a))}.</summary>\n    public static AccessRule {Rule(a)} {{ get; }} = {Code(Permissions.Effective(entity, a))};")),
            // Lists: only theirs, for who only sees theirs.
            ["OwnRecordParameter"] = read ? $", IReadOnlyList<{KeyType(property!)}>? Own = null" : string.Empty,
            ["OwnArgument"] = read ? $", Own: access.Only<{KeyType(property!)}>()" : string.Empty,
            ["OwnParameterLine"] = read ? "\n        AccessScope access," : string.Empty,
            ["OwnParameter"] = read ? "AccessScope access, " : string.Empty,
            ["OwnCallArgument"] = read ? ", access" : string.Empty,
            ["OwnCacheKey"] = read ? $", access.Only<{KeyType(property!)}>() is {{ }} own ? string.Join(',', own) : \"*\"" : string.Empty,
            ["OwnFilterStatement"] = read
                ? $"\n        if (access.Only<{KeyType(property!)}>() is {{ }} mine)\n        {{\n            {OnlyMine(definition, property!, owner!)}   // who only sees theirs\n        }}\n"
                : string.Empty,
            ["OwnQueryFilter"] = read
                ? $"\n        if (query.Own is {{ }} mine)\n        {{\n            {OnlyMine(definition, property!, owner!)}   // who only sees theirs\n        }}\n"
                : string.Empty,
        };

        if (owner is not null && property is not null)
        {
            Owner(tokens, linked, entity, owner, property);
        }

        Tests(tokens, linked, entity, owner, property);
        return tokens;
    }

    // MongoDB doesn't look for a value made from a field in a list: a text is compared with the only one there is (its claim's).
    private static string OnlyMine(ServiceDefinition definition, PropertyDefinition p, OwnerSettings owner) =>
        definition.UsesMongo && p.Type != "guid"
            ? $"var me = mine.Count > 0 ? mine[0] : string.Empty;\n            rows = mine.Count == 0 ? rows.Where(e => e.Id == Guid.Empty) : rows.Where(e => {(p.Nullable ? $"e.{p.Name} != null && " : string.Empty)}e.{p.Name}{(IgnoresCase(owner) ? ".ToLower()" : string.Empty)} == me);"
            : $"rows = rows.Where(e => {Mine(p, owner)});";

    private static string Mine(PropertyDefinition p, OwnerSettings owner) =>
        p.Type == "guid" ? (p.Nullable ? $"e.{p.Name} != null && mine.Contains(e.{p.Name}.Value)" : $"mine.Contains(e.{p.Name})")
            : (p.Nullable ? $"e.{p.Name} != null && " : string.Empty) + $"mine.Contains(e.{p.Name}{(IgnoresCase(owner) ? ".ToLower()" : string.Empty)})";

    private static bool IgnoresCase(OwnerSettings owner) => owner.Claim is OwnerSettings.Email or OwnerSettings.UserName;

    private static string Text(EntityDefinition entity, string action) => action switch
    {
        AccessActions.Read => $"Ver {entity.Plural}", AccessActions.Create => $"Crear {entity.Name}", AccessActions.Update => $"Modificar {entity.Name}", AccessActions.Delete => $"Borrar {entity.Name}",
        _ => $"{entity.Name}.{action}",
    };

    private static string Code(AccessRuleSettings rule)
    {
        static string List(string name, IReadOnlyList<string>? roles) => roles is not { Count: > 0 } ? string.Empty
            : $"{name} = [{string.Join(", ", roles.Select(r => r == AccessRuleSettings.SignedIn ? "AccessRule.SignedIn" : $"\"{r}\""))}]";
        var parts = new[] { rule.IsPublic ? "Public = true" : string.Empty, List("All", rule.All), List("Own", rule.Own) }.Where(x => x.Length > 0).ToList();
        return parts.Count == 0 ? "new()" : $"new() {{ {string.Join(", ", parts)} }}";
    }

    private static void Owner(Dictionary<string, string> tokens, ServiceDefinition definition, EntityDefinition entity, OwnerSettings owner, PropertyDefinition property)
    {
        var type = KeyType(property);
        tokens["OwnerKey"] = type;
        tokens["OwnerClaim"] = owner.Claim;
        tokens["OwnerProperty"] = property.Name;
        tokens["OwnerText"] = Permissions.OwnerText(definition, entity) ?? string.Empty;
        if (owner.Match is null)
        {
            tokens["OwnerKeys"] = type == "Guid"
                ? "Task.FromResult<IReadOnlyList<Guid>>(Guid.TryParse(value, out var id) ? [id] : [])"
                : "Task.FromResult<IReadOnlyList<string>>([value])";
            return;
        }

        var match = Permissions.Target(definition, property)!.First(p => p.Name == owner.Match);
        var rows = property.References is { } target ? definition.Entities.First(e => e.Name == target).Plural : (definition.Replicas ?? []).First(r => r.Entity == property.ReplicaOf).Plural;
        tokens["OwnerKeys"] = $"await Db(http).{rows}.Where(r => {(match.Nullable ? $"r.{match.Name} != null && " : string.Empty)}r.{match.Name}{(IgnoresCase(owner) ? ".ToLower()" : string.Empty)} == value)\n" +
                              "            .Select(r => r.Id).ToListAsync(http.RequestAborted)";
    }

    // ---- Tests -------------------------------------------------------------------------------------------------------

    /// <summary>Whether some action refuses who has none of its roles (then there is something to test).</summary>
    public static bool Refuses(ServiceDefinition definition, EntityDefinition entity) =>
        entity.Access is not null && Refusals(definition, entity).Count > 0;

    private static List<string> Refusals(ServiceDefinition definition, EntityDefinition entity)
    {
        bool Closed(string action) => Permissions.Effective(entity, action) is { IsPublic: false } rule
            && rule.All?.Contains(AccessRuleSettings.SignedIn) != true && rule.Own?.Contains(AccessRuleSettings.SignedIn) != true;
        var lines = new List<string>();
        void Refused(string call) => lines.Add($"        Assert.Equal(HttpStatusCode.Forbidden, (await {call}).StatusCode);");
        if (Closed(AccessActions.Read))
        {
            Refused("nobody.GetAsync(Collection)");
            Refused("nobody.GetAsync(item)");
        }

        if (Closed(AccessActions.Create))
        {
            Refused("nobody.PostAsJsonAsync(Collection, request)");
        }

        if (Closed(AccessActions.Update))
        {
            Refused("nobody.PutAsJsonAsync(item, request)");
        }

        // An operation with data would answer 400 to a call without them before looking at who calls.
        foreach (var operation in Permissions.Actions(definition, entity).Skip(AccessActions.Crud.Count).Where(Closed).Where(o => entity.Operations!.First(x => x.Name == o).Parameters.Count == 0))
        {
            Refused($"nobody.PostAsync(new Uri($\"{{item}}/{EntityCodeGen.Kebab(operation)}\", UriKind.RelativeOrAbsolute), null)");
        }

        if (Closed(AccessActions.Delete))
        {
            Refused("nobody.DeleteAsync(item)");
        }

        return lines;
    }

    /// <summary>Whether a test can tell whose a row is: a claim the test users have, and a row with an owner.</summary>
    public static bool OwnTest(EntityDefinition entity) =>
        Permissions.Owned(entity) && HasOwn(entity, AccessActions.Read) && entity.Access!.Owner is { } owner
        && owner.Claim is OwnerSettings.Subject or OwnerSettings.Email or OwnerSettings.UserName
        && entity.Properties.FirstOrDefault(p => p.Name == owner.Property) is { } p && (!p.Nullable || p.ReplicaOf is not null || p.Type == "string");

    private static void Tests(Dictionary<string, string> tokens, ServiceDefinition definition, EntityDefinition entity, OwnerSettings? owner, PropertyDefinition? property)
    {
        tokens["AccessRefusals"] = string.Join("\n", Refusals(definition, entity));
        if (owner is null || property is null || !OwnTest(entity))
        {
            return;
        }

        // An optional owner is empty in the sample requests: here it has one.
        tokens["OwnedSample"] = property is { Nullable: true, ReplicaOf: { } copy } ? $"(await SampleRequestAsync(client)) with {{ {property.Name} = TestReplicas.{copy} }}"
            : property is { Nullable: true, Type: "string" } ? $"(await SampleRequestAsync(client)) with {{ {property.Name} = \"ana@example.test\" }}"
            : "await SampleRequestAsync(client)";
        var role = Permissions.Effective(entity, AccessActions.Read).Own![0];
        tokens["OwnRole"] = role == AccessRuleSettings.SignedIn ? "somebody" : role;
        var create = Permissions.Effective(entity, AccessActions.Create).Own ?? [];
        tokens["OwnCreates"] = create.Contains(role, StringComparer.OrdinalIgnoreCase) || create.Contains(AccessRuleSettings.SignedIn) ? "true" : string.Empty;
        var db = $"global::{(definition.Architecture == Architectures.CleanDdd ? $"{definition.Service.Name}.Infrastructure.Persistence" : $"{definition.Service.Name}.Api.Data")}.{definition.Service.Name}DbContext";
        if (owner.Match is null)
        {
            tokens["OwnerOfRequest"] = property.Type == "guid" ? $"Task.FromResult(request.{property.Name}.ToString())" : $"Task.FromResult(request.{property.Name}{(property.Nullable ? "!" : string.Empty)})";
        }
        else if (property.References is { } target)
        {
            var t = definition.Entities.First(e => e.Name == target);
            tokens["OwnerOfRequest"] = $"Task.FromResult((await client.GetFromJsonAsync<global::{definition.Service.Name}.Api.Features.{t.Plural}.{t.Name}Response>(new Uri($\"/api/v1/{EntityCodeGen.Kebab(t.Plural)}/{{request.{property.Name}}}\", UriKind.Relative)))!.{owner.Match}!)";
        }
        else
        {
            var r = (definition.Replicas ?? []).First(x => x.Entity == property.ReplicaOf);
            tokens["OwnerOfRequest"] = $"db.{r.Plural}.First(r => r.Id == request.{property.Name}).{owner.Match}!";
        }

        tokens["OwnerDb"] = db;
    }
}
