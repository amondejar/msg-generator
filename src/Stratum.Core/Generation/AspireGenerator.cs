using System.Security.Cryptography;
using System.Text;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>An Stratum service found under the system root.</summary>
public sealed record AspireService(string RelativeDirectory, ServiceDefinition Definition)
{
    public string Name => Definition.Service.Name;

    public string ResourceName => ServiceName.ToKebab(Name);

    public string ApiProject => $"{RelativeDirectory}/src/{Name}.Api/{Name}.Api.csproj";
}

public sealed record AspireResult(string AppHostName, IReadOnlyList<AspireService> Services, IReadOnlyList<string> Created, IReadOnlyList<string> Updated)
{
    /// <summary>The gateway's mode (proxy or bff), or null when the system has no gateway.</summary>
    public string? Gateway { get; init; }

    /// <summary>The identity provider for development (keycloak), or null.</summary>
    public string? Identity { get; init; }

    /// <summary>The system has its backoffice ("stratum backoffice"), served by the gateway at /backoffice/.</summary>
    public bool Backoffice { get; init; }

    /// <summary>The system has its public web ("stratum web"), designed with Lienzo and served by the gateway at /.</summary>
    public bool Web { get; init; }

    /// <summary>The public address of the system's server ("stratum deploy add docker --public-url"), or null.</summary>
    public string? PublicUrl { get; init; }

    /// <summary>Whether Grafana goes with the system on its server ("stratum deploy monitoring on").</summary>
    public bool Monitoring { get; init; }

    /// <summary>The backups of the system's server ("stratum deploy backups on"), or null.</summary>
    public ServerBackups? Backups { get; init; }

    /// <summary>Things to know (routes of the gateway left out...).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>The services run inside the gateway as modules ("stratum monolith").</summary>
    public bool Monolith { get; init; }

    /// <summary>The services taken out of the monolith ("stratum monolith extract"): microservices next to it.</summary>
    public IReadOnlySet<string> Extracted { get; init; } = new HashSet<string>();
}

/// <summary>
/// Generates an Aspire AppHost that runs every Stratum service under a folder, with their databases.
/// <list type="bullet">
/// <item><c>StratumServices.g.cs</c> and the system <c>.slnx</c> are regenerated on every run (Stratum owns them).</item>
/// <item><c>AppHost.cs</c>, settings and launch profile are created once: they are yours.</item>
/// <item>The AppHost .csproj only gets the missing references added.</item>
/// </list>
/// </summary>
public static class AspireGenerator
{
    /// <summary>Latest 13.x: the line validated with .NET 10. Bump with "aspire update" when you want to.</summary>
    public const string AspireVersion = "13.6.5";

    /// <summary>Aspire.Hosting.Azure.Sql has no 13.6.5.</summary>
    public const string AspireAzureSqlVersion = "13.6.4";

    /// <summary>The cache server of the services with "cache" (stratum.json): Redis by default, Valkey or Garnet (same protocol).</summary>
    public const string CacheRedis = "redis";

    public const string CacheValkey = "valkey";

    public const string CacheGarnet = "garnet";

    public static readonly IReadOnlyList<string> CacheStores = [CacheRedis, CacheValkey, CacheGarnet];

    /// <summary>Its variable in StratumServices.g.cs (the gateway of a monolith references it too).</summary>
    internal const string CacheVariable = "systemCache";

    /// <summary>The cache server chosen for the system (the AppHost's &lt;StratumCache&gt;), or null (Redis).</summary>
    public static string? CacheStore(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && System.Text.RegularExpressions.Regex.Match(File.ReadAllText(csproj), "<StratumCache>(?<s>[^<]*)</StratumCache>") is { Success: true } match
               && CacheStores.FirstOrDefault(c => c.Equals(match.Groups["s"].Value.Trim(), StringComparison.OrdinalIgnoreCase)) is { } store
            ? store
            : null;
    }

    /// <summary>Some service caches (feature "cache"): the system runs a cache server.</summary>
    public static bool UsesCache(IReadOnlyList<AspireService> services) =>
        services.Any(s => s.Definition.Features.Cache);

    /// <summary>"Aspire.Hosting.Redis" / ".Valkey" / ".Garnet".</summary>
    public static string CachePackage(string? store) => store switch
    {
        CacheValkey => "Aspire.Hosting.Valkey",
        CacheGarnet => "Aspire.Hosting.Garnet",
        _ => "Aspire.Hosting.Redis",
    };

    private static string CacheMethod(string? store) => store switch
    {
        CacheValkey => "AddValkey",
        CacheGarnet => "AddGarnet",
        _ => "AddRedis",
    };

    /// <summary>
    /// ".WithContainerRuntimeArgs("--label", "stratum.apphost=Shop.AppHost")": the system's database server is told apart
    /// from any other container (stopped leftovers after restarting Docker, other systems) by Stratum's tools.
    /// </summary>
    private static string ServerLabel(string appHostName) =>
        $".WithContainerRuntimeArgs(\"--label\", \"{ContainerDatabase.AppHostLabel}={appHostName}.AppHost\")";

    /// <summary>
    /// The system's .gitattributes (created once; yours after that): what Stratum generates is folded in GitHub's
    /// pull requests, so the review shows the models and your code.
    /// </summary>
    internal const string GitAttributes = """
        # Generated by Stratum from the models (stratum.json): GitHub folds it in pull requests, so the review shows what matters.
        # "stratum verify" checks in CI that it is what the models generate; "stratum merge" rebuilds it after a git merge.
        *.g.cs                           linguist-generated=true
        *.g.ts                           linguist-generated=true
        *.g.tsx                          linguist-generated=true
        *.g.css                          linguist-generated=true
        *.g.md                           linguist-generated=true
        **/Migrations/*.Designer.cs      linguist-generated=true
        **/Migrations/*ModelSnapshot.cs  linguist-generated=true
        *.Web/Lienzo/**                  linguist-generated=true
        *.Web/wwwroot/lienzo/**          linguist-generated=true
        *.Web/diseno/datos.json          linguist-generated=true

        """;

    /// <summary>Where "aspire deploy" can take the system ("stratum deploy").</summary>
    public const string DeployDocker = "docker";

    public const string DeployAzure = "azure";

    public static readonly IReadOnlyList<string> DeployTargets = [DeployDocker, DeployAzure];

