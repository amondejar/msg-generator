using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;
using Stratum.Core.Templating;

namespace Stratum.Core.Generation;

/// <summary>An entity route of the gateway: /api/v1/{Route} → the service that has it.</summary>
public sealed record GatewayRoute(string Route, AspireService Service);

/// <summary>
/// The modular monolith of a system ("stratum monolith"): every service runs inside the gateway as a module, except the
/// ones taken out ("stratum monolith extract"), which run as microservices next to it.
/// </summary>
public sealed record MonolithLayout(IReadOnlySet<string> Extracted)
{
    public static MonolithLayout All { get; } = new(new HashSet<string>(StringComparer.Ordinal));

    /// <summary>Runs inside the gateway's process.</summary>
    public bool IsModule(AspireService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return !Extracted.Contains(service.ResourceName);
    }

    public IReadOnlyList<AspireService> Modules(IReadOnlyList<AspireService> services) => [.. services.Where(IsModule)];

    /// <summary>
    /// The events stay inside the process unless a service outside takes part (publishes or listens): then every module
    /// uses the system's broker too (Kafka / Service Bus), so they reach it.
    /// </summary>
    public bool InProcessEvents(IReadOnlyList<AspireService> services) =>
        !services.Any(s => !IsModule(s) && s.Definition.Messaging is not null);
}

/// <summary>
/// The system's gateway ("stratum gateway"): a YARP project next to the AppHost, the only door for the frontend.
/// <list type="bullet">
/// <item>Its mode is the &lt;StratumGateway&gt; property of the AppHost: proxy (the frontend sends its own token) or bff
/// (the gateway signs the user in and keeps the tokens).</item>
/// <item>GatewayWiring.g.cs and GatewayRoutes.g.cs are regenerated with the AppHost ("stratum aspire"); the rest is
/// created once and is the user's. The .csproj only gets the missing packages added.</item>
/// </list>
/// </summary>
public static partial class GatewayGenerator
{
    public const string Proxy = "proxy";

    public const string Bff = "bff";

    public static readonly IReadOnlyList<string> Modes = [Proxy, Bff];

    public const string YarpVersion = "2.3.0";

    /// <summary>Same line as Microsoft.Extensions.ServiceDiscovery in the services.</summary>
    public const string ServiceDiscoveryYarpVersion = "10.11.0";

    /// <summary>Same as Microsoft.AspNetCore.Authentication.JwtBearer in StratumKit.ServiceDefaults.Authentication.</summary>
    public const string OpenIdConnectVersion = "10.0.15";

    /// <summary>
    /// What OpenID Connect brings through Microsoft.IdentityModel.Tokens is 10.0.2, affected by GHSA-jhxf-6qff-p2jg
    /// (CVE-2026-128145, high): the gateway references the fixed version, as StratumKit.ServiceDefaults.Authentication does.
    /// </summary>
    public const string BclCryptographyVersion = "10.0.16";

    [GeneratedRegex("<StratumGateway>(?<m>[^<]*)</StratumGateway>")]
    private static partial Regex Property();

    /// <summary>The gateway's mode (the AppHost's &lt;StratumGateway&gt;), or null when the system has none.</summary>
    public static string? Mode(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        if (!File.Exists(csproj) || Property().Match(File.ReadAllText(csproj)) is not { Success: true } match)
        {
            return null;
        }

        var mode = match.Groups["m"].Value.Trim().ToLowerInvariant();
        return Modes.Contains(mode) ? mode : null;
    }

    /// <summary>"Shop.Gateway": its folder and project, next to the AppHost.</summary>
    public static string ProjectName(string appHostName) => $"{appHostName}.Gateway";

    /// <summary>Its name in Aspire: "gateway", or "&lt;system&gt;-gateway" when a service is called Gateway.</summary>
    [GeneratedRegex("<StratumMonolith>(?<m>[^<]*)</StratumMonolith>")]
    private static partial Regex MonolithProperty();

    [GeneratedRegex("<StratumExtracted>(?<m>[^<]*)</StratumExtracted>")]
    private static partial Regex ExtractedProperty();

