using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// A local identity provider for development ("stratum identity keycloak"): Keycloak in the AppHost, only with
/// "aspire run", with a realm of the system:
/// <list type="bullet">
/// <item>&lt;system&gt;-gateway: the gateway's client (BFF: code + PKCE, with a secret).</item>
/// <item>&lt;system&gt;-spa: a public client for a frontend that signs in on its own (proxy mode).</item>
/// <item>&lt;system&gt;-service-&lt;name&gt;: a client per service that reads others on its own account (its copies' initial load).</item>
/// <item>An audience per service in their tokens, so services with Authentication accept them.</item>
/// <item>A user demo / demo.</item>
/// </list>
/// The realm file (AppHost/Realms/&lt;system&gt;.json) is the user's: Stratum creates it once and afterwards only keeps
/// its clients' audience-* mappers in step with the services, and adds the roles its permissions name.
/// </summary>
public static partial class IdentityGenerator
{
    public const string Keycloak = "keycloak";

    /// <summary>Aspire.Hosting.Keycloak only ships previews: the one of the AppHost's Aspire version.</summary>
    public const string KeycloakVersion = "13.6.5-preview.1.26559.7";

    /// <summary>Fixed: the tokens' issuer (http://localhost:8180/realms/...) must be the same for the browser and the services.</summary>
    public const int KeycloakPort = 8180;

    private const string AudiencePrefix = "audience-";

    /// <summary>The realm role that lets a user get a refresh token (scope offline_access): the gateway asks for one.</summary>
    private const string OfflineAccess = "offline_access";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [GeneratedRegex("<StratumIdentity>(?<m>[^<]*)</StratumIdentity>")]
    private static partial Regex Property();

    /// <summary>The system's identity provider for development (the AppHost's &lt;StratumIdentity&gt;), or null.</summary>
    public static string? Mode(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && Property().Match(File.ReadAllText(csproj)) is { Success: true } match
               && match.Groups["m"].Value.Trim().Equals(Keycloak, StringComparison.OrdinalIgnoreCase)
            ? Keycloak
            : null;
    }

    /// <summary>"fit-hub": the realm, and the prefix of its clients.</summary>
    public static string Realm(string appHostName) => ServiceName.ToKebab(appHostName);

    public static string GatewayClient(string appHostName) => $"{Realm(appHostName)}-gateway";

    public static string SpaClient(string appHostName) => $"{Realm(appHostName)}-spa";

    /// <summary>
    /// "fit-hub-scenarios": the client the scenarios sign in with as a user of the realm ("as": "demo"), with the
    /// user's password from the realm file (password grant: only in this local realm).
    /// </summary>
    public static string ScenariosClient(string appHostName) => $"{Realm(appHostName)}-scenarios";

    /// <summary>"fit-hub-service-bookings": who a service is for the others (client credentials).</summary>
    public static string ServiceClient(string appHostName, AspireService service) => ServiceClientPrefix(appHostName) + service.ResourceName;

    private static string ServiceClientPrefix(string appHostName) => $"{Realm(appHostName)}-service-";

    /// <summary>
    /// The services that read others that ask to sign in (the initial load of their copies), with the ones they read: each one gets a client of its
    /// own, whose tokens only those accept.
    /// </summary>
    public static IReadOnlyList<(AspireService Service, IReadOnlyList<AspireService> Reads)> Callers(IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return [.. services.Select(s => (s, (IReadOnlyList<AspireService>)[.. (s.Definition.Persistence is null ? [] : s.Definition.Replicas ?? [])
                .Select(r => services.FirstOrDefault(p => p.Name == r.Service && p != s)).OfType<AspireService>().Where(p => p.Definition.Features.Auth).Distinct()
                .OrderBy(p => p.ResourceName, StringComparer.Ordinal)]))
            .Where(x => x.Item2.Count > 0)];
    }

