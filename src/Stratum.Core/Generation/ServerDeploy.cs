using System.Globalization;
using System.Text;

namespace Stratum.Core.Generation;

/// <summary>
/// The system on a server of yours with Docker ("stratum deploy add docker --public-url https://..."): "aspire deploy"
/// there brings up, with Docker Compose,
/// <list type="bullet">
/// <item>Caddy as the only public door (ports 80 and 443): HTTPS with a Let's Encrypt certificate for the public address,
/// the gateway behind it and Keycloak at /auth.</item>
/// <item>Keycloak ("stratum identity keycloak") from the system's realm, with the server's addresses and its own passwords
/// (AppHost/.deploy, outside git).</item>
/// <item>Every other port only on the server itself (127.0.0.1): Docker opens published ports past the firewall (ufw).</item>
/// </list>
/// The backoffice's build goes in the gateway's image in any deployment (StratumDeploy.BuildBackoffice).
/// </summary>
public static class ServerDeploy
{
    /// <summary>From the AppHost folder: the Caddyfile, the user's (created once).</summary>
    public const string CaddyfilePath = "Deploy/Caddyfile";

    /// <summary>From the AppHost folder: the server's passwords and realm, written at "aspire deploy" (its own .gitignore).</summary>
    public const string StateFolder = ".deploy";

    public static string Caddyfile(string appHostName) => $$"""
        # The public door of {{appHostName}} on its server ("stratum deploy add docker --public-url"): Caddy gets and renews the
        # HTTPS certificate (Let's Encrypt) of the public address, sends http to https and passes everything to the gateway;
        # Keycloak ("stratum identity keycloak") answers at /auth. The AppHost gives it STRATUM_PUBLIC_HOST, GATEWAY_URL and
        # KEYCLOAK_URL. This file is yours: Stratum created it once. Its syntax: https://caddyserver.com/docs/caddyfile
        {$STRATUM_PUBLIC_HOST} {
        	encode zstd gzip

        	@keycloak path /auth /auth/*
        	handle @keycloak {
        		reverse_proxy {$KEYCLOAK_URL}
        	}

        	handle {
        		reverse_proxy {$GATEWAY_URL}
        	}
        }

        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Its lines in AddStratumServices, after the gateway's: Keycloak (with identity), Caddy and the gateway behind it.</summary>
    internal static string AppHostLines(string appHostName, IReadOnlyList<AspireService> services, string? identity, string? gatewayMode, string gatewayVariable,
        Func<AspireService, string> variable, Func<AspireService, bool>? isModule)
    {
        var sb = new StringBuilder();
        sb.Append("        // On the server (\"stratum deploy add docker --public-url\"): see StratumServer.\n")
          .Append("        if (server is not null)\n        {\n");
        if (identity == IdentityGenerator.Keycloak)
        {
            sb.Append(IdentityGenerator.ServerLines(appHostName, services, gatewayMode, gatewayVariable, variable, isModule));
        }

        sb.Append("            // The only public door: Caddy, with the HTTPS of the public address (Deploy/Caddyfile, yours).\n")
          .Append("            builder.AddContainer(\"caddy\", \"caddy\", \"2\")\n")
          .Append($"                .WithBindMount(\"{CaddyfilePath}\", \"/etc/caddy/Caddyfile\", isReadOnly: true)\n")
          .Append("                .WithVolume(\"caddy-data\", \"/data\")             // its certificates: Let's Encrypt limits how many it gives\n")
          .Append("                .WithHttpEndpoint(port: 80, targetPort: 80, name: \"http\")\n")
          .Append("                .WithHttpsEndpoint(port: 443, targetPort: 443, name: \"https\")\n")
          .Append("                .WithExternalHttpEndpoints()\n")
          .Append("                .WithEnvironment(\"STRATUM_PUBLIC_HOST\", server.Host)\n")
          .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"GATEWAY_URL\", {gatewayVariable}.GetEndpoint(\"http\"))\n")
          .Append(identity == IdentityGenerator.Keycloak
              ? "                .WithEnvironment(\"KEYCLOAK_URL\", serverKeycloak.GetEndpoint(\"http\"))\n"
              : $"                .WithEnvironment(\"KEYCLOAK_URL\", {gatewayVariable}.GetEndpoint(\"http\"))   // no Keycloak: /auth goes to the gateway too\n")
          .Append(CultureInfo.InvariantCulture, $"                .WaitFor({gatewayVariable});\n")
          .Append("            // Behind Caddy: the gateway takes the scheme (https) and the client's address from its X-Forwarded-* headers.\n")
          .Append(CultureInfo.InvariantCulture, $"            {gatewayVariable}.WithEnvironment(\"ASPNETCORE_FORWARDEDHEADERS_ENABLED\", \"true\");\n")
          .Append("        }\n\n");
        return sb.ToString();
    }

    /// <summary>The StratumServer class of StratumServices.g.cs.</summary>
    internal static string Helper(string publicUrl) => $$"""

        /// <summary>
        /// The system on a server of yours ("stratum deploy add docker --public-url {{publicUrl}}"), with "aspire deploy" there:
        /// Caddy is the only public door (HTTPS, Let's Encrypt), with the gateway behind it and Keycloak at /auth; every other
        /// port is only on the server (127.0.0.1: ssh -L 18888:localhost:18888 for the dashboard). The address can change at
        /// deploy time with the STRATUM_PUBLIC_URL variable. The server's passwords are created the first time, in
        /// .deploy/secrets.json next to the AppHost (outside git): keep that folder, Keycloak keeps the realm it imported.
        /// </summary>
        internal sealed class StratumServer
        {
            private readonly string state;