    /// <summary>The services taken out of the monolith (the AppHost's &lt;StratumExtracted&gt;orders;billing&lt;/StratumExtracted&gt;).</summary>
    public static IReadOnlySet<string> Extracted(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && ExtractedProperty().Match(File.ReadAllText(csproj)) is { Success: true } match
            ? match.Groups["m"].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>The system runs as a modular monolith (the AppHost's &lt;StratumMonolith&gt;true&lt;/StratumMonolith&gt;).</summary>
    public static bool Monolith(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && MonolithProperty().Match(File.ReadAllText(csproj)) is { Success: true } match
               && match.Groups["m"].Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The database a module uses in the modular monolith: the system's shared one for a service with its own schema
    /// (one per server: postgres, sqlserver), or its own for a service without (before 0.52); null without a database.
    /// </summary>
    public static string? ModuleDatabase(string appHostName, AspireService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return service.Definition.Persistence is not { } persistence ? null
            : persistence.Schema is null ? $"{service.ResourceName}-db"
            : SharedDatabase(appHostName, persistence.Provider);
    }

    /// <summary>"shop-db" (PostgreSQL) or "shop-sqlserver-db": the database the monolith's modules share.</summary>
    public static string SharedDatabase(string appHostName, string provider) =>
        $"{ServiceName.ToKebab(appHostName)}{(provider == PersistenceSettings.SqlServer ? "-sqlserver" : string.Empty)}-db";

    /// <summary>The services the gateway reaches: all but the workers (no public API: nothing to route to them).</summary>
    public static IEnumerable<AspireService> Behind(IEnumerable<AspireService> services) => services.Where(s => !s.Definition.IsWorker);

    public static string ResourceName(string appHostName, IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.Any(s => s.ResourceName == "gateway") ? $"{ServiceName.ToKebab(appHostName)}-gateway" : "gateway";
    }

    /// <summary>
    /// /api/v1/&lt;entities&gt; of every service, and the routes two services have (left out: they're only reachable
    /// with /services/&lt;name&gt;/api/v1/...).
    /// </summary>
    public static (IReadOnlyList<GatewayRoute> Routes, IReadOnlyList<string> Conflicts) Routes(IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var all = Behind(services)
            .SelectMany(s => s.Definition.Entities.Select(e => new GatewayRoute(EntityCodeGen.Kebab(e.Plural), s)))
            .GroupBy(r => r.Route, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        var routes = all.Where(g => g.Select(r => r.Service.ResourceName).Distinct().Count() == 1).Select(g => g.First()).ToList();
        var conflicts = all.Where(g => g.Select(r => r.Service.ResourceName).Distinct().Count() > 1)
            .Select(g => $"/api/v1/{g.Key} está en {string.Join(" y ", g.Select(r => r.Service.Name).Distinct())}: el gateway no sabe a cuál llevarla. " +
                         $"Llega con /services/<servicio>/api/v1/{g.Key}, o cambia el plural de una de las entidades.")
            .ToList();
        return (routes, conflicts);
    }

    /// <summary>Creates or updates the gateway project; returns the notes for the user (routes left out).</summary>
    internal static IReadOnlyList<string> Generate(
        string root, string appHostName, IReadOnlyList<AspireService> services, string mode, List<string> created, List<string> updated, MonolithLayout? layout = null,
        bool backoffice = false, IReadOnlyList<string>? backofficeRoles = null)
    {
        var monolith = layout is not null;
        var modules = layout?.Modules(services) ?? [];
        if (!Modes.Contains(mode))
        {
            throw new StratumException($"No conozco el modo de gateway '{mode}'. Modos: {Proxy} (el frontend manda su token) o {Bff} (el gateway guarda la sesión).");
        }

        var project = ProjectName(appHostName);
        var (routes, conflicts) = Routes(services);
        var resource = ResourceName(appHostName, services);
        var port = ServiceName.DevPort(appHostName + "Gateway");
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["System"] = appHostName,
            ["gateway-resource"] = resource,
            ["cookie-prefix"] = ServiceName.ToKebab(appHostName),   // 0.81.1: the cookies of each system, by name (localhost shares them)
            ["GatewayMode"] = mode,
            ["GatewayModeComment"] = mode == Bff ? " and the frontend's session (BFF)" : string.Empty,
            ["StratumVersion"] = StratumInfo.Version,
            ["YarpVersion"] = YarpVersion,
            ["ServiceDiscoveryVersion"] = ServiceDiscoveryYarpVersion,
            ["OpenIdConnectVersion"] = OpenIdConnectVersion,
            ["BclCryptographyVersion"] = BclCryptographyVersion,
            ["GatewayPort"] = port.ToString(CultureInfo.InvariantCulture),
            ["GatewayHttpsPort"] = (port + 1000).ToString(CultureInfo.InvariantCulture),
            ["GatewayServices"] = string.Join("\n", Behind(services).OrderBy(s => s.ResourceName, StringComparer.Ordinal)
                .Select(s => $"        [\"{s.ResourceName}\"] = \"https+http://{s.ResourceName}\",")),
            ["GatewayEntityRoutes"] = string.Join("\n", routes.Select(r => $"        (\"{r.Route}\", \"{r.Service.ResourceName}\"),")),
            ["GatewayInProcessEvents"] = layout?.InProcessEvents(services) != false ? "true" : "false",
            ["BackofficeRoles"] = string.Join(", ", (backofficeRoles ?? []).Select(r => $"\"{r}\"")),
            ["GatewayModules"] = string.Join("\n", modules.OrderBy(s => s.ResourceName, StringComparer.Ordinal).Select(s =>
                $"        new(\"{s.ResourceName}\", () => typeof(global::{s.Name}.Api.ServiceOptions).Assembly, " +
                $"{ServiceName.DevPort(s.Name).ToString(CultureInfo.InvariantCulture)}, {(ModuleDatabase(appHostName, s) is { } database ? $"\"{database}\"" : "null")}),")),
        };

        string Render(TemplateFile file, string forMode) =>
            TemplateEngine.Render(file.Content, tokens, feature => feature switch
            {
                "bff" => forMode == Bff,
                "monolith" => monolith,
                "backoffice" => backoffice,
                "backofficeRoles" => backoffice && backofficeRoles is { Count: > 0 },
                _ => throw new StratumException($"Condición desconocida '{feature}' en la plantilla gateway/{file.Path}."),
            }, $"gateway/{file.Path}");

        foreach (var file in TemplateSource.LoadEmbedded("gateway"))
        {
            var relative = file.Path.Replace("__System__", appHostName, StringComparison.Ordinal);
            var path = Path.Combine(root, relative);
            var content = Render(file, mode);
            if (relative.EndsWith(".g.cs", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(content))
            {
                // Only for a mode that's off (GatewayModules.g.cs without "stratum monolith"): it goes.
                if (File.Exists(path))
                {
                    File.Delete(path);
                    updated.Add(relative + " (eliminado)");
                }
            }
            else if (relative.EndsWith(".g.cs", StringComparison.Ordinal))
            {
                Write(path, relative, content, created, updated, overwrite: true);
            }
            else if (relative.EndsWith(".csproj", StringComparison.Ordinal) && File.Exists(path))
            {
                // Packages: the missing ones are added, the other mode's go (OpenID Connect), Stratum's are brought up to this version.
                var existing = File.ReadAllText(path);
                var text = StratumPackageVersions(existing);
                text = ProjectFileMerger.MergeItems(text, content) ?? text;
                text = ProjectFileMerger.RemoveItems(text, Render(file, mode == Bff ? Proxy : Bff), content) ?? text;
                if (text != existing)
                {
                    File.WriteAllText(path, text);
                    updated.Add(relative);
                }
            }
            else
            {
                Write(path, relative, content, created, updated, overwrite: false);
            }
        }

        Modules(root, appHostName, modules, monolith, created, updated);
        if (!monolith)
        {
            return conflicts;
        }

        // A service generated before 0.51 picks its broker without asking: as a module it would look for Kafka.
        var outdated = modules
            .Where(s => s.Definition.Messaging is not null)
            .Where(s => File.Exists(Path.Combine(root, s.RelativeDirectory, "src", $"{s.Name}.Api", "StratumWiring.g.cs"))
                        && !File.ReadAllText(Path.Combine(root, s.RelativeDirectory, "src", $"{s.Name}.Api", "StratumWiring.g.cs")).Contains("UseBroker(", StringComparison.Ordinal))
            .Select(s => s.Name)
            .ToList();
        return outdated.Count == 0 ? conflicts
            : [.. conflicts, $"Actualiza {string.Join(", ", outdated)} (stratum upgrade, o Servicios → Actualizar paquetes en el Studio): su StratumWiring.g.cs es anterior a la 0.51 y, como módulo, buscaría su broker (Kafka / Service Bus) en lugar de usar los eventos del proceso."];
    }

    /// <summary>The import of StratumModules.g.targets in the gateway's project (yours: added once, kept).</summary>
    public const string ModulesImport = "<Import Project=\"StratumModules.g.targets\" Condition=\"Exists('StratumModules.g.targets')\" />";

    /// <summary>
    /// Modular monolith: StratumModules.g.targets references every service's Api project (they run inside the gateway)
    /// and copies their appsettings*.json to modules/&lt;name&gt;/ (each one's content root). Without it, the file goes.
    /// </summary>
    private static void Modules(string root, string appHostName, IReadOnlyList<AspireService> services, bool monolith, List<string> created, List<string> updated)
    {
        var project = ProjectName(appHostName);
        var directory = Path.Combine(root, project);
        var targets = Path.Combine(directory, "StratumModules.g.targets");
        var relativeTargets = $"{project}/StratumModules.g.targets";
        if (!monolith)
        {
            if (File.Exists(targets))
            {
                File.Delete(targets);
                updated.Add(relativeTargets + " (eliminado)");
            }

            return;
        }

        var items = new StringBuilder();
        foreach (var service in services.OrderBy(s => s.ResourceName, StringComparer.Ordinal))
        {
            var api = Path.GetFullPath(Path.Combine(root, service.ApiProject));
            var relativeApi = Path.GetRelativePath(Path.GetFullPath(directory), api);
            var relative = relativeApi.Replace('/', '\\');
            var folder = Path.GetDirectoryName(relativeApi)!.Replace('/', '\\');
            items.Append(CultureInfo.InvariantCulture, $"    <ProjectReference Include=\"{relative}\" />\n")
                 .Append(CultureInfo.InvariantCulture, $"    <Content Include=\"{folder}\\appsettings*.json\" Link=\"modules\\{service.ResourceName}\\%(Filename)%(Extension)\" CopyToOutputDirectory=\"PreserveNewest\" CopyToPublishDirectory=\"PreserveNewest\" />\n");
        }

        var content = $$"""
            <Project>

              <!--
                Generated by "stratum monolith" / "stratum aspire". Do not edit: it is regenerated.
                Modular monolith: every service of the system runs inside the gateway as a module (GatewayModules.g.cs).
              -->

              <ItemGroup>
            {{items}}  </ItemGroup>

              <!-- Each module keeps its own appsettings*.json in modules/<name>/; theirs don't land next to the gateway's. -->
              <Target Name="StratumModuleContent" AfterTargets="GetCopyToPublishDirectoryItems">
                <ItemGroup>
                  <_SourceItemsToCopyToPublishDirectory Remove="@(_SourceItemsToCopyToPublishDirectory)"
                    Condition="!$([System.String]::Copy('%(_SourceItemsToCopyToPublishDirectory.FullPath)').StartsWith('$(MSBuildProjectDirectory)')) and !$([System.String]::Copy('%(_SourceItemsToCopyToPublishDirectory.TargetPath)').Replace('\','/').StartsWith('modules/'))" />
                  <_SourceItemsToCopyToPublishDirectoryAlways Remove="@(_SourceItemsToCopyToPublishDirectoryAlways)"
                    Condition="!$([System.String]::Copy('%(_SourceItemsToCopyToPublishDirectoryAlways.FullPath)').StartsWith('$(MSBuildProjectDirectory)')) and !$([System.String]::Copy('%(_SourceItemsToCopyToPublishDirectoryAlways.TargetPath)').Replace('\','/').StartsWith('modules/'))" />
                </ItemGroup>
              </Target>

            </Project>

            """;
        Write(targets, relativeTargets, content, created, updated, overwrite: true);

        var csproj = Path.Combine(directory, $"{project}.csproj");
        if (File.Exists(csproj) && File.ReadAllText(csproj) is var text && !text.Contains("StratumModules.g.targets", StringComparison.Ordinal))
        {
            var end = text.LastIndexOf("</Project>", StringComparison.Ordinal);
            if (end >= 0)
            {
                var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                File.WriteAllText(csproj, text.Insert(end, $"  <!-- \"stratum monolith\": the services as modules of this process. -->{nl}  {ModulesImport}{nl}{nl}"));
                updated.Add($"{project}/{project}.csproj");
            }
        }
    }

    /// <summary>StratumKit.* packages of an older version → this one (never down).</summary>
    internal static string StratumPackageVersions(string csproj)
    {
        // 0.45–0.47 wrote the new version next to the old one without the closing quote (Version="0.47.00.45.0 />): repaired.
        var repaired = Regex.Replace(csproj,
            "(?<start><PackageReference\\s+Include=\"StratumKit\\.[^\"]+\"\\s+Version=\")\\d+\\.\\d+\\.\\d+(-[0-9A-Za-z.]+)?\\d+\\.\\d+\\.\\d+(-[0-9A-Za-z.]+)?\\s*/>",
            m => m.Groups["start"].Value + StratumInfo.Version + "\" />");
        return Regex.Replace(repaired, "(?<start><PackageReference\\s+Include=\"StratumKit\\.[^\"]+\"\\s+Version=\")(?<version>[^\"]+)(?<end>\")", m =>
            Version.TryParse(m.Groups["version"].Value.Split('-')[0], out var current)
            && Version.TryParse(StratumInfo.Version.Split('-')[0], out var stratum)
            && current < stratum
                ? m.Groups["start"].Value + StratumInfo.Version + m.Groups["end"].Value
                : m.Value);
    }

    internal static void Write(string path, string relative, string content, List<string> created, List<string> updated, bool overwrite)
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

    /// <summary>The gateway's lines in StratumServices.g.cs: it reaches every service, and it's the system's public address.</summary>
    internal static string AppHostLines(string appHostName, IReadOnlyList<AspireService> services, string variable, Func<AspireService, string> serviceVariable, MonolithLayout? layout = null,
        Func<AspireService, string?>? databaseVariable = null)
    {
        var sb = new StringBuilder();
        if (layout is not null)
        {
            sb.Append("        // Modular monolith (\"stratum monolith\"): the gateway runs every service inside its process, as modules.\n")
              .Append("        // The services with their own schema share one database; their events go between them in the process.\n")
              .Append($"        var {variable} = builder.AddProject<Projects.{ProjectName(appHostName).Replace('.', '_')}>(\"{ResourceName(appHostName, services)}\")\n");
            var databases = layout.Modules(services).Where(s => s.Definition.Persistence is not null)
                .Select(s => databaseVariable?.Invoke(s) ?? $"{serviceVariable(s)}Db")
                .Distinct(StringComparer.Ordinal);
            foreach (var database in databases)
            {
                sb.Append($"            .WithReference({database})\n")
                  .Append($"            .WaitFor({database})\n");
            }

            // The modules with "cache": the process gets the system's cache server (ConnectionStrings__cache, read by each module).
            if (layout.Modules(services).Any(s => s.Definition.Features.Cache))
            {
                sb.Append($"            .WithReference({AspireGenerator.CacheVariable})\n")
                  .Append($"            .WaitFor({AspireGenerator.CacheVariable})\n");
            }

            // The services taken out: the gateway's routes reach them, and so do the modules (their replicas' initial load).
            foreach (var outside in services.Where(s => !layout.IsModule(s)))
            {
                sb.Append($"            .WithReference({serviceVariable(outside)})\n");
            }

            // A service outside takes part in the events: the modules use the system's broker too.
            if (!layout.InProcessEvents(services))
            {
                var modules = layout.Modules(services);
                if (modules.Any(s => s.Definition.Messaging?.Broker == MessagingSettings.Kafka))
                {
                    sb.Append("            .WithReference(kafka)\n            .WaitFor(kafka)\n");
                }

                if (modules.Any(s => s.Definition.Messaging?.Broker == MessagingSettings.AzureServiceBus))
                {
                    sb.Append("            .WithReference(serviceBus)\n            .WaitFor(serviceBus)\n");
                }
            }

            sb.Append("            .WithEnvironment(\"Database__MigrateOnStartup\", \"true\")\n")
              .Append("            .WithExternalHttpEndpoints()\n")
              .Append("            .WithHttpHealthCheck(\"/health/ready\");\n\n");
            return sb.ToString();
        }

        sb.Append("        // The gateway (\"stratum gateway\"): the only door for the frontend. /api/v1/<entities> reaches the service\n")
          .Append("        // that has them, /services/<name>/... any service; deployed, it's the only public address.\n")
          .Append($"        var {variable} = builder.AddProject<Projects.{ProjectName(appHostName).Replace('.', '_')}>(\"{ResourceName(appHostName, services)}\")\n");
        foreach (var service in Behind(services))
        {
            sb.Append($"            .WithReference({serviceVariable(service)})\n");
        }

        sb.Append("            .WithExternalHttpEndpoints()\n")
          .Append("            .WithHttpHealthCheck(\"/health/ready\");\n\n");
        return sb.ToString();
    }
}
