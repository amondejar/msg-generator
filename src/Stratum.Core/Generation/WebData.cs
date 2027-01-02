using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// The services as Lienzo reads them (diseno/datos.json, version 1: docs/datos.md of lienzo-generator): their entities, the rules of
/// their fields, their operations and who can do what. With it, the web's lists, details and forms are designed over real data.
/// </summary>
public static partial class WebData
{
    // Lienzo's names: they become code there.
    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]{0,79}\z")]
    private static partial Regex Name();

    /// <summary>A text longer than this is written in an area, not in a line.</summary>
    private const int LongText = 250;

    /// <param name="session">Whoever signs in does it at the gateway (BFF), and the web passes their token to the services.</param>
    public static string Json(IReadOnlyList<AspireService> services, bool session)
    {
        ArgumentNullException.ThrowIfNull(services);
        var shown = Shown(services);
        var json = new JsonObject { ["version"] = 1 };
        if (session)
        {
            json["sesion"] = "gateway";
        }

        json["servicios"] = new JsonArray([.. shown.Select(s => (JsonNode)new JsonObject
        {
            ["nombre"] = s.Name,
            ["entidades"] = new JsonArray([.. Entities(s).Select(e => (JsonNode)Entity(e, s, shown))]),
        })]);
        var text = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    /// <summary>The services the web can use: with an API and entities.</summary>
    public static IReadOnlyList<AspireService> Shown(IReadOnlyList<AspireService> services) =>
        [.. BackofficeGenerator.Shown(services).Where(s => Name().IsMatch(s.Name) && Entities(s).Any())];

    internal static bool IsName(string name) => Name().IsMatch(name);

    internal static IEnumerable<EntityDefinition> Entities(AspireService service) => service.Definition.Entities.Where(e => Name().IsMatch(e.Name));

    private static JsonObject Entity(EntityDefinition entity, AspireService service, IReadOnlyList<AspireService> shown)
    {
        var d = service.Definition;
        var settings = entity.Backoffice;
        var read = Permissions.Effective(entity, AccessActions.Read);
        var fields = Fields(entity, service, shown);
        var names = fields.Select(f => f["nombre"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var json = new JsonObject
        {
            ["nombre"] = entity.Name,
            ["etiqueta"] = BackofficeGenerator.Label(settings, entity.Name, BackofficeGenerator.Humanize(entity.Name)),
            ["plural"] = BackofficeGenerator.Label(settings, entity.Plural, BackofficeGenerator.Humanize(entity.Plural)),
            ["ruta"] = $"/api/v1/{EntityCodeGen.Kebab(entity.Plural)}",
        };
        if (BackofficeGenerator.Display(entity) is { } display && names.Contains(BackofficeGenerator.JsonName(display)))
        {
            json["titulo"] = BackofficeGenerator.JsonName(display);
        }

        if (!d.Features.Auth || read.IsPublic)
        {
            json["publica"] = true;
        }

        // What nobody can do isn't offered; what some roles can, only to them. The service checks it anyway.
        var allowed = new JsonObject();
        bool Offered(string action, string name)
        {
            if (!d.Features.Auth)
            {
                return true;
            }

            var rule = Permissions.Effective(entity, action);
            var roles = (rule.All ?? []).Concat(rule.Own ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (roles.Count > 0)
            {
                allowed[name] = Strings(roles.Contains(AccessRuleSettings.SignedIn) ? [AccessRuleSettings.SignedIn] : roles);
            }

            return roles.Count > 0;
        }

        json["acciones"] = Strings(new[] { (AccessActions.Create, "crear"), (AccessActions.Update, "cambiar"), (AccessActions.Delete, "borrar") }
            .Where(a => Offered(a.Item1, a.Item2)).Select(a => a.Item2));
        json["orden"] = Strings([.. ListingCodeGen.Sortable(entity).Select(p => BackofficeGenerator.JsonName(p.Name)).Where(names.Contains), "createdAt", "updatedAt"]);
        json["filtros"] = Strings(entity.References.Select(r => BackofficeGenerator.JsonName(r.Name)).Where(names.Contains));
        json["buscar"] = ListingCodeGen.Searchable(entity).Count > 0;
        json["campos"] = new JsonArray([.. fields.Select(f => (JsonNode)f)]);

        var operations = d.Architecture == Architectures.CleanDdd
            ? (entity.Operations ?? []).Where(o => Name().IsMatch(o.Name) && Offered(o.Name, o.Name)).Select(o => (JsonNode)Operation(o, entity, service, shown)).ToList()
            : [];
        if (allowed.Count > 0)
        {
            json["roles"] = allowed;
        }

        json["operaciones"] = new JsonArray([.. operations]);
        return json;
    }

    private static JsonObject Operation(EntityOperation operation, EntityDefinition entity, AspireService service, IReadOnlyList<AspireService> shown)
    {
        var json = new JsonObject
        {
            ["nombre"] = operation.Name,
            ["etiqueta"] = BackofficeGenerator.Label(entity.Backoffice, operation.Name, BackofficeGenerator.Humanize(operation.Name)),
            ["ruta"] = EntityCodeGen.Kebab(operation.Name),
            ["campos"] = new JsonArray([.. operation.Parameters.Where(p => Name().IsMatch(p.Name)).Select(p => (JsonNode)Field(p, null, service, shown))]),
        };
        if (EntityCodeGen.Transition(entity, operation) is { } transition)
        {
            json["si"] = new JsonObject { ["campo"] = BackofficeGenerator.JsonName(entity.Lifecycle!.Property), ["valores"] = Strings(transition.From) };
        }

        return json;
    }

    private static List<JsonObject> Fields(EntityDefinition entity, AspireService service, IReadOnlyList<AspireService> shown)
    {
        var fields = entity.Properties.Where(p => Name().IsMatch(p.Name)).Select(p => Field(p, entity, service, shown)).ToList();
        foreach (var (name, label) in new[] { ("createdAt", "Creado"), ("updatedAt", "Cambiado") })
        {
            if (fields.All(f => f["nombre"]!.GetValue<string>() != name))
            {
                fields.Add(new JsonObject { ["nombre"] = name, ["etiqueta"] = label, ["tipo"] = "fechaHora", ["soloLectura"] = true });
            }
        }

        return fields;
    }

    /// <param name="entity">Null: a parameter of an operation.</param>
    private static JsonObject Field(PropertyDefinition property, EntityDefinition? entity, AspireService service, IReadOnlyList<AspireService> shown)
    {
        var d = service.Definition;
        var p = PropertyTypes.Flat(property, d.Types);
        var target = p.ReplicaOf ?? p.References;
        var values = p.Type == PropertyTypes.EnumType && !p.IsList ? d.Enums?.FirstOrDefault(e => e.Name == p.Enum)?.Values : null;
        var type = p.IsList ? "otro"
            : target is not null ? "id"
            : values is not null ? "opcion"
            : p.Type switch
            {
                "string" => ValueRules.MaxLength(p) > LongText ? "textoLargo" : "texto",
                "int" or "long" => "entero",
                "decimal" => "decimal",
                "bool" => "siNo",
                "guid" => "id",
                "date" => "fecha",
                "datetime" => "fechaHora",
                _ => "otro",
            };
        var json = new JsonObject
        {
            ["nombre"] = BackofficeGenerator.JsonName(p.Name),
            ["etiqueta"] = BackofficeGenerator.Label(entity?.Backoffice, p.Name, BackofficeGenerator.Humanize(FieldName(p))),
            ["tipo"] = type,
        };
        // A customer's own row needs its person: optional for the staff, never for them.
        var person = entity?.Access is { Owner: { Match: not null } whose } access && whose.Property == property.Name
                     && access.Rules.Any(r => r.Action == AccessActions.Create && r.Own is { Count: > 0 });
        if ((!p.Nullable || person) && type != "otro")
        {
            json["obligatorio"] = true;
        }

        if (type is "texto" or "textoLargo")
        {
            if (p.Rules?.MinLength is { } min)
            {
                json["largoMinimo"] = min;
            }

            json["largoMaximo"] = ValueRules.MaxLength(p);
            if (type == "texto" && p.Rules?.Format switch { TextFormats.Email => "correo", TextFormats.Url => "web", TextFormats.Phone => "telefono", _ => null } is { } format)
            {
                json["formato"] = format;
            }

            if (p.Rules?.Example is { Length: > 0 } example)
            {
                json["ejemplos"] = Strings([example]);
            }
        }

        if (type is "entero" or "decimal")
        {
            if (p.Rules?.Min is { } min)
            {
                json["minimo"] = min;
            }

            if (p.Rules?.Max is { } max)
            {
                json["maximo"] = max;
            }
        }

        if (type == "opcion")
        {
            json["opciones"] = new JsonArray([.. values!.Select(v => (JsonNode)new JsonObject { ["valor"] = v, ["nombre"] = BackofficeGenerator.Label(entity?.Backoffice, $"{property.Name}.{v}", BackofficeGenerator.Humanize(v)) })]);
            if (entity?.Lifecycle?.Property == property.Name)
            {
                json["inicial"] = values![0];   // the only state something new can be in
            }
        }

        if (type == "id" && target is not null && Owner(target, property.ReplicaOf is not null, service, shown) is { } reference)
        {
            json["referencia"] = reference;
        }

        // Whose it is: who has signed in. Theirs, when it's written in the entity itself (with a reference, the service finds it).
        if (entity?.Access?.Owner is { Match: null } owner && owner.Property == property.Name && (type is "texto" or "id"))
        {
            json["deSesion"] = owner.Claim;
        }

        return json;
    }

    /// <summary>What a field is called without labels: a reference, like what it points to ("CourtId" → "Court").</summary>
    internal static string FieldName(PropertyDefinition p) =>
        (p.ReplicaOf ?? p.References) is null || p.IsList || !p.Name.EndsWith("Id", StringComparison.Ordinal) || p.Name.Length < 3 ? p.Name : p.Name[..^2];

    /// <summary>"Players.Player": the entity a reference points to, in this service or in the one a copy comes from.</summary>
    internal static string? Owner(string entity, bool copy, AspireService service, IReadOnlyList<AspireService> shown)
    {
        if (!copy)
        {
            return Entities(service).Any(e => e.Name == entity) ? $"{service.Name}.{entity}" : null;
        }

        var from = (service.Definition.Replicas ?? []).FirstOrDefault(r => r.Entity == entity)?.Service;
        var owner = shown.FirstOrDefault(s => from is not null && (s.Name.Equals(from, StringComparison.OrdinalIgnoreCase) || s.ResourceName.Equals(from, StringComparison.OrdinalIgnoreCase)));
        return owner is not null && Entities(owner).Any(e => e.Name == entity) ? $"{owner.Name}.{entity}" : null;
    }

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);
}