    /// <summary>The deploy targets of the system: the &lt;StratumDeploy&gt; property of its AppHost (none without it).</summary>
    public static IReadOnlyList<string> Deploy(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        if (!File.Exists(csproj) || System.Text.RegularExpressions.Regex.Match(File.ReadAllText(csproj), "<StratumDeploy>(?<t>[^<]*)</StratumDeploy>") is not { Success: true } match)
        {
            return [];
        }

        return [.. DeployTargets.Where(t => match.Groups["t"].Value.Split(';', ',', ' ').Contains(t, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>
    /// The system's public address on its own server ("stratum deploy add docker --public-url"): the &lt;StratumPublicUrl&gt;
    /// of its AppHost, or null. With it, "aspire deploy" with Docker puts Caddy (HTTPS) in front of the gateway, Keycloak at /auth
    /// and the backoffice's build in the gateway.
    /// </summary>
    public static string? PublicUrl(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && System.Text.RegularExpressions.Regex.Match(File.ReadAllText(csproj), "<StratumPublicUrl>(?<u>[^<]*)</StratumPublicUrl>") is { Success: true } match
               && match.Groups["u"].Value.Trim() is { Length: > 0 } url
            ? url
            : null;
    }

    /// <summary>Whether Grafana goes with the system on its server ("stratum deploy monitoring on"): &lt;StratumMonitoring&gt;.</summary>
    public static bool Monitoring(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && File.ReadAllText(csproj).Contains("<StratumMonitoring>true</StratumMonitoring>", StringComparison.Ordinal);
    }

    /// <summary>https://host, without a port or a path: the server's public address (Let's Encrypt needs a name, not an IP).</summary>
    public static string NormalizePublicUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new StratumException($"La dirección pública '{url}' no vale: tiene que ser https://<nombre>, sin ruta (por ejemplo https://1-2-3-4.sslip.io con la IP de tu servidor, o https://tienda.midominio.com).");
        }

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            var dashed = uri.HostNameType == UriHostNameType.IPv4 ? uri.Host.Replace('.', '-') : "<tu-ip>";
            throw new StratumException($"La dirección pública necesita un nombre, no una IP: el certificado HTTPS (Let's Encrypt) se pide para un nombre. Sin dominio propio, usa https://{dashed}.sslip.io (apunta solo a tu IP).");
        }

        return uri.IsDefaultPort
            ? $"https://{uri.Host.ToLowerInvariant()}"
            : throw new StratumException($"La dirección pública '{url}' lleva puerto: en el servidor, Caddy atiende en los puertos 80 y 443 (los que usa Let's Encrypt). Quita el puerto.");
    }

    /// <summary>Why a target doesn't fit the system (null when it does).</summary>
    public static string? DeployProblem(string target, IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!DeployTargets.Contains(target))
        {
            return $"No conozco el destino '{target}'. Destinos: {string.Join(", ", DeployTargets)}.";
        }

        if (services.Where(s => s.Definition.UsesMongo).Select(s => s.Name).ToList() is { Count: > 0 } mongo)
        {
            return $"{string.Join(", ", mongo)} usa{(mongo.Count == 1 ? string.Empty : "n")} MongoDB, y stratum deploy todavía no lo despliega: su contenedor de desarrollo no tiene contraseña. " +
                   "Despliega esos servicios por tu cuenta con un MongoDB en modo réplica (o MongoDB Atlas) en ConnectionStrings__Database.";
        }

        return target == DeployDocker && UsesServiceBus(services)
            ? "Azure Service Bus no funciona en Docker Compose (su emulador es solo para desarrollo): despliega en Azure, o usa Kafka en los servicios que quieras llevar a Docker."
            : null;
    }

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", ".git", ".vs", ".idea", "artifacts", "TestResults",
    };

    /// <summary>
    /// Subfolders to look into for services: the ones you can't open (Windows protects some in your user folder, such as
    /// "Temporary Internet Files"), links (junctions, which also make loops) and hidden or system ones are left out.
    /// </summary>
    internal static IEnumerable<string> Subdirectories(string directory)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(directory, "*", SafeEnumeration)];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return [];
        }
    }

    private static readonly EnumerationOptions SafeEnumeration = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
    };

    /// <param name="skipped">Receives the stratum.json files that could not be read (another tool's file, or broken):
    /// they are left out instead of failing the whole discovery.</param>
    public static IReadOnlyList<AspireService> Discover(string root, int maxDepth = 5, ICollection<string>? skipped = null)
    {
        var rootFull = Path.GetFullPath(root);
        var found = new List<AspireService>();
        Walk(rootFull, 0);

        // Services in other folders, listed in stratum.workspace.json.
        foreach (var directory in WorkspaceFile.ExternalServices(rootFull))
        {
            if (ServiceGenerator.FindDefinition(directory) is not { } definitionFile || TryRead(definitionFile) is not { } definition)
            {
                continue;
            }

            var relative = Path.GetRelativePath(rootFull, directory).Replace('\\', '/');
            var service = new AspireService(relative, definition);
            if (File.Exists(Path.Combine(rootFull, service.ApiProject)) && !found.Any(f => f.RelativeDirectory == relative))
            {
                found.Add(service);
            }
        }

        return [.. found.OrderBy(s => s.RelativeDirectory, StringComparer.Ordinal)];

        void Walk(string directory, int depth)
        {
            if (directory != rootFull && ServiceGenerator.FindDefinition(directory) is { } definitionPath)
            {
                if (TryRead(definitionPath) is not { } definition)
                {
                    return;
                }

                var relative = Path.GetRelativePath(rootFull, directory).Replace('\\', '/');
                var service = new AspireService(relative, definition);

                if (File.Exists(Path.Combine(rootFull, service.ApiProject)))
                {
                    found.Add(service);
                }

                return; // services don't contain other services
            }

            if (depth >= maxDepth)
            {
                return;
            }

            foreach (var child in Subdirectories(directory))
            {
                if (!SkippedFolders.Contains(Path.GetFileName(child)) && !Path.GetFileName(child).StartsWith('.') && !child.EndsWith(".AppHost", StringComparison.Ordinal))
                {
                    Walk(child, depth + 1);
                }
            }
        }

        ServiceDefinition? TryRead(string path)
        {
            try
            {
                return ServiceGenerator.Deserialize(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is StratumException or IOException or UnauthorizedAccessException)
            {
                skipped?.Add($"{path}: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Name for the system's AppHost: the existing one ("Shop" for Shop.AppHost) so it is updated instead of
    /// creating a second one; otherwise the folder name.
    /// </summary>
    public static string DefaultSystemName(string root)
    {
        var full = Path.GetFullPath(root);
        var existing = Directory.Exists(full)
            ? Directory.EnumerateDirectories(full, "*.AppHost").Select(Path.GetFileName).Order(StringComparer.Ordinal).FirstOrDefault()
            : null;
        if (existing is not null)
        {
            return existing[..^".AppHost".Length];
        }

        try
        {
            return ServiceName.Normalize(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar)));
        }
        catch (StratumException)
        {
            return "System";
        }
    }

    /// <param name="deploy">Deploy targets to set (null keeps the ones the AppHost has).</param>
    /// <param name="gateway">The gateway's mode (proxy or bff), "none" to take it out; null keeps the AppHost's.</param>
    /// <param name="identity">"keycloak" for a local identity provider in "aspire run", "none" to take it out; null keeps the AppHost's.</param>
    /// <param name="cache">The cache server (redis, valkey or garnet) of the services with "cache"; null keeps the AppHost's.</param>
    /// <param name="publicUrl">The public address of the system's server (Docker), "none" to take it out; null keeps the AppHost's.</param>
    /// <param name="monitoring">Grafana on the system's server (it needs the public address); null keeps the AppHost's.</param>
    /// <param name="backups">The backups of the system's server, <see cref="ServerBackups.Off"/> to take them out; null keeps the AppHost's.</param>
    /// <param name="web">The public web, designed with Lienzo; null keeps the AppHost's.</param>
    /// <param name="runLienzo">False: the web's code isn't touched, only its data ("stratum verify", over a copy).</param>
    public static AspireResult Generate(
        string root, string appHostName, IReadOnlyList<AspireService> services, IReadOnlyList<string>? deploy = null, string? gateway = null, string? identity = null,
        bool? monolith = null, IReadOnlyCollection<string>? extracted = null, string? cache = null, bool? backoffice = null, string? publicUrl = null, bool? monitoring = null, ServerBackups? backups = null,
        bool? web = null, bool runLienzo = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ServiceName.Validate(appHostName);

        if (services.Count == 0)
        {
            throw new StratumException($"No se encontró ningún servicio Stratum (stratum.json) bajo '{Path.GetFullPath(root)}'.");
        }

        var duplicated = services.GroupBy(s => s.ResourceName).FirstOrDefault(g => g.Count() > 1);
        if (duplicated is not null)
        {
            throw new StratumException($"Hay varios servicios llamados '{duplicated.Key}': {string.Join(", ", duplicated.Select(s => s.RelativeDirectory))}.");
        }

        deploy = [.. DeployTargets.Where((deploy ?? Deploy(root, appHostName)).Contains)];
        foreach (var target in deploy)
        {
            if (DeployProblem(target, services) is { } problem)
            {
                throw new StratumException(problem);
            }
        }

        var gatewayRequested = gateway;
        gateway = gateway is null ? GatewayGenerator.Mode(root, appHostName)
            : gateway.Trim().ToLowerInvariant() is "" or "none" or "off" ? null
            : GatewayGenerator.Modes.Contains(gateway.Trim().ToLowerInvariant()) ? gateway.Trim().ToLowerInvariant()
            : throw new StratumException($"No conozco el modo de gateway '{gateway}'. Modos: {string.Join(", ", GatewayGenerator.Modes)}.");

        // Modular monolith ("stratum monolith"): the services run inside the gateway, so it needs one (proxy by default).
        var asMonolith = monolith ?? GatewayGenerator.Monolith(root, appHostName);
        var outside = (extracted ?? GatewayGenerator.Extracted(root, appHostName)).ToHashSet(StringComparer.Ordinal);
        if (outside.FirstOrDefault(name => !services.Any(s => s.ResourceName == name)) is { } unknown)
        {
            if (extracted is not null)
            {
                throw new StratumException($"No hay ningún servicio '{unknown}' en el sistema: {string.Join(", ", services.Select(s => s.ResourceName))}.");
            }

            outside.RemoveWhere(name => !services.Any(s => s.ResourceName == name));   // a service that left the system
        }

        if (asMonolith && services.Where(s => s.Definition.UsesMongo && !outside.Contains(s.ResourceName)).Select(s => s.ResourceName).ToList() is { Count: > 0 } mongoModules)
        {
            throw new StratumException($"{string.Join(", ", mongoModules)}: un servicio con MongoDB todavía no puede ser un módulo del monolito. Déjalo fuera (stratum monolith extract {mongoModules[0]}) o vuelve a microservicios (stratum monolith off).");
        }

        if (asMonolith && outside.Count == services.Count)
        {
            throw new StratumException("Con todos los servicios fuera, el monolito se queda vacío: vuelve a microservicios (stratum monolith off).");
        }

        var layout = asMonolith ? new MonolithLayout(outside) : null;
        if (asMonolith && gateway is null)
        {
            gateway = gatewayRequested is not null && gatewayRequested.Trim().ToLowerInvariant() is "" or "none" or "off"
                ? throw new StratumException("El sistema es un monolito modular: sus servicios corren dentro del gateway, así que no se puede quitar. Primero: stratum monolith off.")
                : GatewayGenerator.Proxy;
        }

        identity = identity is null ? IdentityGenerator.Mode(root, appHostName)
            : identity.Trim().ToLowerInvariant() is "" or "none" or "off" ? null
            : identity.Trim().Equals(IdentityGenerator.Keycloak, StringComparison.OrdinalIgnoreCase) ? IdentityGenerator.Keycloak
            : throw new StratumException($"No conozco el proveedor de identidad '{identity}'. Hay: {IdentityGenerator.Keycloak} (o none para quitarlo).");

        cache = cache is null ? CacheStore(root, appHostName)
            : CacheStores.FirstOrDefault(c => c.Equals(cache.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? throw new StratumException($"No conozco el servidor de caché '{cache}'. Hay: {string.Join(", ", CacheStores)}.");

        // The backoffice ("stratum backoffice") is served by the gateway: it brings one, in BFF mode when there is an
        // identity provider (the gateway signs the user in and keeps the session).
        var withBackoffice = backoffice ?? BackofficeGenerator.Enabled(root, appHostName);
        if (withBackoffice)
        {
            if (gateway is null)
            {
                gateway = gatewayRequested is not null && gatewayRequested.Trim().ToLowerInvariant() is "" or "none" or "off"
                    ? throw new StratumException("El backoffice lo sirve el gateway, así que no se puede quitar. Primero: stratum backoffice off.")
                    : identity is not null ? GatewayGenerator.Bff : GatewayGenerator.Proxy;
            }
            else if (gateway == GatewayGenerator.Proxy && identity is not null)
            {
                throw new StratumException("El backoffice inicia sesión a través del gateway en modo BFF, y el gateway está en modo proxy (el frontend manda su propio token). " +
                                           "Pásalo a BFF con stratum gateway on bff (cambia también cómo inicia sesión tu frontend) o quita el backoffice (stratum backoffice off).");
            }
        }

        // The public web ("stratum web") is served by the gateway too, and signs in the same way.
        var withWeb = web ?? WebGenerator.Enabled(root, appHostName);
        if (withWeb)
        {
            if (gateway is null)
            {
                gateway = gatewayRequested is not null && gatewayRequested.Trim().ToLowerInvariant() is "" or "none" or "off"
                    ? throw new StratumException("La web la sirve el gateway, así que no se puede quitar. Primero: stratum web off.")
                    : identity is not null ? GatewayGenerator.Bff : GatewayGenerator.Proxy;
            }
            else if (gateway == GatewayGenerator.Proxy && identity is not null)
            {
                throw new StratumException("En la web se inicia sesión a través del gateway en modo BFF, y el gateway está en modo proxy (el frontend manda su propio token). " +
                                           "Pásalo a BFF con stratum gateway on bff (cambia también cómo inicia sesión tu frontend) o quita la web (stratum web off).");
            }

            if (web == true && WebData.Shown(services).Count == 0)
            {
                throw new StratumException("Todavía no hay entidades con API que enseñar en una web: créalas primero.");
            }
        }

        // On a server of yours ("stratum deploy add docker --public-url"): Docker, and the gateway as the only public door.
        var publicUrlRequested = publicUrl is not null && publicUrl.Trim().ToLowerInvariant() is not ("" or "none" or "off");
        publicUrl = publicUrl is null ? PublicUrl(root, appHostName)
            : publicUrlRequested ? NormalizePublicUrl(publicUrl)
            : null;
        if (publicUrl is not null && !deploy.Contains(DeployDocker))
        {
            publicUrl = publicUrlRequested
                ? throw new StratumException("La dirección pública es la del servidor donde despliegas con Docker: stratum deploy add docker --public-url " + publicUrl + ".")
                : null;   // Docker left the targets: the address goes with it
        }

        if (publicUrl is not null && gateway is null)
        {
            publicUrl = publicUrlRequested
                ? throw new StratumException("En el servidor, la única puerta pública es el gateway (Caddy pone el HTTPS delante de él): actívalo primero con stratum gateway on.")
                : null;
        }

        // Grafana on the server ("stratum deploy monitoring on"): behind Caddy, so only with the public address.
        var withMonitoring = monitoring ?? Monitoring(root, appHostName);
        if (withMonitoring && publicUrl is null)
        {
            withMonitoring = monitoring == true
                ? throw new StratumException("La monitorización (Grafana) va en tu servidor, detrás de Caddy: primero stratum deploy add docker --public-url https://<nombre>.")
                : false;   // the server left: the monitoring goes with it
        }

        // The backups ("stratum deploy backups on"): of the PostgreSQL of the system on its server.
        var requested = backups;
        string? uncovered = null;
        backups ??= ServerBackups.Of(root, appHostName);
        if (backups is { KeepDays: 0 })
        {
            backups = null;
        }

        if (backups is not null)
        {
            var databases = services.Where(s => s.Definition.Persistence is not null).ToList();
            var problem = publicUrl is null ? "Las copias de seguridad son del sistema en tu servidor: primero stratum deploy add docker --public-url https://<nombre>."
                : !databases.Any(s => s.Definition.Persistence!.Provider == PersistenceSettings.Postgres) ? "Las copias de seguridad son de PostgreSQL, y ningún servicio lo usa."
                : null;
            if (problem is not null)
            {
                backups = requested is null ? null : throw new StratumException(problem);
            }
            else
            {
                backups = backups.Checked();
                if (databases.Where(s => s.Definition.Persistence!.Provider != PersistenceSettings.Postgres).Select(s => s.Definition.Service.Name).ToList() is { Count: > 0 } others)
                {
                    uncovered = $"Las copias de seguridad son solo de PostgreSQL. Se quedan fuera los datos de {string.Join(", ", others)}, que usan otra base de datos.";
                }
            }
        }

        var appHost = $"{appHostName}.AppHost";
        var created = new List<string>();
        var updated = new List<string>();

        void CreateOnce(string relative, string content)
        {
            var path = Path.Combine(root, relative);
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                created.Add(relative);
            }
        }

        void Overwrite(string relative, string content)
        {
            var path = Path.Combine(root, relative);
            var existed = File.Exists(path);
            if (!existed || File.ReadAllText(path) != content)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                (existed ? updated : created).Add(relative);
            }
        }

        // Before anything else is written: the first time it needs Lienzo, and without it the system stays as it was.
        var webNotes = withWeb ? WebGenerator.Generate(root, appHostName, services, gateway!, identity, runLienzo, created, updated) : [];

        var csprojPath = $"{appHost}/{appHost}.csproj";
        var csproj = Csproj(root, appHostName, services, deploy, gateway, identity, layout, cache, withBackoffice, publicUrl, withMonitoring, backups, withWeb);
        if (File.Exists(Path.Combine(root, csprojPath)))
        {
            // Services that left the system (removed or moved): their *.Api project references go too.
            // Other references the user added to the AppHost are kept.
            var full = Path.Combine(root, csprojPath);
            var existing = File.ReadAllText(full);
            var current = System.Text.RegularExpressions.Regex.Matches(csproj, "<ProjectReference Include=\"(?<p>[^\"]+)\"")
                .Select(m => m.Groups["p"].Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cleaned = System.Text.RegularExpressions.Regex.Replace(
                existing,
                "[ \t]*<ProjectReference Include=\"(?<p>[^\"]+\\.(Api|Gateway|Web)\\.csproj)\"\\s*/>[ \t]*\r?\n?",
                m => current.Contains(m.Groups["p"].Value) ? m.Value : string.Empty);

            // The gateway ("stratum gateway"): its mode in <StratumGateway>.
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*(<!-- The gateway[^>]*-->[ \t]*\r?\n[ \t]*)?<StratumGateway>[^<]*</StratumGateway>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumIdentity>[^<]*</StratumIdentity>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumMonolith>[^<]*</StratumMonolith>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumExtracted>[^<]*</StratumExtracted>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumCache>[^<]*</StratumCache>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumBackoffice>[^<]*</StratumBackoffice>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumWeb>[^<]*</StratumWeb>[ \t]*\r?\n?", string.Empty);
            if (!withBackoffice)
            {
                cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<PackageReference Include=\"Aspire\\.Hosting\\.JavaScript\"[^>]*/>[ \t]*\r?\n?", string.Empty);
            }
            if (UsesCache(services))
            {
                // Another cache server chosen ("stratum cache store"): its package replaces the previous one.
                var keep = CachePackage(cache);
                cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned,
                    "[ \t]*<PackageReference Include=\"(?<p>Aspire\\.Hosting\\.(Redis|Valkey|Garnet))\"[^>]*/>[ \t]*\r?\n?",
                    m => m.Groups["p"].Value == keep ? m.Value : string.Empty);
            }

            var extractedValue = asMonolith && outside.Count > 0 ? string.Join(';', outside.Order(StringComparer.Ordinal)) : null;
            foreach (var (property, value) in new[] { ("StratumExtracted", extractedValue), ("StratumMonolith", asMonolith ? "true" : null), ("StratumIdentity", identity), ("StratumGateway", gateway), ("StratumCache", cache), ("StratumBackoffice", withBackoffice ? "true" : null), ("StratumWeb", withWeb ? "true" : null) })
            {
                if (value is not null
                    && System.Text.RegularExpressions.Regex.Match(cleaned, "([ \t]*)<OutputType>Exe</OutputType>(\r?\n)") is { Success: true } exeLine)
                {
                    cleaned = cleaned.Insert(exeLine.Index + exeLine.Length, $"{exeLine.Groups[1].Value}<{property}>{value}</{property}>{exeLine.Groups[2].Value}");
                }
            }

            // Deploy targets ("stratum deploy"): their packages and the <StratumDeploy> property follow the targets.
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned,
                "[ \t]*<PackageReference Include=\"Aspire\\.Hosting\\.(Docker|Azure\\.AppContainers|Azure\\.PostgreSQL|Azure\\.Sql)\"[^>]*/>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumDeploy>[^<]*</StratumDeploy>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumPublicUrl>[^<]*</StratumPublicUrl>[ \t]*\r?\n?", string.Empty);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<StratumMonitoring>[^<]*</StratumMonitoring>[ \t]*\r?\n?", string.Empty);
            if (withMonitoring
                && System.Text.RegularExpressions.Regex.Match(cleaned, "([ \t]*)<OutputType>Exe</OutputType>(\r?\n)") is { Success: true } monitoringLine)
            {
                cleaned = cleaned.Insert(monitoringLine.Index + monitoringLine.Length, $"{monitoringLine.Groups[1].Value}<StratumMonitoring>true</StratumMonitoring>{monitoringLine.Groups[2].Value}");
            }
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "[ \t]*<(?<p>StratumBackups|StratumBackupsCopy)>[^<]*</\\k<p>>[ \t]*\r?\n?", string.Empty);
            if (backups is not null
                && System.Text.RegularExpressions.Regex.Match(cleaned, "([ \t]*)<OutputType>Exe</OutputType>(\r?\n)") is { Success: true } backupsLine)
            {
                cleaned = cleaned.Insert(backupsLine.Index + backupsLine.Length, backups.Properties(backupsLine.Groups[1].Value, backupsLine.Groups[2].Value));
            }
            if (publicUrl is not null
                && System.Text.RegularExpressions.Regex.Match(cleaned, "([ \t]*)<OutputType>Exe</OutputType>(\r?\n)") is { Success: true } urlLine)
            {
                cleaned = cleaned.Insert(urlLine.Index + urlLine.Length, $"{urlLine.Groups[1].Value}<StratumPublicUrl>{publicUrl}</StratumPublicUrl>{urlLine.Groups[2].Value}");
            }

            if (deploy.Count > 0
                && System.Text.RegularExpressions.Regex.Match(cleaned, "([ \t]*)<OutputType>Exe</OutputType>(\r?\n)") is { Success: true } exe)
            {
                cleaned = cleaned.Insert(exe.Index + exe.Length, $"{exe.Groups[1].Value}<StratumDeploy>{string.Join(';', deploy)}</StratumDeploy>{exe.Groups[2].Value}");
            }

            // AppHosts from before 0.35.1: opt out of a Directory.Packages.props found in a parent folder (NU1008).
            if (!cleaned.Contains("<ManagePackageVersionsCentrally>", StringComparison.Ordinal)
                && System.Text.RegularExpressions.Regex.Match(cleaned, "([ \t]*)<OutputType>Exe</OutputType>(\r?\n)") is { Success: true } output)
            {
                var indent = output.Groups[1].Value;
                var nl = output.Groups[2].Value;
                cleaned = cleaned.Insert(output.Index + output.Length,
                    $"{indent}<!-- Its packages carry their versions: a Directory.Packages.props in a parent folder doesn't apply. -->{nl}" +
                    $"{indent}<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>{nl}");
            }

            if (cleaned != existing)
            {
                File.WriteAllText(full, cleaned);
            }

            ProjectFileMerger.Merge(full, csproj);
            if (File.ReadAllText(full) != existing)   // some lines go and come back the same
            {
                updated.Add(csprojPath);
            }
        }
        else
        {
            CreateOnce(csprojPath, csproj);
        }

        CreateOnce($"{appHost}/AppHost.cs", AppHostProgram(services));
        CreateOnce($"{appHost}/appsettings.json", AppSettings);
        CreateOnce($"{appHost}/Properties/launchSettings.json", LaunchSettings(appHostName));
        CreateOnce(".aspire/settings.json", $$"""
            {
              "appHostPath": "../{{appHost}}/{{appHost}}.csproj"
            }

            """);
        // The AppHost restores every service from the system root: NuGet only sees nuget.config files from there
        // upwards, so a service's local Stratum.* source ("stratum new --package-source") must also exist at the root.
        var serviceConfig = services
            .Select(s => Path.Combine(root, s.RelativeDirectory, "nuget.config"))
            .FirstOrDefault(File.Exists);
        if (serviceConfig is not null && !(StratumInfo.IsPublished && File.ReadAllText(serviceConfig).Contains("Generated by \"stratum", StringComparison.Ordinal)))
        {
            CreateOnce("nuget.config", File.ReadAllText(serviceConfig));
        }

        // And the packages that came with the stratum tool (~/.stratum/packages), for services without a nuget.config.
        // Once Stratum.* is on nuget.org, a root nuget.config that only served the local packages goes away.
        if (StratumInfo.IsPublished && StratumPackages.LocalSource() is null && StratumPackages.RemoveLocalOnlyConfig(Path.Combine(root, "nuget.config")))
        {
            updated.Add("nuget.config (eliminado: Stratum.* ya está en nuget.org)");
        }
        else if (StratumPackages.LocalSource() is { } source)
        {
            var rootConfig = Path.Combine(root, "nuget.config");
            if (File.Exists(rootConfig) && ProjectFileMerger.RenameStratumPackages(File.ReadAllText(rootConfig)) is { } renamedConfig)
            {
                File.WriteAllText(rootConfig, renamedConfig);   // Stratum.* → StratumKit.* (0.36.1)
            }

            var existed = File.Exists(rootConfig);
            if (StratumPackages.EnsureSource(rootConfig, source))
            {
                (existed ? updated : created).Add("nuget.config");
            }
        }

        var backofficeRoles = withBackoffice ? WorkspaceFile.Load(root).BackofficeRoles : null;
        IReadOnlyList<string> notes = gateway is null ? [] : GatewayGenerator.Generate(root, appHostName, services, gateway, created, updated, layout, withBackoffice, backofficeRoles);
        if (withBackoffice)
        {
            BackofficeGenerator.Generate(root, appHostName, services, gateway!, created, updated);
        }

        notes = [.. notes, .. webNotes];
        var secret = identity is null ? null : IdentityGenerator.Generate(root, appHostName, services, created, updated, backofficeRoles);
        if (identity is not null)
        {
            notes = [.. notes, .. IdentityGenerator.RegistrationNotes(root, appHostName, services, withBackoffice)];
        }

        CreateOnce(".gitattributes", GitAttributes);
        if (publicUrl is not null)
        {
            // The Caddyfile is yours, created once; one Stratum wrote and nobody changed is brought up to date (Grafana's route).
            var caddyfile = $"{appHost}/{ServerDeploy.CaddyfilePath}";
            var caddyfilePath = Path.Combine(root, caddyfile);
            if (File.Exists(caddyfilePath) && ServerDeploy.IsUntouchedCaddyfile(File.ReadAllText(caddyfilePath), appHostName))
            {
                Overwrite(caddyfile, ServerDeploy.Caddyfile(appHostName));
            }
            else
            {
                CreateOnce(caddyfile, ServerDeploy.Caddyfile(appHostName));
            }

            if (withMonitoring && !File.ReadAllText(caddyfilePath).Contains("GRAFANA_URL", StringComparison.Ordinal))
            {
                notes = [.. notes, $"{caddyfile} es tuyo y no tiene la ruta de Grafana: añade dentro del sitio \"@grafana path /grafana /grafana/*\" y \"handle @grafana {{ reverse_proxy {{$GRAFANA_URL}} }}\" (antes del handle del gateway)."];
            }
        }

        if (withMonitoring)
        {
            Overwrite($"{appHost}/{ServerDeploy.GrafanaFolder}/stratum.g.yaml", ServerDeploy.GrafanaProvider);
            Overwrite($"{appHost}/{ServerDeploy.GrafanaFolder}/dashboards/services.g.json", ServerDeploy.GrafanaDashboard(appHostName, services.Any(s => s.Definition.Processes is { Count: > 0 })));
        }

        if (uncovered is not null)
        {
            notes = [.. notes, uncovered];
        }

        foreach (var script in ServerBackups.Scripts(new(1, "x:")).Select(s => Path.Combine(root, appHost, s.Path)).Where(File.Exists))
        {
            if (backups is null || (backups.CopyTo is null && script.EndsWith("copy.g.sh", StringComparison.Ordinal)))
            {
                File.Delete(script);   // Stratum's, and not used any more
            }
        }

        if (Path.Combine(root, appHost, ServerBackups.Folder) is var unused && backups is null && Directory.Exists(unused) && !Directory.EnumerateFileSystemEntries(unused).Any())
        {
            Directory.Delete(unused);
        }

        foreach (var (path, content) in backups is null ? [] : ServerBackups.Scripts(backups))
        {
            Overwrite($"{appHost}/{path}", content);
        }

        Overwrite($"{appHost}/StratumServices.g.cs", StratumServices(services, appHostName, deploy, gateway, secret, layout, cache, withBackoffice, publicUrl, withMonitoring, backups,
            service => IdentityGenerator.ServiceSecret(root, appHostName, service), withWeb, identity is not null && IdentityGenerator.Registration(root, appHostName) is not null));
        if (EnsureGlobalJson(root))
        {
            created.Add("global.json");
        }

        Overwrite($"{appHostName}.slnx", Solution(root, appHost, services, gateway is null ? null : GatewayGenerator.ProjectName(appHostName), withWeb ? WebGenerator.ProjectName(appHostName) : null));

        return new AspireResult(appHost, services, created, updated) { Gateway = gateway, Identity = identity, Backoffice = withBackoffice, Web = withWeb, Notes = notes, PublicUrl = publicUrl, Monitoring = withMonitoring, Backups = backups, Monolith = asMonolith, Extracted = layout?.Extracted ?? new HashSet<string>() };
    }

    /// <summary>
    /// global.json in the system's folder, asking for the same .NET as the services' own: without it, building from there
    /// uses the newest SDK of the machine, and the services can't read the packages it restores. Yours stays as it is.
    /// </summary>
    public static bool EnsureGlobalJson(string root)
    {
        for (var folder = new DirectoryInfo(Path.GetFullPath(root)); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "global.json")))
            {
                return false;
            }
        }

        File.WriteAllText(Path.Combine(root, "global.json"), "{\n  \"sdk\": {\n    \"version\": \"10.0.100\",\n    \"rollForward\": \"latestFeature\"\n  }\n}\n");
        return true;
    }

    private static string Csproj(string root, string name, IReadOnlyList<AspireService> services, IReadOnlyList<string> deploy, string? gateway, string? identity, MonolithLayout? layout = null, string? cache = null,
        bool backoffice = false, string? publicUrl = null, bool monitoring = false, ServerBackups? backups = null, bool web = false)
    {
        var monolith = layout?.InProcessEvents(services) == true;   // no broker: the events stay inside the process
        var providers = services.Select(s => s.Definition.Persistence?.Provider).Where(p => p is not null).Distinct().ToList();
        var packages = new StringBuilder();
        if (providers.Contains(PersistenceSettings.Postgres))
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.PostgreSQL\" Version=\"{AspireVersion}\" />\n");
        }

        if (providers.Contains(PersistenceSettings.SqlServer))
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.SqlServer\" Version=\"{AspireVersion}\" />\n");
        }

        if (UsesKafka(services) && !monolith)
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.Kafka\" Version=\"{AspireVersion}\" />\n");
        }

        if (UsesServiceBus(services) && !monolith)
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.Azure.ServiceBus\" Version=\"{AspireVersion}\" />\n");
        }

        if (UsesCache(services))
        {
            packages.Append($"    <PackageReference Include=\"{CachePackage(cache)}\" Version=\"{AspireVersion}\" />\n");
        }

        if (identity == IdentityGenerator.Keycloak)
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.Keycloak\" Version=\"{IdentityGenerator.KeycloakVersion}\" />\n");
        }

        if (deploy.Contains(DeployDocker))
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.Docker\" Version=\"{AspireVersion}\" />\n");
        }

        if (deploy.Contains(DeployAzure))
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.Azure.AppContainers\" Version=\"{AspireVersion}\" />\n");
            if (providers.Contains(PersistenceSettings.Postgres))
            {
                packages.Append($"    <PackageReference Include=\"Aspire.Hosting.Azure.PostgreSQL\" Version=\"{AspireVersion}\" />\n");
            }

            if (providers.Contains(PersistenceSettings.SqlServer))
            {
                packages.Append($"    <PackageReference Include=\"Aspire.Hosting.Azure.Sql\" Version=\"{AspireAzureSqlVersion}\" />\n");
            }
        }

        var deployProperty = (deploy.Count == 0 ? string.Empty
            : $"    <!-- Where \"aspire deploy\" takes the system: stratum deploy add|remove docker|azure. -->\n    <StratumDeploy>{string.Join(';', deploy)}</StratumDeploy>\n")
            + (publicUrl is null ? string.Empty : $"    <StratumPublicUrl>{publicUrl}</StratumPublicUrl>\n")
            + (monitoring ? "    <StratumMonitoring>true</StratumMonitoring>\n" : string.Empty)
            + (backups is null ? string.Empty : backups.Properties("    ", "\n"))
            + (gateway is null ? string.Empty : $"    <StratumGateway>{gateway}</StratumGateway>\n")
            + (layout is null ? string.Empty : "    <StratumMonolith>true</StratumMonolith>\n")
            + (layout is { Extracted.Count: > 0 } ? $"    <StratumExtracted>{string.Join(';', layout.Extracted.Order(StringComparer.Ordinal))}</StratumExtracted>\n" : string.Empty)
            + (identity is null ? string.Empty : $"    <StratumIdentity>{identity}</StratumIdentity>\n")
            + (cache is null ? string.Empty : $"    <StratumCache>{cache}</StratumCache>\n")
            + (backoffice ? "    <StratumBackoffice>true</StratumBackoffice>\n" : string.Empty)
            + (web ? "    <StratumWeb>true</StratumWeb>\n" : string.Empty);
        if (backoffice)
        {
            packages.Append($"    <PackageReference Include=\"Aspire.Hosting.JavaScript\" Version=\"{AspireVersion}\" />\n");
        }

        // Relative to the AppHost folder; absolute for a service on another drive.
        var projects = string.Concat(services.Select(s =>
            $"    <ProjectReference Include=\"{Path.GetRelativePath(Path.GetFullPath(Path.Combine(root, $"{name}.AppHost")), Path.GetFullPath(Path.Combine(root, s.ApiProject))).Replace('/', '\\')}\" />\n"));
        if (gateway is not null)
        {
            var project = GatewayGenerator.ProjectName(name);
            projects += $"    <ProjectReference Include=\"..\\{project}\\{project}.csproj\" />\n";
        }

        if (web)
        {
            projects += $"    <ProjectReference Include=\"..\\{WebGenerator.ProjectName(name)}\\{WebGenerator.ProjectName(name)}.csproj\" />\n";
        }

        return $"""
            <Project Sdk="Aspire.AppHost.Sdk/{AspireVersion}">

              <!-- Generated by "stratum aspire". Runs every Stratum service of this folder with its dependencies. -->

              <PropertyGroup>
                <OutputType>Exe</OutputType>
            {deployProperty}    <!-- Its packages carry their versions: a Directory.Packages.props in a parent folder doesn't apply. -->
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <UserSecretsId>{StableGuid(name)}</UserSecretsId>
                <!-- ASPIRE010: "dotnet run" works without the Aspire CLI bundle; opt in with AspireUseCliBundle=true if you use the CLI. -->
                <NoWarn>$(NoWarn);ASPIRE010</NoWarn>
              </PropertyGroup>

              <ItemGroup>
            {packages}  </ItemGroup>

              <ItemGroup>
            {projects}  </ItemGroup>

            </Project>

            """;
    }

    private static string AppHostProgram(IReadOnlyList<AspireService> services)
    {
        var example = services.Count > 1
            ? $"// services.{Property(services[1])}.WithReference(services.{Property(services[0])}).WaitFor(services.{Property(services[0])});"
            : "// services.Orders.WithReference(services.Billing).WaitFor(services.Billing);";

        return $"""
            // Aspire AppHost. "aspire run" (or dotnet run) starts every service, its database and the dashboard.
            // This file is yours: Stratum creates it once and never touches it again.
            var builder = DistributedApplication.CreateBuilder(args);

            // Generated from the stratum.json of each service (StratumServices.g.cs, regenerated by "stratum aspire").
            var services = builder.AddStratumServices();

            // Let a service call another by name (http://<name>) with service discovery, e.g.:
            {example}

            // Add your own resources here: Redis, RabbitMQ, a frontend...

            builder.Build().Run();

            """;
    }

    private static string StratumServices(IReadOnlyList<AspireService> services, string appHostName, IReadOnlyList<string> deploy, string? gateway, string? identitySecret, MonolithLayout? layout = null, string? cache = null,
        bool backoffice = false, string? publicUrl = null, bool monitoring = false, ServerBackups? backups = null, Func<AspireService, string?>? serviceSecret = null,
        bool web = false, bool registration = false)
    {
        var monolith = layout is not null;
        var noBroker = layout?.InProcessEvents(services) == true;   // the events stay inside the process
        bool IsModule(AspireService service) => layout?.IsModule(service) == true;
        var body = new StringBuilder();
        var providers = services.Select(s => s.Definition.Persistence?.Provider).Where(p => p is not null).Distinct().ToList();
        var azure = deploy.Contains(DeployAzure);

        if (deploy.Count > 0)
        {
            // "aspire publish" / "aspire deploy" take the system where STRATUM_DEPLOY says (aspire run ignores it).
            body.Append("        var deploy = builder.ExecutionContext.IsPublishMode ? StratumDeploy.Target(builder.Configuration) : null;\n");
            if (publicUrl is not null)
            {
                body.Append("        StratumServer? server = null;   // on a server of yours, with its public address (StratumServer)\n");
            }

            if (deploy.Contains(DeployDocker))
            {
                body.Append("        if (deploy == StratumDeploy.Docker)\n        {\n");
                if (publicUrl is null)
                {
                    body.Append(web
                        ? $"            builder.AddDockerComposeEnvironment(\"compose\")   // aspire deploy: docker compose up (aspire publish: only the files)\n                .ConfigureComposeFile({KeepWebKeys(appHostName, services)});\n"
                        : "            builder.AddDockerComposeEnvironment(\"compose\");   // aspire deploy: docker compose up (aspire publish: only the files)\n");
                }
                else
                {
                    body.Append("            // aspire deploy on the server: docker compose up there (aspire publish: only the files)\n")
                        .Append(System.Globalization.CultureInfo.InvariantCulture, $"            server = new StratumServer(builder, \"{publicUrl}\");\n")
                        .Append("            builder.AddDockerComposeEnvironment(\"compose\")\n")
                        .Append("                .WithDashboard(dashboard => dashboard.WithHostPort(18888))   // on the server only: ssh -L 18888:localhost:18888\n")
                        .Append(web ? $"                .ConfigureComposeFile({KeepWebKeys(appHostName, services)})\n" : string.Empty)
                        .Append("                .ConfigureComposeFile(server.Lockdown);\n");
                }

                body.Append("        }\n\n");
            }

            if (azure)
            {
                body.Append("        if (deploy == StratumDeploy.Azure)\n        {\n")
                    .Append("            builder.AddAzureContainerAppEnvironment(\"aca\");   // aspire deploy: Azure Container Apps (az login first)\n        }\n\n");
            }
        }

        if (providers.Contains(PersistenceSettings.Postgres))
        {
            if (azure)
            {
                // Azure: Azure Database for PostgreSQL (flexible server) instead of a container; locally and in Docker, a container.
                body.Append("        var azurePostgres = deploy == StratumDeploy.Azure ? builder.AddAzurePostgresFlexibleServer(\"postgres\").WithPasswordAuthentication() : null;\n")
                    .Append("        var postgres = azurePostgres is null\n")
                    .Append($"            ? builder.AddPostgres(\"postgres\").WithDataVolume().WithLifetime(ContainerLifetime.Persistent){ServerLabel(appHostName)}\n")
                    .Append("            : null;\n\n");
            }
            else
            {
                body.Append("        var postgres = builder.AddPostgres(\"postgres\")\n")
                    .Append("            .WithDataVolume()\n")
                    .Append("            .WithLifetime(ContainerLifetime.Persistent)\n")
                    .Append($"            {ServerLabel(appHostName)};   // Stratum finds its container by it (Studio: databases, migrations)\n\n");
            }
        }

        if (providers.Contains(PersistenceSettings.SqlServer))
        {
            if (azure)
            {
                // Azure: Azure SQL Database (the services connect with their managed identity); locally and in Docker, a container.
                body.Append("        var azureSql = deploy == StratumDeploy.Azure ? builder.AddAzureSqlServer(\"sqlserver\") : null;\n")
                    .Append("        var sqlserver = azureSql is null\n")
                    .Append($"            ? builder.AddSqlServer(\"sqlserver\").WithDataVolume().WithLifetime(ContainerLifetime.Persistent){ServerLabel(appHostName)}\n")
                    .Append("            : null;\n\n");
            }
            else
            {
                body.Append("        var sqlserver = builder.AddSqlServer(\"sqlserver\")\n")
                    .Append("            .WithDataVolume()\n")
                    .Append("            .WithLifetime(ContainerLifetime.Persistent)\n")
                    .Append($"            {ServerLabel(appHostName)};   // Stratum finds its container by it (Studio: databases, migrations)\n\n");
            }
        }

        if (providers.Contains(PersistenceSettings.MongoDb))
        {
            // A replica set of one: MongoDB only has transactions in a replica set, and the outbox and the inbox need them.
            // It starts itself the first time. No password: it only listens on this machine (Aspire's proxy).
            body.Append("        var mongodb = builder.AddContainer(\"mongodb\", \"mongo\", \"8\")\n")
                .Append("            .WithEntrypoint(\"bash\")\n")
                .Append("            .WithArgs(\"-c\", \"(until mongosh --quiet --eval 'try { rs.status().ok } catch { rs.initiate({ _id: \\\"rs0\\\", members: [{ _id: 0, host: \\\"localhost:27017\\\" }] }).ok }'; do sleep 1; done) & exec docker-entrypoint.sh mongod --replSet rs0 --bind_ip_all\")\n")
                .Append("            .WithEndpoint(targetPort: 27017, name: \"tcp\", scheme: \"mongodb\")\n")
                .Append(System.Globalization.CultureInfo.InvariantCulture, $"            .WithVolume(\"{ServiceName.ToKebab(appHostName)}-mongodb-data\", \"/data/db\")\n")
                .Append("            .WithLifetime(ContainerLifetime.Persistent)\n")
                .Append(System.Globalization.CultureInfo.InvariantCulture, $"            {ServerLabel(appHostName)};\n")
                .Append("        var mongodbEndpoint = mongodb.GetEndpoint(\"tcp\");\n\n");
        }

        if (UsesKafka(services) && !noBroker)
        {
            // One broker for the whole system; Kafka UI (link in the dashboard, fixed port for Stratum Studio's event
            // traces) shows topics and messages.
            if (deploy.Count == 0)
            {
                body.Append("        var kafka = builder.AddKafka(\"kafka\")\n")
                    .Append($"            .WithKafkaUI(ui => ui.WithHostPort({KafkaUiPort(appHostName)}))\n")
                    .Append("            .WithDataVolume()\n")
                    .Append("            .WithLifetime(ContainerLifetime.Persistent);\n\n");
            }
            else
            {
                // Deployed, Kafka is one more container (Kafka UI only locally).
                body.Append("        var kafka = builder.AddKafka(\"kafka\");\n")
                    .Append("        if (deploy is null)\n        {\n")
                    .Append($"            kafka.WithKafkaUI(ui => ui.WithHostPort({KafkaUiPort(appHostName)})).WithLifetime(ContainerLifetime.Persistent);\n        }}\n\n")
                    .Append(azure ? "        if (deploy != StratumDeploy.Azure)\n        {\n            kafka.WithDataVolume();   // Azure Files doesn't suit Kafka: deployed to Azure, its data lives in the container\n        }\n\n"
                                  : "        kafka.WithDataVolume();\n\n");
            }
        }

        if (UsesServiceBus(services) && !noBroker)
        {
            // Local emulator (no Azure subscription). It only knows the topics and subscriptions declared here, so
            // they come from stratum.json: every event published, and one subscription per service that listens to it.
            body.Append("        var serviceBus = builder.AddAzureServiceBus(\"servicebus\")\n")
                .Append("            .RunAsEmulator();\n");

            var onServiceBus = services.Where(s => s.Definition.Messaging?.Broker == MessagingSettings.AzureServiceBus).Select(s => s.Definition).ToList();
            var topics = onServiceBus
                .SelectMany(d => IntegrationEvents.Of(d).Select(e => e.Topic))
                .Concat(onServiceBus.SelectMany(d => (d.Subscriptions ?? []).Select(s => s.Topic)))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);

            foreach (var topic in topics)
            {
                var resource = topic.Replace('.', '-');
                var consumers = onServiceBus.Where(d => (d.Subscriptions ?? []).Any(s => s.Topic == topic)).ToList();
                body.Append($"        var {TopicVariable(topic)} = serviceBus.AddServiceBusTopic(\"{resource}\", \"{topic}\");\n");
                if (consumers.Count == 0)
                {
                    // The emulator needs a subscription on every topic. Nobody listens to this event yet: its filter
                    // never matches (Subject is always the topic), so what is published is discarded, not piled up.
                    body.Append($"        {TopicVariable(topic)}.AddServiceBusSubscription(\"{resource}-none\", \"stratum-no-consumers\")\n")
                        .Append("            .WithProperties(subscription => subscription.Rules.Add(\n")
                        .Append("                new global::Aspire.Hosting.Azure.AzureServiceBusRule(\"none\") { CorrelationFilter = new() { Subject = \"stratum:no-consumers\" } }));\n");
                }

                foreach (var consumer in consumers)
                {
                    var subscription = ServiceName.ToKebab(consumer.Service.Name);
                    body.Append($"        {TopicVariable(topic)}.AddServiceBusSubscription(\"{subscription}-{resource}\", \"{subscription}\");\n");
                }
            }

            body.Append('\n');
        }

        if (UsesCache(services))
        {
            // The cache of the services with "cache" (stratum.json): one server for the system, each service with its own
            // keys (ConnectionStrings__cache). Its data lives as long as the run: it's a cache.
            body.Append($"        var {CacheVariable} = builder.{CacheMethod(cache)}(\"cache\");\n\n");
        }

        // Modular monolith: the services with their own schema share one database per server.
        string? SharedVariable(AspireService service) =>
            IsModule(service) && service.Definition.Persistence is { Schema: not null } persistence
                ? persistence.Provider == PersistenceSettings.Postgres ? "systemDb" : "systemSqlServerDb"
                : null;
        if (monolith)
        {
            foreach (var shared in services.Where(s => SharedVariable(s) is not null).GroupBy(s => s.Definition.Persistence!.Provider))
            {
                var provider = shared.Key;
                var server = provider == PersistenceSettings.Postgres ? "postgres" : "sqlserver";
                var name = GatewayGenerator.SharedDatabase(appHostName, provider);
                var sharedVariable = SharedVariable(shared.First())!;
                body.Append($"        // The modules' shared database: {string.Join(", ", shared.Select(s => $"{s.Definition.Persistence!.Schema}.*"))}\n");
                body.Append(azure
                    ? $"        IResourceBuilder<global::Aspire.Hosting.ApplicationModel.IResourceWithConnectionString> {sharedVariable} = {(provider == PersistenceSettings.Postgres ? "azurePostgres" : "azureSql")} is {{ }} azureShared{server}\n" +
                      $"            ? azureShared{server}.AddDatabase(\"{name}\")\n" +
                      $"            : {server}!.AddDatabase(\"{name}\");\n"
                    : $"        var {sharedVariable} = {server}.AddDatabase(\"{name}\");\n");
            }
        }

        foreach (var service in services)
        {
            var variable = Variable(service);
            var provider = SharedVariable(service) is null ? service.Definition.Persistence?.Provider : null;

            if (provider is not null && provider != PersistenceSettings.MongoDb)
            {
                var server = provider == PersistenceSettings.Postgres ? "postgres" : "sqlserver";
                body.Append(azure
                    ? $"        IResourceBuilder<global::Aspire.Hosting.ApplicationModel.IResourceWithConnectionString> {variable}Db = {(provider == PersistenceSettings.Postgres ? "azurePostgres" : "azureSql")} is {{ }} azure{variable}\n" +
                      $"            ? azure{variable}.AddDatabase(\"{service.ResourceName}-db\")\n" +
                      $"            : {server}!.AddDatabase(\"{service.ResourceName}-db\");\n"
                    : $"        var {variable}Db = {server}.AddDatabase(\"{service.ResourceName}-db\");\n");
            }

            if (IsModule(service))
            {
                continue;   // a module of the gateway: no project of its own (its database goes to the gateway)
            }

            body.Append($"        var {variable} = builder.AddProject<Projects.{service.Name}_Api>(\"{service.ResourceName}\")\n");
            if (provider == PersistenceSettings.MongoDb)
            {
                // Each service with its own database in the server; directConnection: the set is only that server.
                body.Append("            .WithEnvironment(\"ConnectionStrings__Database\", ReferenceExpression.Create(\n")
                    .Append($"                $\"mongodb://{{mongodbEndpoint.Property(EndpointProperty.Host)}}:{{mongodbEndpoint.Property(EndpointProperty.Port)}}/{service.ResourceName}-db?directConnection=true\"))\n")
                    .Append("            .WaitFor(mongodb)\n");
            }
            else if (provider is not null)
            {
                body.Append($"            .WithReference({variable}Db, connectionName: \"Database\")\n")
                    .Append($"            .WaitFor({variable}Db)\n")
                    .Append("            .WithEnvironment(\"Database__MigrateOnStartup\", \"true\")\n");
            }

            if (service.Definition.Messaging?.Broker == MessagingSettings.Kafka)
            {
                body.Append("            .WithReference(kafka)\n")       // ConnectionStrings__kafka
                    .Append("            .WaitFor(kafka)\n");
            }

            if (service.Definition.Messaging?.Broker == MessagingSettings.AzureServiceBus)
            {
                body.Append("            .WithReference(serviceBus)\n")  // ConnectionStrings__servicebus
                    .Append("            .WaitFor(serviceBus)\n");
            }

            if (service.Definition.Features.Cache)
            {
                body.Append($"            .WithReference({CacheVariable})\n")    // ConnectionStrings__cache
                    .Append($"            .WaitFor({CacheVariable})\n");
            }

            if (service.Definition.Features.OpenApi)
            {
                body.Append("            .WithUrlForEndpoint(\"http\", endpoint => new() { Url = \"/scalar\", DisplayText = \"Scalar\" })\n");
            }

            body.Append("            .WithHttpHealthCheck(\"/health/ready\");\n\n");
        }

        // A service with replicas reads the publisher's list once, when its copy is empty (initial load): it needs its address.
        // (A module's: the gateway passes the addresses to it. A service outside reaches a module through the gateway.)
        var replicaReferences = services.Where(consumer => !IsModule(consumer))
            .SelectMany(consumer => (consumer.Definition.Persistence is null ? [] : consumer.Definition.Replicas ?? [])
                .Select(r => services.FirstOrDefault(s => s.Name == r.Service && s != consumer))
                .OfType<AspireService>()
                .Distinct()
                .Select(publisher => IsModule(publisher)
                    ? $"        {Variable(consumer)}.WithEnvironment(\"services__{publisher.ResourceName}__http__0\", systemGateway.GetEndpoint(\"http\"));   // initial load of its replicas: {publisher.Name} is in the monolith, its /api/v1 through the gateway\n"
                    : $"        {Variable(consumer)}.WithReference({Variable(publisher)});   // initial load of its replicas\n"))
            .ToList();
        if (replicaReferences.Count > 0 && !monolith)
        {
            body.Append(string.Concat(replicaReferences)).Append('\n');
        }

        var properties = string.Join("\n\n", services.Select(s =>
            $"    public required IResourceBuilder<ProjectResource> {Property(s)} {{ get; init; }}"));
        // As a monolith, each service is the gateway's process (AppHost.cs keeps compiling; what you set applies to all).
        var assignments = string.Join("\n", services.Select(s => $"            {Property(s)} = {(IsModule(s) ? "systemGateway" : Variable(s))},"));
        if (gateway is not null)
        {
            var property = services.Any(s => Property(s) == "Gateway") ? "SystemGateway" : "Gateway";
            body.Append(GatewayGenerator.AppHostLines(appHostName, services, "systemGateway", Variable, layout, SharedVariable));
            if (backoffice)
            {
                body.Append(BackofficeGenerator.AppHostLines(appHostName, services, "systemGateway", deploy.Count > 0));
            }

            if (web)
            {
                body.Append(WebGenerator.AppHostLines(appHostName, services, "systemGateway", Variable, IsModule));
            }

            if (replicaReferences.Count > 0 && monolith)
            {
                body.Append(string.Concat(replicaReferences)).Append('\n');   // after the gateway: they may need its address
            }
            properties += $"\n\n    /// <summary>The gateway (YARP): e.g. .WithEnvironment(\"Gateway__Frontend__Url\", ...) or the OIDC settings of the BFF.</summary>\n" +
                          $"    public required IResourceBuilder<ProjectResource> {property} {{ get; init; }}";
            assignments += $"\n            {property} = systemGateway,";
            if (web)
            {
                property = services.Any(s => Property(s) == "Web") ? "SystemWeb" : "Web";
                properties += $"\n\n    /// <summary>The public web (\"stratum web\").</summary>\n    public required IResourceBuilder<ProjectResource> {property} {{ get; init; }}";
                assignments += $"\n            {property} = systemWeb,";
            }
        }

        if (identitySecret is not null)
        {
            body.Append(IdentityGenerator.AppHostLines(appHostName, services, gateway, gateway is null ? null : "systemGateway", identitySecret, Variable, IsModule, serviceSecret, web ? "systemWeb" : null, registration));
        }

        if (publicUrl is not null && gateway is not null)
        {
            body.Append(ServerDeploy.AppHostLines(appHostName, services, identitySecret is null ? null : IdentityGenerator.Keycloak, gateway, "systemGateway", Variable, IsModule, monitoring, backups, web ? "systemWeb" : null));
        }

        return $$"""
            // <auto-generated>
            //   Generated by "stratum aspire" from the stratum.json of each service. Do not edit: it is regenerated.
            //   Customize in AppHost.cs using the returned resources.
            // </auto-generated>
            #nullable enable

            internal static class StratumServices
            {
                public static StratumServiceResources AddStratumServices(this IDistributedApplicationBuilder builder)
                {
                    ArgumentNullException.ThrowIfNull(builder);

            {{body}}        return new StratumServiceResources
                    {
            {{assignments}}
                    };
                }
            }

            internal sealed class StratumServiceResources
            {
            {{properties}}
            }
            {{(deploy.Count == 0 ? string.Empty : DeployHelper(deploy, backoffice, web && deploy.Contains(DeployDocker)))}}{{(publicUrl is null || gateway is null ? string.Empty : ServerDeploy.Helper(publicUrl))}}
            """;
    }

    private static string KeepWebKeys(string appHostName, IReadOnlyList<AspireService> services) =>
        $"compose => StratumDeploy.KeepWebKeys(compose, \"{WebGenerator.ResourceName(appHostName, services)}\", \"{WebGenerator.KeysVolume(appHostName)}\")";

    private static string DeployHelper(IReadOnlyList<string> deploy, bool backoffice = false, bool webKeys = false) => $$"""

        /// <summary>
        /// Where "aspire publish" and "aspire deploy" take the system: the STRATUM_DEPLOY variable
        /// ({{string.Join(" or ", deploy)}}){{(deploy.Count == 1 ? $"; without it, {deploy[0]}" : string.Empty)}}. Change the targets with "stratum deploy".
        /// </summary>
        internal static class StratumDeploy
        {
            public const string Docker = "docker";

            public const string Azure = "azure";

            public static readonly string[] Targets = [{{string.Join(", ", deploy.Select(d => d == DeployDocker ? "Docker" : "Azure"))}}];

            public static string Target(global::Microsoft.Extensions.Configuration.IConfiguration configuration)
            {
                var target = configuration["STRATUM_DEPLOY"]?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(target))
                {
                    return Targets.Length == 1
                        ? Targets[0]
                        : throw new InvalidOperationException($"Elige dónde desplegar: STRATUM_DEPLOY = {string.Join(" o ", Targets)} (PowerShell: $env:STRATUM_DEPLOY = \"{Targets[0]}\").");
                }

                return Targets.Contains(target)
                    ? target
                    : throw new InvalidOperationException($"STRATUM_DEPLOY = '{target}': este sistema despliega en {string.Join(" o ", Targets)} (stratum deploy add para otro).");
            }{{(backoffice ? BuildBackofficeHelper : string.Empty)}}{{(webKeys ? KeepWebKeysHelper : string.Empty)}}
        }

        """;

    /// <summary>StratumDeploy.BuildBackoffice: the backoffice's build in the gateway's wwwroot before its image is made.</summary>
    private const string BuildBackofficeHelper = """

            /// <summary>
            /// Deployed, the gateway serves the backoffice's build (wwwroot/backoffice): it's made here, before the gateway's image,
            /// with npm (Node.js 22+ on the machine that deploys). npm ci with its package-lock.json, npm install without it.
            /// </summary>
            public static void BuildBackoffice(IDistributedApplicationBuilder builder, string folder)
            {
                ArgumentNullException.ThrowIfNull(builder);
                var path = Path.GetFullPath(folder, builder.AppHostDirectory);
                Npm(path, File.Exists(Path.Combine(path, "package-lock.json")) ? "ci" : "install");
                Npm(path, "run build");
            }

            private static void Npm(string folder, string arguments)
            {
                var windows = OperatingSystem.IsWindows();
                var start = new global::System.Diagnostics.ProcessStartInfo(windows ? "cmd.exe" : "npm", windows ? $"/c npm {arguments}" : arguments)
                {
                    WorkingDirectory = folder,
                    UseShellExecute = false,
                };
                global::System.Diagnostics.Process? npm;
                try
                {
                    npm = global::System.Diagnostics.Process.Start(start);
                }
                catch (global::System.ComponentModel.Win32Exception)
                {
                    npm = null;
                }

                if (npm is null)
                {
                    throw new InvalidOperationException("Al desplegar se compila el backoffice con npm: instala Node.js 22 o posterior (https://nodejs.org) en esta máquina.");
                }

                using (npm)
                {
                    npm.WaitForExit();
                    if (npm.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"npm {arguments} ha fallado en {folder} (código {npm.ExitCode}): el backoffice no se ha compilado.");
                    }
                }
            }
        """;

    /// <summary>StratumDeploy.KeepWebKeys: the web's keys in a volume, not in its container.</summary>
    private const string KeepWebKeysHelper = """


            /// <summary>
            /// The web protects its forms with keys that live in the home of its container's user. They go in a volume: each deployment makes a
            /// new container, and with new keys the forms somebody had open would be refused.
            /// </summary>
            public static void KeepWebKeys(global::Aspire.Hosting.Docker.Resources.ComposeFile compose, string web, string volume)
            {
                ArgumentNullException.ThrowIfNull(compose);
                if (compose.Services.TryGetValue(web, out var service))
                {
                    service.AddVolume(new() { Name = volume, Type = "volume", Source = volume, Target = "/home/app", ReadOnly = false });
                    compose.AddVolume(new() { Name = volume, Driver = "local" });
                }
            }
        """;

    private static string Solution(string root, string appHost, IReadOnlyList<AspireService> services, string? gatewayProject, string? webProject = null)
    {
        var sb = new StringBuilder("<Solution>\n");
        sb.Append($"  <Project Path=\"{appHost}/{appHost}.csproj\" />\n");
        if (gatewayProject is not null)
        {
            sb.Append($"  <Project Path=\"{gatewayProject}/{gatewayProject}.csproj\" />\n");
        }

        if (webProject is not null)
        {
            sb.Append($"  <Project Path=\"{webProject}/{webProject}.csproj\" />\n");
        }

        foreach (var service in services)
        {
            var projects = Directory.EnumerateFiles(Path.Combine(root, service.RelativeDirectory), "*.csproj", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
                .Where(p => !p.Contains("/bin/", StringComparison.Ordinal) && !p.Contains("/obj/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal);

            sb.Append($"  <Folder Name=\"/{service.ResourceName}/\">\n");
            foreach (var project in projects)
            {
                sb.Append($"    <Project Path=\"{project}\" />\n");
            }

            sb.Append("  </Folder>\n");
        }

        return sb.Append("</Solution>\n").ToString();
    }

    private const string AppSettings = """
        {
          "Logging": {
            "LogLevel": {
              "Default": "Information",
              "Microsoft.AspNetCore": "Warning",
              "Aspire.Hosting.Dcp": "Warning"
            }
          }
        }

        """;

    /// <summary>Port of the Aspire dashboard of an AppHost generated by Stratum (its launchSettings.json).</summary>
    public static int DashboardPort(string appHostName) => ServiceName.DevPort(appHostName + "AppHost") + 10000; // 15100-15999: away from the services' ports

    /// <summary>Port of Kafka UI in an AppHost generated by Stratum (18100-18999).</summary>
    public static int KafkaUiPort(string appHostName) => DashboardPort(appHostName) + 3000;

    private static string LaunchSettings(string name)
    {
        var port = DashboardPort(name);
        return $$"""
            {
              "$schema": "https://json.schemastore.org/launchsettings.json",
              "profiles": {
                "http": {
                  "commandName": "Project",
                  "dotnetRunMessages": true,
                  "launchBrowser": true,
                  "applicationUrl": "http://localhost:{{port}}",
                  "environmentVariables": {
                    "ASPNETCORE_ENVIRONMENT": "Development",
                    "DOTNET_ENVIRONMENT": "Development",
                    "ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL": "http://localhost:{{port + 1000}}",
                    "ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL": "http://localhost:{{port + 2000}}",
                    "ASPIRE_ALLOW_UNSECURED_TRANSPORT": "true"
                  }
                }
              }
            }

            """;
    }

    private static bool UsesServiceBus(IReadOnlyList<AspireService> services) =>
        services.Any(s => s.Definition.Messaging?.Broker == MessagingSettings.AzureServiceBus);

    private static string TopicVariable(string topic)
    {
        var parts = topic.Split('.', '-');
        return "topic" + string.Concat(parts.Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static bool UsesKafka(IReadOnlyList<AspireService> services) =>
        services.Any(s => s.Definition.Messaging?.Broker == MessagingSettings.Kafka);

    private static string Variable(AspireService service) => EntityCodeGen.Camel(service.Name);

    private static string Property(AspireService service) => service.Name;

    private static Guid StableGuid(string name) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("msg-apphost:" + name)).AsSpan(0, 16));
}