    /// <summary>Whether the system next to a service signs in with this Keycloak (its AppHost says it).</summary>
    public static bool UsedAround(string serviceDirectory)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(serviceDirectory));
        try
        {
            return parent is not null && Directory.EnumerateDirectories(parent, "*.AppHost").Any(d => Mode(parent, Path.GetFileName(d)[..^".AppHost".Length]) is not null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The realm file's users with a password: what a scenario can sign in as.</summary>
    public static IReadOnlyDictionary<string, string> Users(string root, string appHostName)
    {
        var path = Path.Combine(root, RealmFile(appHostName));
        var users = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path))?["users"] is JsonArray list)
            {
                foreach (var user in list.OfType<JsonObject>())
                {
                    var name = user["username"]?.GetValue<string>();
                    var password = (user["credentials"] as JsonArray)?.OfType<JsonObject>()
                        .FirstOrDefault(c => c["type"]?.GetValue<string>() == "password")?["value"]?.GetValue<string>();
                    if (name is { Length: > 0 } && password is not null)
                    {
                        users[name] = password;
                    }
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException)
        {
            // An unreadable realm: no users.
        }

        return users;
    }

    /// <summary>Whether the realm file already has the scenarios' client (it's added when the AppHost is generated).</summary>
    public static bool HasScenariosClient(string root, string appHostName)
    {
        var path = Path.Combine(root, RealmFile(appHostName));
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path))?["clients"] is JsonArray clients
                   && clients.OfType<JsonObject>().Any(c => c["clientId"]?.GetValue<string>() == ScenariosClient(appHostName));
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>From the system folder: FitHub.AppHost/Realms/fit-hub.json.</summary>
    public static string RealmFile(string appHostName) => $"{appHostName}.AppHost/Realms/{Realm(appHostName)}.json";

    /// <summary>http://localhost:8180/realms/fit-hub: the Authority of the gateway and of the services.</summary>
    public static string Authority(string appHostName) => $"http://localhost:{KeycloakPort}/realms/{Realm(appHostName)}";

    /// <summary>Creates the realm file, or brings its audience mappers up to date; returns the gateway client's secret.</summary>
    internal static string Generate(string root, string appHostName, IReadOnlyList<AspireService> services, List<string> created, List<string> updated,
        IReadOnlyList<string>? backofficeRoles = null)
    {
        var relative = RealmFile(appHostName);
        var path = Path.Combine(root, relative);
        JsonObject realm;
        var existed = File.Exists(path);
        if (existed)
        {
            try
            {
                realm = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                        ?? throw new StratumException($"{relative} no es un objeto JSON.");
            }
            catch (JsonException ex)
            {
                throw new StratumException($"{relative} no es JSON válido ({ex.Message}): corrígelo o bórralo para que Stratum lo cree de nuevo.");
            }
        }
        else
        {
            realm = NewRealm(appHostName);
        }

        var clients = realm["clients"] as JsonArray ?? [];
        realm["clients"] = clients;
        var gateway = Client(clients, GatewayClient(appHostName), () => GatewayClientJson(appHostName));
        Client(clients, SpaClient(appHostName), () => SpaClientJson(appHostName));
        Client(clients, ScenariosClient(appHostName), () => ScenariosClientJson(appHostName));
        foreach (var client in clients.OfType<JsonObject>().Where(c => c["clientId"]?.GetValue<string>() is { } id
                     && (id == GatewayClient(appHostName) || id == SpaClient(appHostName) || id == ScenariosClient(appHostName))))
        {
            var mappers = client["protocolMappers"] as JsonArray ?? [];
            var kept = mappers.Where(m => m?["name"]?.GetValue<string>() is not { } name || !name.StartsWith(AudiencePrefix, StringComparison.Ordinal))
                .Select(m => m?.DeepClone()).ToList();
            client["protocolMappers"] = new JsonArray([.. kept, .. services.OrderBy(s => s.ResourceName, StringComparer.Ordinal).Select(s => Audience(s.ResourceName))]);
        }

        // A client per service that reads others: only their audiences. The ones nobody needs any more go.
        var callers = Callers(services);
        foreach (var (service, reads) in callers)
        {
            var client = Client(clients, ServiceClient(appHostName, service), () => ServiceClientJson(appHostName, service));
            client["protocolMappers"] = new JsonArray([.. reads.Select(s => Audience(s.ResourceName)), ServiceMark()]);
            if (string.IsNullOrEmpty(client["secret"]?.GetValue<string>()))
            {
                client["secret"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();   // of the local realm only
            }
        }

        foreach (var gone in clients.OfType<JsonObject>().Where(c => c["clientId"]?.GetValue<string>() is { } id && id.StartsWith(ServiceClientPrefix(appHostName), StringComparison.Ordinal)
                     && callers.All(x => ServiceClient(appHostName, x.Service) != id)).ToList())
        {
            clients.Remove(gone);
        }

        Roles(realm, appHostName, [.. services.Select(s => s.Definition)], backofficeRoles ?? []);
        ApplyRegistration(realm, appHostName, services);

        // A user imported without realm roles doesn't get the realm's default ones: without offline_access, the BFF's sign-in
        // (scope offline_access, for its refresh token) fails with "Offline tokens not allowed for the user or client".
        foreach (var user in (realm["users"] as JsonArray ?? []).OfType<JsonObject>().Where(u => u["realmRoles"] is null))
        {
            user["realmRoles"] = new JsonArray(OfflineAccess);
        }

        var secret = gateway["secret"]?.GetValue<string>();
        if (string.IsNullOrEmpty(secret))
        {
            gateway["secret"] = secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        }

        var text = realm.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        if (!existed || File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal) != text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            (existed ? updated : created).Add(relative);
        }

        return secret;
    }

    /// <summary>The Keycloak lines of StratumServices.g.cs: the container, and its settings for the gateway and the services with Authentication.</summary>
    internal static string AppHostLines(
        string appHostName, IReadOnlyList<AspireService> services, string? gatewayMode, string? gatewayVariable, string secret, Func<AspireService, string> variable,
        Func<AspireService, bool>? isModule = null, Func<AspireService, string?>? serviceSecret = null, string? webVariable = null, bool registration = false)
    {
        var sb = new StringBuilder();
        sb.Append("        // Identity provider for development (\"stratum identity keycloak\"): only with \"aspire run\", from the realm in\n")
          .Append($"        // Realms/{Realm(appHostName)}.json (user demo / demo). Deployed: on your server (stratum deploy add docker\n")
          .Append("        // --public-url) Keycloak goes with the system; elsewhere, set Gateway:Oidc and Auth:Authority to your real provider.\n")
          .Append("        if (builder.ExecutionContext.IsRunMode)\n")
          .Append("        {\n")
          .Append($"            var localKeycloak = builder.AddKeycloak(\"keycloak\", {KeycloakPort.ToString(CultureInfo.InvariantCulture)}).WithRealmImport(\"Realms\");\n")
          .Append($"            var keycloakAuthority = ReferenceExpression.Create($\"{{localKeycloak.GetEndpoint(\"http\")}}/realms/{Realm(appHostName)}\");\n");
        if (registration)
        {
            sb.Append(MailLines(appHostName, services));
        }

        if (gatewayMode == GatewayGenerator.Bff && webVariable is not null)
        {
            sb.Append($"            {webVariable}.WaitFor(localKeycloak)   // it knows who is signed in by the token the gateway gives it\n")
              .Append("                .WithEnvironment(\"Auth__Authority\", keycloakAuthority)\n")
              .Append("                .WithEnvironment(\"Auth__RequireHttpsMetadata\", \"false\");\n");
        }

        if (gatewayMode == GatewayGenerator.Bff && gatewayVariable is not null)
        {
            sb.Append($"            {gatewayVariable}.WaitFor(localKeycloak)\n")
              .Append("                .WithEnvironment(\"Gateway__Oidc__Authority\", keycloakAuthority)\n")
              .Append($"                .WithEnvironment(\"Gateway__Oidc__ClientId\", \"{GatewayClient(appHostName)}\")\n")
              .Append($"                .WithEnvironment(\"Gateway__Oidc__ClientSecret\", \"{secret}\");   // a secret of the local realm only\n");
        }

        foreach (var service in services.Where(s => s.Definition.Features.Auth))
        {
            if (isModule?.Invoke(service) == true && gatewayVariable is not null)
            {
                // A module of the gateway: its settings under Modules:<name> (each module has its own audience).
                var prefix = $"Modules__{service.ResourceName}__";
                sb.Append($"            {gatewayVariable}.WaitFor(localKeycloak)\n")
                  .Append($"                .WithEnvironment(\"{prefix}Auth__Authority\", keycloakAuthority)\n")
                  .Append($"                .WithEnvironment(\"{prefix}Auth__Audience\", \"{service.ResourceName}\")\n")
                  .Append($"                .WithEnvironment(\"{prefix}Auth__RequireHttpsMetadata\", \"false\");\n");
                continue;
            }

            sb.Append($"            {variable(service)}.WaitFor(localKeycloak)\n")
              .Append("                .WithEnvironment(\"Auth__Authority\", keycloakAuthority)\n")
              .Append($"                .WithEnvironment(\"Auth__Audience\", \"{service.ResourceName}\")\n")
              .Append("                .WithEnvironment(\"Auth__RequireHttpsMetadata\", \"false\");\n");
        }

        foreach (var (service, reads) in Callers(services))
        {
            var (target, prefix) = isModule?.Invoke(service) == true && gatewayVariable is not null ? (gatewayVariable, $"Modules__{service.ResourceName}__") : (variable(service), string.Empty);
            if (serviceSecret?.Invoke(service) is { } own)
            {
                sb.Append($"            {target}.WaitFor(localKeycloak)   // it signs in on its own account to read {string.Join(", ", reads.Select(r => r.Name))} (its copies' initial load)\n")
                  .Append($"                .WithEnvironment(\"{prefix}ServiceIdentity__Authority\", keycloakAuthority)\n")
                  .Append($"                .WithEnvironment(\"{prefix}ServiceIdentity__ClientId\", \"{ServiceClient(appHostName, service)}\")\n")
                  .Append($"                .WithEnvironment(\"{prefix}ServiceIdentity__ClientSecret\", \"{own}\");   // a secret of the local realm only\n");
            }
        }

        sb.Append("        }\n\n");
        return sb.ToString();
    }

    /// <summary>
    /// Keycloak on the server ("stratum deploy add docker --public-url"), inside "if (server is not null)": at the public
    /// address's /auth (behind Caddy), from the system's realm with the server's addresses and passwords; the gateway and the
    /// services with Authentication take their tokens from it.
    /// </summary>
    internal static string ServerLines(
        string appHostName, IReadOnlyList<AspireService> services, string? gatewayMode, string? gatewayVariable, Func<AspireService, string> variable,
        Func<AspireService, bool>? isModule = null, string? webVariable = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"            // Keycloak at <public address>/auth, from Realms/{Realm(appHostName)}.json with the server's addresses and passwords\n")
          .Append("            // (.deploy/secrets.json: keycloak-admin for its console at /auth/admin, user admin; user-<name> for the realm's users).\n")
          .Append("            // It imports the realm the first time only: afterwards, change it in its console.\n")
          .Append("            var serverKeycloak = builder.AddKeycloak(\"keycloak\", adminPassword: builder.AddParameter(\"keycloak-admin-password\", server.Secret(\"keycloak-admin\"), secret: true))\n")
          .Append("                .WithDataVolume()\n")
          .Append(CultureInfo.InvariantCulture, $"                .WithRealmImport(server.Realm(\"Realms/{Realm(appHostName)}.json\", \"{GatewayClient(appHostName)}\", \"{SpaClient(appHostName)}\", \"{ScenariosClient(appHostName)}\"))\n")
          .Append("                .WithEnvironment(\"KC_DB\", \"dev-file\")            // its database is a file in its volume (for more users: KC_DB=postgres...)\n")
          .Append("                .WithEnvironment(\"KC_HOSTNAME\", server.Url + \"/auth\")\n")
          .Append("                .WithEnvironment(\"KC_HTTP_RELATIVE_PATH\", \"/auth\")\n")
          .Append("                .WithEnvironment(\"KC_HTTP_MANAGEMENT_RELATIVE_PATH\", \"/\")   // its health at /health/ready, as Aspire checks it\n")
          .Append("                .WithEnvironment(\"KC_HTTP_ENABLED\", \"true\")      // http behind Caddy, which puts the HTTPS\n")
          .Append("                .WithEnvironment(\"KC_PROXY_HEADERS\", \"xforwarded\");\n")
          .Append(CultureInfo.InvariantCulture, $"            var serverAuthority = server.Url + \"/auth/realms/{Realm(appHostName)}\";\n");
        if (gatewayMode == GatewayGenerator.Bff && webVariable is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"            {webVariable}.WaitFor(serverKeycloak).WithEnvironment(\"Auth__Authority\", serverAuthority);\n");
        }

        if (gatewayMode == GatewayGenerator.Bff && gatewayVariable is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"            {gatewayVariable}.WaitFor(serverKeycloak)\n")
              .Append("                .WithEnvironment(\"Gateway__Oidc__Authority\", serverAuthority)\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"Gateway__Oidc__ClientId\", \"{GatewayClient(appHostName)}\")\n")
              .Append("                .WithEnvironment(\"Gateway__Oidc__ClientSecret\", server.Secret(\"gateway-client\"));\n");
        }

        foreach (var service in services.Where(s => s.Definition.Features.Auth))
        {
            var (target, prefix) = isModule?.Invoke(service) == true && gatewayVariable is not null
                ? (gatewayVariable, $"Modules__{service.ResourceName}__")
                : (variable(service), string.Empty);
            sb.Append(CultureInfo.InvariantCulture, $"            {target}.WaitFor(serverKeycloak)\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"{prefix}Auth__Authority\", serverAuthority)\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"{prefix}Auth__Audience\", \"{service.ResourceName}\");\n");
        }

        foreach (var (service, reads) in Callers(services))
        {
            var (target, prefix) = isModule?.Invoke(service) == true && gatewayVariable is not null ? (gatewayVariable, $"Modules__{service.ResourceName}__") : (variable(service), string.Empty);
            sb.Append(CultureInfo.InvariantCulture, $"            {target}.WaitFor(serverKeycloak)   // it signs in on its own account to read {string.Join(", ", reads.Select(r => r.Name))} (its copies' initial load)\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"{prefix}ServiceIdentity__Authority\", serverAuthority)\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"{prefix}ServiceIdentity__ClientId\", \"{ServiceClient(appHostName, service)}\")\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"{prefix}ServiceIdentity__ClientSecret\", server.Secret(\"{ServiceClient(appHostName, service)}\"));\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// The roles the permissions name ("stratum access"), in the realm: the new ones are added (none goes: the realm is yours). The first
    /// time, the user demo gets the ones that work with everything, and each one that only sees its own gets a user to try it (customer / customer).
    /// </summary>
    private static void Roles(JsonObject realm, string appHostName, IReadOnlyList<ServiceDefinition> services, IReadOnlyList<string> backofficeRoles)
    {
        var staff = Permissions.StaffRoles(services).Concat(backofficeRoles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wanted = Permissions.Roles(services).Concat(backofficeRoles).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        var roles = realm["roles"] as JsonObject ?? [];
        realm["roles"] = roles;
        var known = roles["realm"] as JsonArray ?? [];
        roles["realm"] = known;
        var users = realm["users"] as JsonArray ?? [];
        realm["users"] = users;
        JsonObject? User(string name) => users.OfType<JsonObject>().FirstOrDefault(u => string.Equals(u["username"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase));
        foreach (var role in wanted.Where(w => known.OfType<JsonObject>().All(r => !string.Equals(r["name"]?.GetValue<string>(), w, StringComparison.OrdinalIgnoreCase))))
        {
            known.Add(new JsonObject { ["name"] = role });
            if (staff.Contains(role))
            {
                if (User("demo") is { } demo)
                {
                    var own = demo["realmRoles"] as JsonArray ?? [OfflineAccess];
                    demo["realmRoles"] = own;
                    own.Add(role);
                }
            }
            else if (User(role) is null)
            {
                users.Add(TestUser(appHostName, role.ToLowerInvariant(), role, "Test", role));
            }
        }
    }

    /// <summary>In the tokens of a service of the system: the others let it do everything (AccessRoles.ServiceClaim).</summary>
    private static JsonObject ServiceMark() => new()
    {
        ["name"] = "stratum-service",
        ["protocol"] = "openid-connect",
        ["protocolMapper"] = "oidc-hardcoded-claim-mapper",
        ["consentRequired"] = false,
        ["config"] = new JsonObject
        {
            ["claim.name"] = "stratum_service",
            ["claim.value"] = "true",
            ["jsonType.label"] = "boolean",
            ["id.token.claim"] = "false",
            ["access.token.claim"] = "true",
            ["userinfo.token.claim"] = "false",
        },
    };

    private static JsonObject TestUser(string appHostName, string name, string firstName, string lastName, params string[] roles) => new()
    {
        ["username"] = name,
        ["enabled"] = true,
        ["email"] = $"{name}@{Realm(appHostName)}.test",
        ["emailVerified"] = true,
        ["firstName"] = firstName,
        ["lastName"] = lastName,
        ["credentials"] = new JsonArray(new JsonObject { ["type"] = "password", ["value"] = name, ["temporary"] = false }),
        ["realmRoles"] = new JsonArray([OfflineAccess, .. roles.Select(r => (JsonNode)r)]),
    };

    private static JsonObject Client(JsonArray clients, string clientId, Func<JsonObject> create)
    {
        if (clients.OfType<JsonObject>().FirstOrDefault(c => c["clientId"]?.GetValue<string>() == clientId) is { } client)
        {
            return client;
        }

        var added = create();
        clients.Add(added);
        return added;
    }

    private static JsonObject NewRealm(string appHostName) => new()
    {
        ["realm"] = Realm(appHostName),
        ["displayName"] = appHostName,
        ["enabled"] = true,
        ["sslRequired"] = "none",   // local, over http
        ["registrationAllowed"] = false,
        ["accessTokenLifespan"] = 300,
        ["clients"] = new JsonArray(),
        ["users"] = new JsonArray(TestUser(appHostName, "demo", "Demo", "User")),
    };

    private static JsonObject GatewayClientJson(string appHostName)
    {
        var port = ServiceName.DevPort(appHostName + "Gateway");
        var urls = new[] { $"http://localhost:{port}", $"https://localhost:{port + 1000}" };
        return new JsonObject
        {
            ["clientId"] = GatewayClient(appHostName),
            ["name"] = $"{appHostName} gateway (BFF)",
            ["enabled"] = true,
            ["publicClient"] = false,
            ["clientAuthenticatorType"] = "client-secret",
            ["standardFlowEnabled"] = true,
            ["directAccessGrantsEnabled"] = false,
            ["redirectUris"] = new JsonArray([.. urls.Select(u => (JsonNode)$"{u}/*")]),
            ["webOrigins"] = new JsonArray("+"),
            ["attributes"] = new JsonObject
            {
                ["pkce.code.challenge.method"] = "S256",
                ["post.logout.redirect.uris"] = string.Join("##", urls.Select(u => $"{u}/*")),
            },
            ["protocolMappers"] = new JsonArray(),
        };
    }

    private static JsonObject ServiceClientJson(string appHostName, AspireService service) => new()
    {
        ["clientId"] = ServiceClient(appHostName, service),
        ["name"] = $"{service.Name} (it reads other services on its own account)",
        ["enabled"] = true,
        ["publicClient"] = false,
        ["clientAuthenticatorType"] = "client-secret",
        ["standardFlowEnabled"] = false,
        ["directAccessGrantsEnabled"] = false,
        ["serviceAccountsEnabled"] = true,
        ["protocolMappers"] = new JsonArray(),
    };

    /// <summary>The secret of a service's client in the local realm file (null: not there).</summary>
    internal static string? ServiceSecret(string root, string appHostName, AspireService service)
    {
        var path = Path.Combine(root, RealmFile(appHostName));
        return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path))?["clients"] is JsonArray clients
            ? clients.OfType<JsonObject>().FirstOrDefault(c => c["clientId"]?.GetValue<string>() == ServiceClient(appHostName, service))?["secret"]?.GetValue<string>()
            : null;
    }

    private static JsonObject ScenariosClientJson(string appHostName) => new()
    {
        ["clientId"] = ScenariosClient(appHostName),
        ["name"] = $"{appHostName} scenarios (stratum scenario run: sign in as a user of this realm)",
        ["enabled"] = true,
        ["publicClient"] = true,
        ["standardFlowEnabled"] = false,
        ["directAccessGrantsEnabled"] = true,
        ["protocolMappers"] = new JsonArray(),
    };

    private static JsonObject SpaClientJson(string appHostName)
    {
        var port = ServiceName.DevPort(appHostName + "Gateway");
        var urls = new[] { $"http://localhost:{port}", $"https://localhost:{port + 1000}", "http://localhost:5173" };
        return new JsonObject
        {
            ["clientId"] = SpaClient(appHostName),
            ["name"] = $"{appHostName} frontend (its own sign-in)",
            ["enabled"] = true,
            ["publicClient"] = true,
            ["standardFlowEnabled"] = true,
            ["directAccessGrantsEnabled"] = false,
            ["redirectUris"] = new JsonArray([.. urls.Select(u => (JsonNode)$"{u}/*")]),
            ["webOrigins"] = new JsonArray("+"),
            ["attributes"] = new JsonObject
            {
                ["pkce.code.challenge.method"] = "S256",
                ["post.logout.redirect.uris"] = string.Join("##", urls.Select(u => $"{u}/*")),
            },
            ["protocolMappers"] = new JsonArray(),
        };
    }

    /// <summary>Puts the service's name in the tokens' aud: its Auth:Audience.</summary>
    private static JsonObject Audience(string service) => new()
    {
        ["name"] = AudiencePrefix + service,
        ["protocol"] = "openid-connect",
        ["protocolMapper"] = "oidc-audience-mapper",
        ["consentRequired"] = false,
        ["config"] = new JsonObject
        {
            ["included.custom.audience"] = service,
            ["id.token.claim"] = "false",
            ["access.token.claim"] = "true",
            ["introspection.token.claim"] = "true",
        },
    };
}