            private readonly global::System.Collections.Generic.SortedDictionary<string, string> secrets;

            public StratumServer(IDistributedApplicationBuilder builder, string publicUrl)
            {
                ArgumentNullException.ThrowIfNull(builder);
                var url = builder.Configuration["STRATUM_PUBLIC_URL"] is { Length: > 0 } configured ? configured.Trim() : publicUrl;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/")
                {
                    throw new InvalidOperationException($"La dirección pública '{url}' no vale: tiene que ser https://<nombre>, sin ruta (STRATUM_PUBLIC_URL o stratum deploy add docker --public-url).");
                }

                Url = $"https://{uri.Authority}";
                Host = uri.Authority;
                state = Path.Combine(builder.AppHostDirectory, "{{StateFolder}}");
                Directory.CreateDirectory(state);
                File.WriteAllText(Path.Combine(state, ".gitignore"), "# The server's passwords: never in git.\n*\n");
                var file = Path.Combine(state, "secrets.json");
                secrets = File.Exists(file)
                    ? global::System.Text.Json.JsonSerializer.Deserialize<global::System.Collections.Generic.SortedDictionary<string, string>>(File.ReadAllText(file)) ?? new(StringComparer.Ordinal)
                    : new(StringComparer.Ordinal);
            }

            /// <summary>https://host[:port]: where the browser goes.</summary>
            public string Url { get; }

            /// <summary>host[:port]: Caddy's site, the name of its certificate.</summary>
            public string Host { get; }

            /// <summary>A password of the server, made the first time (.deploy/secrets.json).</summary>
            public string Secret(string name)
            {
                if (!secrets.TryGetValue(name, out var value))
                {
                    secrets[name] = value = Convert.ToHexString(global::System.Security.Cryptography.RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
                    var file = Path.Combine(state, "secrets.json");
                    File.WriteAllText(file, global::System.Text.Json.JsonSerializer.Serialize(secrets, new global::System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);   // only you
                    }
                }

                return value;
            }

            /// <summary>
            /// The realm for the server, from yours (<paramref name="realmFile"/>): the browser's clients only go back to the public
            /// address, the gateway's secret and the users' passwords are the server's (secrets.json: user-&lt;name&gt;), the
            /// scenarios' client (password grant) is off and HTTPS is required. Returns the folder to import.
            /// </summary>
            public string Realm(string realmFile, string gatewayClient, string spaClient, string scenariosClient)
            {
                var path = Path.Combine(Path.GetDirectoryName(state)!, realmFile);
                var realm = global::System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as global::System.Text.Json.Nodes.JsonObject
                            ?? throw new InvalidOperationException($"{realmFile} no es un objeto JSON.");
                realm["sslRequired"] = "external";
                foreach (var client in (realm["clients"] as global::System.Text.Json.Nodes.JsonArray ?? []).OfType<global::System.Text.Json.Nodes.JsonObject>())
                {
                    var id = client["clientId"]?.GetValue<string>();
                    if (id == gatewayClient || id == spaClient)
                    {
                        client["redirectUris"] = new global::System.Text.Json.Nodes.JsonArray($"{Url}/*");
                        client["webOrigins"] = new global::System.Text.Json.Nodes.JsonArray("+");
                        var attributes = client["attributes"] as global::System.Text.Json.Nodes.JsonObject ?? [];
                        attributes["post.logout.redirect.uris"] = $"{Url}/*";
                        client["attributes"] = attributes;
                    }

                    if (id == gatewayClient)
                    {
                        client["secret"] = Secret("gateway-client");
                    }

                    if (id == scenariosClient)
                    {
                        client["enabled"] = false;   // signs in with a user's password: only for the local realm
                    }
                }

                foreach (var user in (realm["users"] as global::System.Text.Json.Nodes.JsonArray ?? []).OfType<global::System.Text.Json.Nodes.JsonObject>())
                {
                    foreach (var credential in (user["credentials"] as global::System.Text.Json.Nodes.JsonArray ?? []).OfType<global::System.Text.Json.Nodes.JsonObject>()
                                 .Where(c => c["type"]?.GetValue<string>() == "password"))
                    {
                        credential["value"] = Secret($"user-{user["username"]?.GetValue<string>()}");
                        credential["temporary"] = false;
                    }
                }

                var folder = Path.Combine(state, "realm");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, Path.GetFileName(realmFile)),
                    realm.ToJsonString(new global::System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
                return Path.Combine("{{StateFolder}}", "realm");
            }

            /// <summary>
            /// Docker opens the ports it publishes past the server's firewall (ufw doesn't stop it): only Caddy's stay public,
            /// the rest only on the server (127.0.0.1). Every container comes back after a restart of the server.
            /// </summary>
            public void Lockdown(global::Aspire.Hosting.Docker.Resources.ComposeFile compose)
            {
                ArgumentNullException.ThrowIfNull(compose);
                foreach (var (name, service) in compose.Services)
                {
                    service.Restart ??= "unless-stopped";
                    if (name != "caddy")
                    {
                        service.Ports = [.. service.Ports.Where(p => p.Contains(':', StringComparison.Ordinal)).Select(p => "127.0.0.1:" + p)];
                    }
                }
            }
        }

        """;
}
