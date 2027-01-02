using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Stratum.Core.Model;
using Stratum.Core.Templating;

namespace Stratum.Core.Generation;

/// <summary>
/// The system's backoffice ("stratum backoffice"): a React + TypeScript + Vite app next to the AppHost
/// (Shop.Backoffice) that the gateway serves at /backoffice/. Its pages come from the stratum.json of the services:
/// src/stratum/model.g.ts (what each entity has, as data), src/stratum/api/*.g.ts (a typed client of each service) and
/// the runtime that draws them (src/stratum/*.g.ts[x]), all regenerated; package.json, vite.config.ts, main.tsx and
/// src/custom/ are created once and are the user's.
/// </summary>
public static partial class BackofficeGenerator
{
    public const string TemplateName = "backoffice";

    /// <summary>Where the gateway serves it (and Vite's base).</summary>
    public const string BasePath = "/backoffice/";

    [GeneratedRegex("<StratumBackoffice>(?<b>[^<]*)</StratumBackoffice>")]
    private static partial Regex Property();

    /// <summary>"Shop.Backoffice": its folder, next to the AppHost.</summary>
    public static string ProjectName(string appHostName) => $"{appHostName}.Backoffice";

    /// <summary>Whether the system has its backoffice (the AppHost's &lt;StratumBackoffice&gt;true&lt;/StratumBackoffice&gt;).</summary>
    public static bool Enabled(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && Property().Match(File.ReadAllText(csproj)) is { Success: true } match
               && match.Groups["b"].Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Its name in Aspire: "backoffice", or "&lt;system&gt;-backoffice" when a service is called Backoffice.</summary>
    public static string ResourceName(string appHostName, IReadOnlyList<AspireService> services) =>
        services.Any(s => s.ResourceName == "backoffice") ? $"{ServiceName.ToKebab(appHostName)}-backoffice" : "backoffice";

    /// <summary>The services it shows: the ones behind the gateway (a worker has no API).</summary>
    public static IReadOnlyList<AspireService> Shown(IReadOnlyList<AspireService> services) =>
        [.. GatewayGenerator.Behind(services).Where(s => s.Definition.Entities.Count > 0).OrderBy(s => s.Name, StringComparer.Ordinal)];

    /// <summary>Writes its files: the user's once, the generated ones (.g) every time.</summary>
    internal static void Generate(string root, string appHostName, IReadOnlyList<AspireService> services, string gatewayMode, List<string> created, List<string> updated)
    {
        var project = ProjectName(appHostName);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["System"] = appHostName,
            ["system-kebab"] = ServiceName.ToKebab(appHostName),
            ["StratumVersion"] = StratumInfo.Version,
            ["Gateway"] = GatewayGenerator.ProjectName(appHostName),
        };

        var generated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in TemplateSource.LoadEmbedded(TemplateName))
        {
            var relative = string.Join('/', file.Path.Replace("__System__", appHostName, StringComparison.Ordinal).Split('/')
                .Select(segment => segment.Length > 1 && segment[0] == '_' && segment[1] != '_' ? "." + segment[1..] : segment));   // _gitignore → .gitignore
            var isGenerated = IsGenerated(relative);
            // The runtime (.g) is copied as it is: TSX has its own {{ }}; the user's files are rendered with the tokens.
            var content = isGenerated ? file.Content : TemplateEngine.Render(file.Content, tokens, _ => false, $"{TemplateName}/{file.Path}");
            Write(Path.Combine(root, relative), relative, content, created, updated, overwrite: isGenerated);
            if (isGenerated)
            {
                generated.Add(relative);
            }
        }

        var shown = Shown(services);
        var model = $"{project}/src/stratum/model.g.ts";
        Write(Path.Combine(root, model), model, ModelFile(appHostName, services, gatewayMode), created, updated, overwrite: true);
        generated.Add(model);
        foreach (var service in shown)
        {
            var api = $"{project}/src/stratum/api/{service.ResourceName}.g.ts";
            Write(Path.Combine(root, api), api, ApiFile(service, services), created, updated, overwrite: true);
            generated.Add(api);
        }

        var index = $"{project}/src/stratum/api/index.g.ts";
        Write(Path.Combine(root, index), index, ApiIndex(shown), created, updated, overwrite: true);
        generated.Add(index);

