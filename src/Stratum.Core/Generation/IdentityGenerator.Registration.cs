using System.Text.Json;
using System.Text.Json.Nodes;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Customers that register on their own (1.8, "stratum identity registration on"). What they get is one role, never one that can do
/// something with everybody's; and what is theirs is known by their address, so Keycloak makes them prove it before they come in:
/// locally its emails go to an inbox of the system (nothing leaves the machine), and on the server the registration stays closed
/// until Keycloak has where to send them. It's written in the realm's own file, in two attributes of the realm.
/// </summary>
public static partial class IdentityGenerator
{
    internal const string RegistrationAttribute = "stratum.registration";
    internal const string RegistrationRoleAttribute = "stratum.registration.role";

    private const string MailImage = "axllent/mailpit";
    private const string MailTag = "v1.35.1";

    /// <summary>The role of whoever registers (empty: none), or null when nobody can.</summary>
    public static string? Registration(string root, string appHostName)
    {
        var path = Path.Combine(root, RealmFile(appHostName));
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject realm && Attribute(realm, RegistrationAttribute) == "on"
                ? Attribute(realm, RegistrationRoleAttribute) ?? string.Empty
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The local inbox's address in the browser.</summary>
    public static int MailPort(string appHostName) => AspireGenerator.DashboardPort(appHostName) + 4000;   // 19100-19999

    /// <summary>The roles somebody who registers can have: the ones of the permissions that only see what's theirs.</summary>
    public static IReadOnlyList<string> CustomerRoles(string root, IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var definitions = services.Select(s => s.Definition).ToList();
        var staff = Permissions.StaffRoles(definitions).Concat(WorkspaceFile.Load(root).BackofficeRoles ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. Permissions.Roles(definitions).Where(r => !staff.Contains(r))];
    }

    /// <summary>What anyone who signs in can change, because it has no permissions: with the registration open, anyone at all.</summary>
    public static IReadOnlyList<string> Unprotected(IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return [.. BackofficeGenerator.Shown(services).SelectMany(s => s.Definition.Entities.Where(e => e.Access is null).Select(e => $"{s.Name}.{e.Name}"))];
    }

    /// <summary>Opens or closes the registration and brings the system up to date.</summary>
    /// <param name="role">What they get; null: the only one the permissions have for customers.</param>
    public static AspireResult SetRegistration(string root, string appHostName, bool open, string? role = null)
    {
        if (Mode(root, appHostName) is null)
        {
            throw new StratumException("El registro es del Keycloak del sistema, y no lo tiene. Primero: stratum identity keycloak.");
        }

        var services = AspireGenerator.Discover(root);
        var given = string.Empty;
        if (open)
        {
            if (Unprotected(services) is { Count: > 0 } unprotected)
            {
                throw new StratumException($"Con el registro abierto, cualquiera que se registre podría ver, cambiar y borrar lo que no tiene permisos: {string.Join(", ", unprotected)}. " +
                                           "Di antes quién puede con ello (Permisos en el Studio, o stratum access set).");
            }

            var customers = CustomerRoles(root, services);
            given = role?.Trim() is { Length: > 0 } wanted
                ? customers.FirstOrDefault(c => c.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                  ?? throw new StratumException(Permissions.Roles(services.Select(s => s.Definition)).Contains(wanted, StringComparer.OrdinalIgnoreCase)
                      ? $"El rol {wanted} puede hacer cosas con lo de todos: no se le puede dar a quien se registre por su cuenta."
                      : $"Los permisos no tienen ningún rol {wanted}. {(customers.Count == 0 ? "Todavía no hay ninguno que solo vea lo suyo (stratum access set ... --own cliente)." : $"Para quien se registra: {string.Join(", ", customers)}.")}")
                : customers.Count switch
                {
                    1 => customers[0],
                    0 => throw new StratumException("Quien se registra necesita un rol que solo vea lo suyo, y los permisos no tienen ninguno todavía: stratum access set <Entidad> read,create --roles empleado --own cliente."),
                    _ => throw new StratumException($"Hay varios roles para quien se registra: {string.Join(", ", customers)}. Di cuál: --role {customers[0]}."),
                };
        }

        var path = Path.Combine(root, RealmFile(appHostName));
        var realm = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new StratumException($"{RealmFile(appHostName)} no es un objeto JSON.") : NewRealm(appHostName);
        var attributes = realm["attributes"] as JsonObject ?? [];
        realm["attributes"] = attributes;
        attributes[RegistrationAttribute] = open ? "on" : "off";
        if (open)
        {
            attributes[RegistrationRoleAttribute] = given;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, realm.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
        return AspireGenerator.Generate(root, appHostName, services);
    }

    /// <summary>What to know with the registration open (nothing when it's closed).</summary>
    internal static IEnumerable<string> RegistrationNotes(string root, string appHostName, IReadOnlyList<AspireService> services, bool backoffice)
    {
        if (Registration(root, appHostName) is not { } role)
        {
            yield break;
        }

        if (Unprotected(services) is { Count: > 0 } unprotected)
        {
            yield return $"El registro está abierto y {string.Join(", ", unprotected)} no tiene{(unprotected.Count == 1 ? string.Empty : "n")} permisos: cualquiera que se registre puede cambiarlo y borrarlo. Dáselos (stratum access set).";
        }

        if (role.Length > 0 && !CustomerRoles(root, services).Contains(role, StringComparer.OrdinalIgnoreCase))
        {
            yield return $"Quien se registra recibe el rol {role}, que ya no es de los que solo ven lo suyo. Revísalo: stratum identity registration on --role <otro>.";
        }

        if (backoffice && WorkspaceFile.Load(root).BackofficeRoles is not { Count: > 0 })
        {
            yield return "Con el registro abierto, quien se registre puede entrar también en el backoffice. Di quién entra: stratum access backoffice <rol>.";
        }
    }

    private static string MailResource(string appHostName, IReadOnlyList<AspireService> services) =>
        services.Any(s => s.ResourceName == "mail") ? $"{Realm(appHostName)}-mail" : "mail";

    private static string? Attribute(JsonObject realm, string name) => (realm["attributes"] as JsonObject)?[name]?.GetValue<string>();

    /// <summary>The realm as the registration needs it. A realm whose registration Stratum never touched stays as it is.</summary>
    private static void ApplyRegistration(JsonObject realm, string appHostName, IReadOnlyList<AspireService> services)
    {
        if (Attribute(realm, RegistrationAttribute) is not { } state)
        {
            return;
        }

        var open = state == "on";
        var mail = MailResource(appHostName, services);
        var local = realm["smtpServer"] is not JsonObject smtp || smtp["host"]?.GetValue<string>() is not { Length: > 0 } host || host == "mail" || host == $"{Realm(appHostName)}-mail";
        realm["registrationAllowed"] = open;
        if (open)
        {
            realm["registrationEmailAsUsername"] = true;   // one thing less to make up: they sign in with their address
            realm["verifyEmail"] = true;                   // what's theirs is known by it
            realm["resetPasswordAllowed"] = true;
            if (realm["internationalizationEnabled"] is null)
            {
                realm["internationalizationEnabled"] = true;
                realm["supportedLocales"] = new JsonArray("es", "en");
                realm["defaultLocale"] = "es";
            }

            if (local)
            {
                realm["smtpServer"] = new JsonObject { ["host"] = mail, ["port"] = "1025", ["from"] = $"no-reply@{Realm(appHostName)}.test", ["fromDisplayName"] = appHostName };
            }
        }
        else if (local)
        {
            realm.Remove("smtpServer");
            realm["verifyEmail"] = false;   // nobody would get the email
        }

        // The role goes in the realm's default ones: every new user has them.
        var name = $"default-roles-{Realm(appHostName)}";
        var role = Attribute(realm, RegistrationRoleAttribute) is { Length: > 0 } given ? given : null;
        var roles = realm["roles"] as JsonObject ?? [];
        realm["roles"] = roles;
        var known = roles["realm"] as JsonArray ?? [];
        roles["realm"] = known;
        var defaults = known.OfType<JsonObject>().FirstOrDefault(r => r["name"]?.GetValue<string>() == name);
        if (defaults is null)
        {
            defaults = new JsonObject
            {
                ["name"] = name,
                ["composite"] = true,
                ["composites"] = new JsonObject
                {
                    ["realm"] = new JsonArray(OfflineAccess, "uma_authorization"),
                    ["client"] = new JsonObject { ["account"] = new JsonArray("view-profile", "manage-account") },
                },
            };
            known.Add(defaults);
        }

        foreach (var needed in new[] { OfflineAccess, "uma_authorization" }.Where(n => known.OfType<JsonObject>().All(r => r["name"]?.GetValue<string>() != n)))
        {
            known.Add(new JsonObject { ["name"] = needed });   // Keycloak's own: named in the default ones, they have to be here too
        }

        realm["defaultRole"] = new JsonObject { ["name"] = name };
        var composites = defaults["composites"] as JsonObject ?? [];
        defaults["composites"] = composites;
        var own = composites["realm"] as JsonArray ?? [];
        composites["realm"] = own;
        var customers = CustomerRoleNames(services);
        foreach (var gone in own.Where(r => r?.GetValue<string>() is { } r2 && customers.Contains(r2) && !(open && r2.Equals(role, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            own.Remove(gone);
        }

        if (open && role is not null && own.All(r => !string.Equals(r?.GetValue<string>(), role, StringComparison.OrdinalIgnoreCase)))
        {
            own.Add(role);
        }
    }

    private static HashSet<string> CustomerRoleNames(IReadOnlyList<AspireService> services) =>
        Permissions.Roles(services.Select(s => s.Definition)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The inbox of "aspire run": Keycloak sends its emails there.</summary>
    private static string MailLines(string appHostName, IReadOnlyList<AspireService> services) => $$"""
                    // The emails of the registration ("stratum identity registration"), in an inbox of this machine: none goes out.
                    // The address of its page: http://localhost:{{MailPort(appHostName)}}
                    localKeycloak.WaitFor(builder.AddContainer("{{MailResource(appHostName, services)}}", "{{MailImage}}", "{{MailTag}}").WithHttpEndpoint(port: {{MailPort(appHostName)}}, targetPort: 8025, name: "http"));

        """.Replace("\r\n", "\n", StringComparison.Ordinal);
}