        // Generated files of a service that left the system (or of an older runtime) go.
        var stratum = Path.Combine(root, project, "src", "stratum");
        if (Directory.Exists(stratum))
        {
            foreach (var path in Directory.EnumerateFiles(stratum, "*.g.*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (!generated.Contains(relative))
                {
                    File.Delete(path);
                    updated.Add(relative + " (eliminado)");
                }
            }
        }
    }

    private static bool IsGenerated(string relative) =>
        Path.GetFileName(relative).Contains(".g.", StringComparison.Ordinal);

    // ---------------------------------------------------------------- model.g.ts

    /// <summary>The system as the backoffice reads it: services, entities, their fields, relations and operations.</summary>
    public static string ModelFile(string appHostName, IReadOnlyList<AspireService> services, string gatewayMode)
    {
        ArgumentNullException.ThrowIfNull(services);
        var shown = Shown(services);
        var routes = GatewayGenerator.Routes(services).Routes;
        var json = new JsonObject
        {
            ["system"] = appHostName,
            ["login"] = gatewayMode == GatewayGenerator.Bff,
            ["services"] = new JsonArray([.. shown.Select(s => (JsonNode)Service(s, services, routes))]),
        };
        var text = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return "// <auto-generated>\n" +
               "//   Generated by \"stratum backoffice\" / \"stratum aspire\" from the stratum.json of the services. Do not edit: it is\n" +
               "//   regenerated. How an entity is shown: stratum backoffice entity <Entity> --display, --columns, --hide, --label, --groups.\n" +
               "// </auto-generated>\n" +
               "import type { SystemModel } from \"./types.g\";\n\n" +
               $"export const model: SystemModel = {text};\n";
    }

    private static JsonObject Service(AspireService service, IReadOnlyList<AspireService> services, IReadOnlyList<GatewayRoute> routes)
    {
        var d = service.Definition;
        return new JsonObject
        {
            ["name"] = service.Name,
            ["key"] = service.ResourceName,
            ["label"] = Humanize(service.Name),
            ["enums"] = new JsonObject((d.Enums ?? []).Select(e => KeyValuePair.Create(e.Name, (JsonNode?)new JsonArray([.. e.Values.Select(v => (JsonNode)v)])))),
            ["types"] = new JsonObject((d.Types ?? []).Select(t => KeyValuePair.Create(t.Name, (JsonNode?)new JsonObject
            {
                ["valueObject"] = t.IsValueObject,
                ["fields"] = new JsonArray([.. t.Properties.Select(p => (JsonNode)Field(p, service, services, null))]),
            }))),
            ["entities"] = new JsonArray([.. d.Entities.Select(e => (JsonNode)Entity(e, service, services, routes))]),
        };
    }

    private static JsonObject Entity(EntityDefinition entity, AspireService service, IReadOnlyList<AspireService> services, IReadOnlyList<GatewayRoute> routes)
    {
        var settings = entity.Backoffice;
        var route = EntityCodeGen.Kebab(entity.Plural);
        var api = routes.Any(r => r.Route == route && r.Service == service) ? $"/api/v1/{route}" : $"/services/{service.ResourceName}/api/v1/{route}";
        var display = Display(entity);
        var known = entity.Properties.Select(p => p.Name).Concat(["Id", "CreatedAt", "UpdatedAt"]).ToHashSet(StringComparer.Ordinal);
        var hidden = (settings?.Hidden ?? []).ToHashSet(StringComparer.Ordinal);
        var fields = entity.Properties.Select(p => Field(p, service, services, settings, hidden.Contains(p.Name))).ToList();
        // Names of a property that's gone (removed or renamed since) are left out.
        var columns = settings?.Columns?.Where(known.Contains).ToList() is { Count: > 0 } chosen ? chosen : DefaultColumns(entity, display);
        var children = service.Definition.Entities
            .SelectMany(other => other.References.Where(r => r.References == entity.Name)
                .Select(r => new JsonObject
                {
                    ["entity"] = $"{service.ResourceName}.{other.Name}",
                    ["filter"] = JsonName(r.Name),
                    ["label"] = Label(other.Backoffice, other.Name, Humanize(other.Plural)) + (other.References.Count(x => x.References == entity.Name) > 1 ? $" ({Humanize(StripId(r.Name))})" : string.Empty),
                }))
            .ToList();
        var model = new JsonObject
        {
            ["name"] = entity.Name,
            ["key"] = $"{service.ResourceName}.{entity.Name}",
            ["route"] = route,
            ["api"] = api,
            ["label"] = Label(settings, entity.Plural, Humanize(entity.Plural)),
            ["singular"] = Label(settings, entity.Name, Humanize(entity.Name)),
            ["display"] = display is null ? null : JsonName(display),
            ["columns"] = new JsonArray([.. columns.Select(c => (JsonNode)Json(c))]),
            ["sortable"] = new JsonArray([.. ListingCodeGen.Sortable(entity).Select(p => (JsonNode)JsonName(p.Name)), "createdAt", "updatedAt"]),
            ["searchable"] = ListingCodeGen.Searchable(entity).Count > 0,
            ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode)f)]),
            ["groups"] = settings?.Groups is { } groups
                ? new JsonArray([.. groups.Select(g => (JsonNode)new JsonObject { ["title"] = g.Title, ["fields"] = new JsonArray([.. g.Fields.Where(known.Contains).Select(f => (JsonNode)Json(f))]) })])
                : null,
            ["children"] = new JsonArray([.. children]),
            ["operations"] = new JsonArray([.. (entity.Operations ?? []).Select(o => (JsonNode)new JsonObject
            {
                ["name"] = o.Name,
                ["label"] = Label(settings, o.Name, Humanize(o.Name)),
                ["route"] = EntityCodeGen.Kebab(o.Name),
                ["params"] = new JsonArray([.. o.Parameters.Select(p => (JsonNode)Field(p, service, services, null))]),
            })]),
        };

        // Only when audited / with a lifecycle, so the model of the rest stays as it was.
        if (entity.IsAudited && service.Definition.Persistence is not null)
        {
            model["audit"] = true;
        }

        if (entity.Access is not null)
        {
            // Who can do each thing, for the page to show each one what's theirs (the services check it anyway); the history, who can change them all.
            var access = new JsonObject();
            foreach (var action in Permissions.Actions(service.Definition, entity))
            {
                var rule = Permissions.Effective(entity, action);
                access[action] = new JsonArray([.. (rule.IsPublic ? [AccessRuleSettings.SignedIn] : (rule.All ?? []).Concat(rule.Own ?? [])).Select(r => (JsonNode)r)]);
            }

            access["history"] = new JsonArray([.. (Permissions.Effective(entity, AccessActions.Update).All ?? []).Select(r => (JsonNode)r)]);
            model["access"] = access;
        }

        if (entity.Lifecycle is { } lifecycle)
        {
            model["lifecycle"] = new JsonObject
            {
                ["field"] = JsonName(lifecycle.Property),
                ["transitions"] = new JsonArray([.. lifecycle.Transitions.Select(x => (JsonNode)new JsonObject
                {
                    ["operation"] = x.Operation,
                    ["from"] = new JsonArray([.. x.From.Select(f => (JsonNode)f)]),
                    ["to"] = x.To,
                })]),
            };
        }

        return model;
    }

    /// <summary>A property as the API carries it: a single-value value object is its value; a reference knows its entity.</summary>
    private static JsonObject Field(PropertyDefinition property, AspireService service, IReadOnlyList<AspireService> services, BackofficeSettings? settings, bool hidden = false)
    {
        var p = PropertyTypes.Flat(property, service.Definition.Types);
        // A reference to a replica (OrderLine.ProductId:Product): picked like any other, from the service that owns it.
        if (p.ReplicaOf is { } replicaOf)
        {
            p = p with { References = replicaOf, ReplicaOf = null };
        }

        var field = new JsonObject
        {
            ["name"] = JsonName(p.Name),
            ["label"] = Label(settings, p.Name, Humanize(p.References is null ? p.Name : p.IsList ? StripIds(p.Name) : StripId(p.Name))),
            ["kind"] = p.References is not null ? "ref"
                : p.Type == PropertyTypes.EnumType ? "enum"
                : p.Type == PropertyTypes.ObjectType ? "object"
                : p.Type.ToLowerInvariant(),
            ["required"] = !p.Nullable,
        };
        if (p.IsList)
        {
            field["list"] = true;
        }

        if (hidden)
        {
            field["hidden"] = true;
        }

        if (p.Enum is { } enumName)
        {
            field["enum"] = enumName;
        }

        if (p.Of is { } type)
        {
            field["type"] = type;
        }

        if (p.References is { } target)
        {
            if (Target(target, service, services) is { } key)
            {
                field["ref"] = key;
                if (property.ReplicaOf is not null)
                {
                    field["replica"] = true;   // another service's: the list can't be filtered by it
                }
            }
            else
            {
                field["kind"] = "guid";   // an entity the backoffice doesn't show: the id
            }
        }

        if (p.Type == "string" && !p.IsList && p.References is null)
        {
            var rules = new JsonObject { ["maxLength"] = ValueRules.MaxLength(p) };
            if (p.Rules?.MinLength is { } min)
            {
                rules["minLength"] = min;
            }

            if (p.Rules?.Format is { } format)
            {
                rules["format"] = format;
            }

            if (p.Rules?.Pattern is { } pattern)
            {
                rules["pattern"] = pattern;
            }

            if (p.Rules?.Example is { } example)
            {
                rules["example"] = example;
            }

            field["rules"] = rules;
        }
        else if (ValueRules.IsNumber(p) && p.Rules is { } numeric && (numeric.Min is not null || numeric.Max is not null))
        {
            var rules = new JsonObject();
            if (numeric.Min is { } min)
            {
                rules["min"] = min;
            }

            if (numeric.Max is { } max)
            {
                rules["max"] = max;
            }

            field["rules"] = rules;
        }

        return field;
    }

    /// <summary>"orders.Customer": the entity a reference points to, in this service or (a replica) in the one that owns it.</summary>
    private static string? Target(string entity, AspireService service, IReadOnlyList<AspireService> services)
    {
        if (service.Definition.Entities.Any(e => e.Name == entity))
        {
            return $"{service.ResourceName}.{entity}";
        }

        var replica = (service.Definition.Replicas ?? []).FirstOrDefault(r => r.Entity == entity);
        var owner = replica is null ? null
            : Shown(services).FirstOrDefault(s => (SameService(s, replica.Service)) && s.Definition.Entities.Any(e => e.Name == entity));
        return owner is null ? null : $"{owner.ResourceName}.{entity}";
    }

    private static bool SameService(AspireService service, string name) =>
        string.Equals(service.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(service.ResourceName, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>What names a row: the one chosen, or its first text (Name, Title...), or nothing (its id).</summary>
    public static string? Display(EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return (entity.Backoffice?.Display is { } chosen && entity.Properties.Any(p => p.Name == chosen && !p.IsList && p.Type != PropertyTypes.ObjectType) ? chosen : null)
               ?? entity.Properties.FirstOrDefault(p => ValueRules.IsText(p) && p.Name is "Name" or "Title" or "FullName" or "DisplayName")?.Name
               ?? entity.Properties.FirstOrDefault(ValueRules.IsText)?.Name;
    }

    /// <summary>The columns of its list when none are chosen.</summary>
    public static IReadOnlyList<string> DefaultColumns(EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return DefaultColumns(entity, Display(entity));
    }

    /// <summary>Columns by default: the display field and the next simple ones (up to five).</summary>
    private static IReadOnlyList<string> DefaultColumns(EntityDefinition entity, string? display)
    {
        var hidden = entity.Backoffice?.Hidden ?? [];
        // What says most of a row first: its references, its enumerations, then its required values.
        var simple = entity.Properties
            .Where(p => !p.IsList && p.Type != PropertyTypes.ObjectType && !hidden.Contains(p.Name) && p.Name != display)
            .OrderBy(p => p.References is not null || p.ReplicaOf is not null ? 0 : p.Type == PropertyTypes.EnumType ? 1 : !p.Nullable ? 2 : 3)
            .Select(p => p.Name);
        return [.. (display is null ? [] : new[] { display }).Concat(simple).Take(5)];
    }

    private static string Json(string property) => JsonName(property);

    /// <summary>The name in the API's JSON (camelCase, as System.Text.Json writes it).</summary>
    public static string JsonName(string property) => JsonNamingPolicy.CamelCase.ConvertName(property);

    internal static string Label(BackofficeSettings? settings, string name, string fallback) =>
        settings?.Labels is { } labels && labels.TryGetValue(name, out var label) && !string.IsNullOrWhiteSpace(label) ? label : fallback;

    /// <summary>"TagIds" → "Tags".</summary>
    private static string StripIds(string name) =>
        name.Length > 3 && name.EndsWith("Ids", StringComparison.Ordinal) ? name[..^3] + "s" : name;

    private static string StripId(string name) =>
        name.Length > 2 && name.EndsWith("Id", StringComparison.Ordinal) ? name[..^2] : name;

    /// <summary>"OrderLine" → "Order line", "CustomerId" → "Customer id".</summary>
    public static string Humanize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var words = WordStart().Split(name).Where(w => w.Length > 0).ToList();
        return words.Count == 0 ? name
            : string.Join(' ', words.Select((w, i) => i == 0 ? w : w.All(char.IsUpper) && w.Length > 1 ? w : w.ToLowerInvariant()));
    }

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordStart();

    // ---------------------------------------------------------------- api/<service>.g.ts

    /// <summary>A typed client of a service: its contracts as TypeScript and a function per endpoint.</summary>
    public static string ApiFile(AspireService service, IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(service);
        var d = service.Definition;
        var routes = GatewayGenerator.Routes(services ?? [service]).Routes;
        var sb = new StringBuilder();
        sb.Append("// <auto-generated>\n")
          .Append(CultureInfo.InvariantCulture, $"//   Generated by \"stratum backoffice\" / \"stratum aspire\" from the stratum.json of {service.Name}. Do not edit: it is regenerated.\n")
          .Append("//   A typed client of its API through the gateway, for the backoffice and for your own pages.\n")
          .Append("// </auto-generated>\n")
          .Append("import { http, type ListQuery, type Page } from \"../http.g\";\n\n");

        foreach (var e in d.Enums ?? [])
        {
            sb.Append(CultureInfo.InvariantCulture, $"export type {e.Name} = {string.Join(" | ", e.Values.Select(v => $"\"{v}\""))};\n\n");
        }

        foreach (var t in (d.Types ?? []).Where(t => !t.IsSingleValue))
        {
            sb.Append(CultureInfo.InvariantCulture, $"export interface {t.Name} {{\n")
              .Append(string.Concat(t.Properties.Select(p => $"  {JsonName(p.Name)}{(p.Nullable ? "?" : string.Empty)}: {TsType(p, d)};\n")))
              .Append("}\n\n");
        }

        foreach (var entity in d.Entities)
        {
            var route = EntityCodeGen.Kebab(entity.Plural);
            var api = routes.Any(r => r.Route == route && r.Service == service) ? $"/api/v1/{route}" : $"/services/{service.ResourceName}/api/v1/{route}";
            var fields = entity.Properties.Select(p => $"  {JsonName(p.Name)}: {TsType(p, d)};\n");
            sb.Append(CultureInfo.InvariantCulture, $"/** Body of POST and PUT {api}. */\nexport interface {entity.Name}Request {{\n{string.Concat(fields)}}}\n\n")
              .Append(CultureInfo.InvariantCulture, $"/** A {entity.Name} as the API returns it. */\nexport interface {entity.Name} extends {entity.Name}Request {{\n  id: string;\n  createdAt: string;\n  updatedAt: string;\n}}\n\n");
            var filters = entity.References.Select(r => $"{JsonName(r.Name)}?: string").ToList();
            var query = filters.Count == 0 ? "ListQuery" : $"ListQuery & {{ {string.Join("; ", filters)} }}";
            sb.Append(CultureInfo.InvariantCulture, $"export const {JsonName(entity.Plural)} = {{\n")
              .Append(CultureInfo.InvariantCulture, $"  path: \"{api}\",\n")
              .Append(CultureInfo.InvariantCulture, $"  list: (query?: {query}): Promise<Page<{entity.Name}>> => http.list<{entity.Name}>(\"{api}\", query),\n")
              .Append(CultureInfo.InvariantCulture, $"  get: (id: string): Promise<{entity.Name}> => http.get<{entity.Name}>(`{api}/${{id}}`),\n")
              .Append(CultureInfo.InvariantCulture, $"  create: (body: {entity.Name}Request): Promise<{entity.Name}> => http.create<{entity.Name}>(\"{api}\", body),\n")
              .Append(CultureInfo.InvariantCulture, $"  update: (id: string, body: {entity.Name}Request): Promise<void> => http.update(`{api}/${{id}}`, body),\n")
              .Append(CultureInfo.InvariantCulture, $"  remove: (id: string): Promise<void> => http.remove(`{api}/${{id}}`),\n");
            foreach (var o in entity.Operations ?? [])
            {
                var body = o.Parameters.Count == 0 ? string.Empty
                    : $", body: {{ {string.Join("; ", o.Parameters.Select(p => $"{JsonName(p.Name)}{(p.Nullable ? "?" : string.Empty)}: {TsType(p, d)}"))} }}";
                sb.Append(CultureInfo.InvariantCulture, $"  {JsonName(o.Name)}: (id: string{body}): Promise<void> => http.post(`{api}/${{id}}/{EntityCodeGen.Kebab(o.Name)}`{(o.Parameters.Count == 0 ? string.Empty : ", body")}),\n");
            }

            sb.Append("};\n\n");
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    private static string TsType(PropertyDefinition property, ServiceDefinition d)
    {
        var p = PropertyTypes.Flat(property, d.Types);
        var single = p.Type.ToLowerInvariant() switch
        {
            _ when p.References is not null => "string",
            PropertyTypes.EnumType => p.Enum ?? "string",
            PropertyTypes.ObjectType => p.Of ?? "unknown",
            "int" or "long" or "decimal" or "double" => "number",
            "bool" => "boolean",
            _ => "string",
        };
        return (p.IsList ? $"{single}[]" : single) + (p.Nullable ? " | null" : string.Empty);
    }

    private static string ApiIndex(IReadOnlyList<AspireService> services) =>
        "// <auto-generated>\n//   Generated by \"stratum backoffice\" / \"stratum aspire\". Do not edit: it is regenerated.\n" +
        "//   import { orders } from \"./stratum/api/index.g\"; await orders.orders.list({ search: \"ana\" });\n// </auto-generated>\n" +
        string.Concat(services.Select(s => $"export * as {Identifier(s.ResourceName)} from \"./{s.ResourceName}.g\";\n")) +
        (services.Count == 0 ? "export {};\n" : string.Empty);

    private static string Identifier(string kebab) =>
        string.Concat(kebab.Split('-').Select((w, i) => i == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]));

    // ---------------------------------------------------------------- AppHost

    /// <summary>Its lines in StratumServices.g.cs: Vite in "aspire run" (npm install first), served by the gateway at /backoffice/.</summary>
    internal static string AppHostLines(string appHostName, IReadOnlyList<AspireService> services, string gatewayVariable, bool deploy = false) =>
        "        // The backoffice (\"stratum backoffice\"): React + Vite, served by the gateway at /backoffice/ (same origin as the API\n" +
        "        // and the session). In \"aspire run\" its dev server (npm install first, hot reload); deployed, its build (npm run build)\n" +
        "        // goes in the gateway's wwwroot/backoffice (\"aspire deploy\" makes it).\n" +
        "        if (builder.ExecutionContext.IsRunMode)\n        {\n" +
        $"            var systemBackoffice = builder.AddViteApp(\"{ResourceName(appHostName, services)}\", \"../{ProjectName(appHostName)}\");\n" +
        $"            {gatewayVariable}.WithEnvironment(\"Gateway__Backoffice__Url\", systemBackoffice.GetEndpoint(\"http\"));\n" +
        "            // Opened at Vite's address (its link in the dashboard), the page goes to the gateway's: the API and the session are there.\n" +
        $"            systemBackoffice.WithEnvironment(\"VITE_GATEWAY_URL\", {gatewayVariable}.GetEndpoint(\"http\"));\n" +
        "        }\n" +
        (deploy
            ? "        else if (deploy is not null)\n        {\n" +
              $"            StratumDeploy.BuildBackoffice(builder, \"../{ProjectName(appHostName)}\");   // its build in the gateway's image\n" +
              "        }\n"
            : string.Empty) +
        "\n";

    private static void Write(string path, string relative, string content, List<string> created, List<string> updated, bool overwrite)
    {
        var existed = File.Exists(path);
        if (existed && (!overwrite || File.ReadAllText(path) == content))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        (existed ? updated : created).Add(relative);
    }
}
