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

    /// <summary>The Caddyfile Stratum 0.78 created: replaced by the current one if it is still as it was.</summary>
    internal static string Caddyfile078(string appHostName) => $$"""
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

    public static string Caddyfile(string appHostName) => $$"""
        # The public door of {{appHostName}} on its server ("stratum deploy add docker --public-url"): Caddy gets and renews the
        # HTTPS certificate (Let's Encrypt) of the public address, sends http to https and passes everything to the gateway;
        # Keycloak ("stratum identity keycloak") answers at /auth and Grafana ("stratum deploy monitoring on") at /grafana.
        # The AppHost gives it STRATUM_PUBLIC_HOST, GATEWAY_URL, KEYCLOAK_URL and GRAFANA_URL (the gateway's when they are off).
        # This file is yours: Stratum created it once. Its syntax: https://caddyserver.com/docs/caddyfile
        {$STRATUM_PUBLIC_HOST} {
        	encode zstd gzip

        	@keycloak path /auth /auth/*
        	handle @keycloak {
        		reverse_proxy {$KEYCLOAK_URL}
        	}

        	@grafana path /grafana /grafana/*
        	handle @grafana {
        		reverse_proxy {$GRAFANA_URL}
        	}

        	handle {
        		reverse_proxy {$GATEWAY_URL}
        	}
        }

        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Whether a Caddyfile is one Stratum wrote and nobody changed since (it can be replaced by the current one).</summary>
    public static bool IsUntouchedCaddyfile(string content, string appHostName)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        return normalized == Caddyfile078(appHostName).TrimEnd() || normalized == Caddyfile(appHostName).TrimEnd();
    }

    /// <summary>From the AppHost folder: Grafana's dashboards of the system (Stratum's, regenerated).</summary>
    public const string GrafanaFolder = "Deploy/grafana";

    /// <summary>The image of the monitoring: Grafana with Prometheus, Loki, Tempo and an OpenTelemetry collector.</summary>
    public const string GrafanaImage = "grafana/otel-lgtm";

    public const string GrafanaTag = "0.43.0";

    /// <summary>Grafana's provider of the system's dashboards (Deploy/grafana/dashboards, mounted read-only).</summary>
    internal const string GrafanaProvider = """
        # Grafana's dashboards of the system, made by Stratum ("stratum deploy monitoring on"): regenerated, don't edit them.
        # Yours: make them in Grafana (they stay in its volume), or put their JSON in another folder of your own.
        apiVersion: 1

        providers:
          - name: "Stratum"
            folder: "Stratum"
            type: file
            allowUiUpdates: true
            options:
              path: /otel-lgtm/grafana/conf/provisioning/dashboards/stratum
              foldersFromFilesStructure: false

        """;



    /// <summary>With processes between services: how each one ended, and the ones that got stuck.</summary>
    private const string ProcessesPanel = """
        ,
                    {
                      "id": 7,
                      "type": "timeseries",
                      "title": "Procesos entre servicios: cómo acaban (stuck: atascados)",
                      "gridPos": { "x": 0, "y": 24, "w": 24, "h": 8 },
                      "datasource": { "type": "prometheus", "uid": "prometheus" },
                      "fieldConfig": { "defaults": { "unit": "short", "custom": { "drawStyle": "bars", "fillOpacity": 60, "stacking": { "mode": "normal" } } }, "overrides": [] },
                      "options": { "legend": { "displayMode": "table", "placement": "right", "calcs": ["sum"] }, "tooltip": { "mode": "multi" } },
                      "targets": [
                        { "refId": "A", "datasource": { "type": "prometheus", "uid": "prometheus" }, "expr": "sum by (process, outcome) (increase(stratum_process_finished_total[$__rate_interval]))", "legendFormat": "{{process}} {{outcome}}" }
                      ]
                    }
        """;

    /// <summary>
    /// The system's dashboard in Grafana (its home): every service side by side, from what they send by OpenTelemetry:
    /// requests, 5xx errors, p95 latency, memory and the integration events sent and processed by outcome.
    /// </summary>
    internal static string GrafanaDashboard(string appHostName, bool processes = false) => $$$"""
        {
          "uid": "stratum-services",
          "title": "{{{appHostName}}} · servicios",
          "tags": ["stratum"],
          "timezone": "browser",
          "schemaVersion": 39,
          "refresh": "30s",
          "time": { "from": "now-1h", "to": "now" },
          "panels": [
            {
              "id": 1,
              "type": "timeseries",
              "title": "Peticiones por segundo",
              "gridPos": { "x": 0, "y": 0, "w": 12, "h": 8 },
              "datasource": { "type": "prometheus", "uid": "prometheus" },
              "fieldConfig": { "defaults": { "unit": "reqps" }, "overrides": [] },
              "options": { "legend": { "displayMode": "table", "placement": "right", "calcs": ["lastNotNull", "max"] }, "tooltip": { "mode": "multi" } },
              "targets": [
                { "refId": "A", "datasource": { "type": "prometheus", "uid": "prometheus" }, "expr": "sum by (job) (rate(http_server_request_duration_seconds_count{http_route!~\"/health.*\"}[$__rate_interval]))", "legendFormat": "{{job}}" }
              ]
            },
            {
              "id": 2,
              "type": "timeseries",
              "title": "Errores 5xx (%)",
              "gridPos": { "x": 12, "y": 0, "w": 12, "h": 8 },
              "datasource": { "type": "prometheus", "uid": "prometheus" },
              "fieldConfig": { "defaults": { "unit": "percent" }, "overrides": [] },
              "options": { "legend": { "displayMode": "table", "placement": "right", "calcs": ["lastNotNull", "max"] }, "tooltip": { "mode": "multi" } },
              "targets": [
                { "refId": "A", "datasource": { "type": "prometheus", "uid": "prometheus" }, "expr": "100 * sum by (job) (rate(http_server_request_duration_seconds_count{http_response_status_code=~\"5..\"}[$__rate_interval])) / sum by (job) (rate(http_server_request_duration_seconds_count[$__rate_interval]))", "legendFormat": "{{job}}" }
              ]
            },
            {
              "id": 3,
              "type": "timeseries",
              "title": "Latencia p95",
              "gridPos": { "x": 0, "y": 8, "w": 12, "h": 8 },
              "datasource": { "type": "prometheus", "uid": "prometheus" },
              "fieldConfig": { "defaults": { "unit": "s" }, "overrides": [] },
              "options": { "legend": { "displayMode": "table", "placement": "right", "calcs": ["lastNotNull", "max"] }, "tooltip": { "mode": "multi" } },
              "targets": [
                { "refId": "A", "datasource": { "type": "prometheus", "uid": "prometheus" }, "expr": "histogram_quantile(0.95, sum by (job, le) (rate(http_server_request_duration_seconds_bucket{http_route!~\"/health.*\"}[$__rate_interval])))", "legendFormat": "{{job}}" }
              ]
            },
            {
              "id": 4,
              "type": "timeseries",
              "title": "Memoria",
              "gridPos": { "x": 12, "y": 8, "w": 12, "h": 8 },
              "datasource": { "type": "prometheus", "uid": "prometheus" },
              "fieldConfig": { "defaults": { "unit": "bytes" }, "overrides": [] },
              "options": { "legend": { "displayMode": "table", "placement": "right", "calcs": ["lastNotNull", "max"] }, "tooltip": { "mode": "multi" } },
              "targets": [
                { "refId": "A", "datasource": { "type": "prometheus", "uid": "prometheus" }, "expr": "sum by (job) (dotnet_process_memory_working_set_bytes)", "legendFormat": "{{job}}" }
              ]
            },
            {
              "id": 5,
              "type": "timeseries",
              "title": "Eventos enviados (por resultado)",
              "gridPos": { "x": 0, "y": 16, "w": 12, "h": 8 },
              "datasource": { "type": "prometheus", "uid": "prometheus" },
              "fieldConfig": { "defaults": { "unit": "ops" }, "overrides": [] },
              "options": { "legend": { "displayMode": "table", "placement": "right", "calcs": ["lastNotNull", "max"] }, "tooltip": { "mode": "multi" } },
              "targets": [
                { "refId": "A", "datasource": { "type": "prometheus", "uid": "prometheus" }, "expr": "sum by (job, outcome) (rate(stratum_messaging_sent_total[$__rate_interval]))", "legendFormat": "{{job}} {{outcome}}" }
              ]
            },
            {
              "id": 6,
              "type": "timeseries",
              "title": "Eventos procesados (por resultado)",
              "gridPos": { "x": 12, "y": 16, "w": 12, "h": 8 },
              "datasource": { "type": "prometheus", "uid": "prometheus" },
              "fieldConfig": { "defaults": { "unit": "ops" }, "overrides": [] },
              "options": { "legend": { "displayMode": "table", "placement": "right", "calcs": ["lastNotNull", "max"] }, "tooltip": { "mode": "multi" } },
              "targets": [
                { "refId": "A", "datasource": { "type": "prometheus", "uid": "prometheus" }, "expr": "sum by (job, outcome) (rate(stratum_messaging_processed_total[$__rate_interval]))", "legendFormat": "{{job}} {{outcome}}" }
              ]
            }{{{(processes ? ProcessesPanel : string.Empty)}}}
          ]
        }

        """;

    /// <summary>Its lines in AddStratumServices, after the gateway's: Keycloak (with identity), Caddy and the gateway behind it.</summary>
    internal static string AppHostLines(string appHostName, IReadOnlyList<AspireService> services, string? identity, string? gatewayMode, string gatewayVariable,
        Func<AspireService, string> variable, Func<AspireService, bool>? isModule, bool monitoring = false, ServerBackups? backups = null, string? webVariable = null)
    {
        var sb = new StringBuilder();
        sb.Append("        // On the server (\"stratum deploy add docker --public-url\"): see StratumServer.\n")
          .Append("        if (server is not null)\n        {\n");
        if (identity == IdentityGenerator.Keycloak)
        {
            sb.Append(IdentityGenerator.ServerLines(appHostName, services, gatewayMode, gatewayVariable, variable, isModule, webVariable));
        }

        if (monitoring)
        {
            sb.Append("            // The monitoring (\"stratum deploy monitoring on\"): Grafana at <public address>/grafana (user admin, password\n")
              .Append("            // grafana-admin in .deploy/secrets.json) with Prometheus, Loki and Tempo: every service's metrics, logs and traces,\n")
              .Append("            // kept 15 days in its volume. Its collector passes them on to the Aspire dashboard too (server.Collector).\n")
              .Append(CultureInfo.InvariantCulture, $"            var grafana = builder.AddContainer(\"grafana\", \"{GrafanaImage}\", \"{GrafanaTag}\")\n")
              .Append("                .WithVolume(\"grafana-data\", \"/data\")\n")
              .Append("                .WithHttpEndpoint(targetPort: 3000, name: \"http\")\n")
              .Append("                .WithEndpoint(targetPort: 4317, name: \"otlp\", scheme: \"http\")\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithBindMount(\"{GrafanaFolder}/stratum.g.yaml\", \"/otel-lgtm/grafana/conf/provisioning/dashboards/stratum.yaml\", isReadOnly: true)\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithBindMount(\"{GrafanaFolder}/dashboards\", \"/otel-lgtm/grafana/conf/provisioning/dashboards/stratum\", isReadOnly: true)\n")
              .Append("                .WithEnvironment(\"GF_SERVER_ROOT_URL\", server.Url + \"/grafana/\")\n")
              .Append("                .WithEnvironment(\"GF_SERVER_SERVE_FROM_SUB_PATH\", \"true\")\n")
              .Append("                .WithEnvironment(\"GF_AUTH_ANONYMOUS_ENABLED\", \"false\")   // the image opens it to anyone as admin otherwise\n")
              .Append("                .WithEnvironment(\"GF_SECURITY_ADMIN_PASSWORD\", server.Secret(\"grafana-admin\"))\n")
              .Append("                .WithEnvironment(\"GF_SECURITY_COOKIE_SECURE\", \"true\")\n")
              .Append("                .WithEnvironment(\"GF_DASHBOARDS_DEFAULT_HOME_DASHBOARD_PATH\", \"/otel-lgtm/grafana/conf/provisioning/dashboards/stratum/services.g.json\")\n")
              .Append("                .WithEnvironment(\"PROMETHEUS_EXTRA_ARGS\", \"--storage.tsdb.retention.time=15d\")\n")
              .Append("                .WithEnvironment(\"LOKI_EXTRA_ARGS\", \"-store.retention=15d -compactor.retention-enabled=true -compactor.delete-request-store=filesystem\")\n")
              .Append("                .WithEnvironment(\"OTEL_EXPORTER_OTLP_ENDPOINT\", \"http://compose-dashboard:18890\");   // and on to the dashboard (OTLP/HTTP)\n")
              .Append("            server.Collector = \"http://grafana:4317\";\n");
        }

        if (backups is not null)
        {
            sb.Append(ServerBackups.AppHostLines(backups, identity == IdentityGenerator.Keycloak));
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
          .Append(monitoring
              ? "                .WithEnvironment(\"GRAFANA_URL\", grafana.GetEndpoint(\"http\"))\n"
              : $"                .WithEnvironment(\"GRAFANA_URL\", {gatewayVariable}.GetEndpoint(\"http\"))   // no monitoring: /grafana goes to the gateway\n")
          .Append(CultureInfo.InvariantCulture, $"                .WaitFor({gatewayVariable});\n")
          .Append("            // Behind Caddy: the gateway takes the scheme (https) and the client's address from its X-Forwarded-* headers.\n")
          .Append(CultureInfo.InvariantCulture, $"            {gatewayVariable}.WithEnvironment(\"ASPNETCORE_FORWARDEDHEADERS_ENABLED\", \"true\");\n")
          .Append("        }\n\n");
        return sb.ToString();
    }

    /// <summary>
    /// Written by the AppHost in .deploy/clients.sh: makes in the Keycloak that is running the clients of the services it doesn't have (or
    /// brings them up to date), with its own admin account, from inside its container: no password goes through here.
    /// </summary>
    internal const string ClientsScript = """
        #!/usr/bin/env bash
        # Written by Stratum's AppHost when it deploys. The clients the services sign in with on their own account and the roles of the
        # permissions, in the Keycloak that is already running (it imports its realm only the first time). It can be run as many times as you like.
        set -euo pipefail
        here="$(cd "$(dirname "$0")" && pwd)"
        keycloak="$(docker ps --filter label=com.docker.compose.service=keycloak --format '{{.ID}}|{{.Label "com.docker.compose.project.working_dir"}}' | awk -F'|' -v app="$(dirname "$(dirname "$here")")" 'index($2, app) == 1 { print $1; exit }')"
        [[ -n "$keycloak" ]] || { echo "Keycloak no está en marcha." >&2; exit 1; }
        # The roles of the permissions (stratum access) it doesn't have yet. The first time, each one goes to the users that have it in
        # the system's realm; to the rest you give them yourself (Users → Role mapping).
        if [[ -s "$here/roles.txt" ]]; then
          docker exec -i "$keycloak" bash -c '
            set -e
            admin=/opt/keycloak/bin/kcadm.sh; session=/tmp/stratum-$$
            trap "rm -f $session" EXIT
            KC_CLI_PASSWORD="$KC_BOOTSTRAP_ADMIN_PASSWORD" "$admin" config credentials --config "$session" --server "http://localhost:8080${KC_HTTP_RELATIVE_PATH:-}" --realm master --user "$KC_BOOTSTRAP_ADMIN_USERNAME" 2>/dev/null </dev/null \
              || { echo "Keycloak no deja entrar a su administrador (¿le has cambiado la contraseña?)." >&2; exit 1; }
            while IFS=" " read -r role users; do
              if "$admin" get "roles/$role" --config "$session" -r REALM >/dev/null 2>&1 </dev/null; then continue; fi
              "$admin" create roles --config "$session" -r REALM -s "name=$role" >/dev/null 2>&1 </dev/null
              given=""
              for user in $users; do
                if "$admin" add-roles --config "$session" -r REALM --uusername "$user" --rolename "$role" >/dev/null 2>&1 </dev/null; then given="$given $user"; fi
              done
              echo "Keycloak: rol $role creado${given:+ y dado a$given}. Dáselo a quien le toque: /auth/admin, Users, Role mapping."
            done' < "$here/roles.txt"
        fi
        # Customers that register (stratum identity registration): open once Keycloak can send emails, that is how they prove their address.
        # "Email as username" stays as it is there: turned on, whoever already had an account would lose their user name.
        if [[ -s "$here/registration.txt" ]]; then
          docker exec -i "$keycloak" bash -c '
            set -e
            admin=/opt/keycloak/bin/kcadm.sh; session=/tmp/stratum-$$
            trap "rm -f $session" EXIT
            KC_CLI_PASSWORD="$KC_BOOTSTRAP_ADMIN_PASSWORD" "$admin" config credentials --config "$session" --server "http://localhost:8080${KC_HTTP_RELATIVE_PATH:-}" --realm master --user "$KC_BOOTSTRAP_ADMIN_USERNAME" 2>/dev/null </dev/null \
              || { echo "Keycloak no deja entrar a su administrador (¿le has cambiado la contraseña?)." >&2; exit 1; }
            read -r wanted role || true
            now="$("$admin" get realms/REALM --config "$session" --fields registrationAllowed,verifyEmail,internationalizationEnabled,"smtpServer(host)" 2>/dev/null </dev/null | tr -d " \n")"
            if [ "$wanted" != on ]; then
              case "$now" in *"\"registrationAllowed\":true"*)
                "$admin" update realms/REALM --config "$session" -s registrationAllowed=false >/dev/null </dev/null
                echo "Keycloak: registro cerrado. Quien ya se registró sigue teniendo su cuenta.";;
              esac
              exit 0
            fi
            case "$now" in *"\"host\":\""?*) ;; *)
              echo "Keycloak: el registro sigue cerrado, falta el correo de salida. Ponlo en /auth/admin (realm REALM, Realm settings, Email) y vuelve a desplegar o ejecuta: bash .deploy/clients.sh"
              exit 0;;
            esac
            if [ -n "$role" ]; then "$admin" add-roles --config "$session" -r REALM --rname default-roles-REALM --rolename "$role" >/dev/null 2>&1 </dev/null || { echo "Keycloak: el registro sigue cerrado, no se ha podido dar el rol $role a quien se registre." >&2; exit 1; }; fi
            case "$now" in *"\"internationalizationEnabled\":true"*) ;; *)
              "$admin" update realms/REALM --config "$session" -s internationalizationEnabled=true -s "supportedLocales=[\"es\",\"en\"]" -s defaultLocale=es >/dev/null </dev/null;;
            esac
            case "$now" in *"\"registrationAllowed\":true"*"\"verifyEmail\":true"*|*"\"verifyEmail\":true"*"\"registrationAllowed\":true"*) ;; *)
              "$admin" update realms/REALM --config "$session" -s registrationAllowed=true -s verifyEmail=true -s resetPasswordAllowed=true >/dev/null </dev/null
              echo "Keycloak: registro abierto${role:+, con el rol $role}. A quien entre con un correo sin comprobar, Keycloak le pedirá que lo confirme.";;
            esac' < "$here/registration.txt"
        fi
        shopt -s nullglob
        for file in "$here"/clients/*.json; do
          docker exec -i "$keycloak" bash -c '
            set -e
            admin=/opt/keycloak/bin/kcadm.sh; session=/tmp/stratum-$$
            trap "rm -f $session $session.json" EXIT
            cat > "$session.json"
            KC_CLI_PASSWORD="$KC_BOOTSTRAP_ADMIN_PASSWORD" "$admin" config credentials --config "$session" --server "http://localhost:8080${KC_HTTP_RELATIVE_PATH:-}" --realm master --user "$KC_BOOTSTRAP_ADMIN_USERNAME" 2>/dev/null \
              || { echo "Keycloak no deja entrar a su administrador (¿le has cambiado la contraseña?)." >&2; exit 1; }
            found="$("$admin" get clients --config "$session" -r REALM -q "clientId=$1" --fields id --format csv --noquotes 2>/dev/null)"
            if [ -n "$found" ]; then
              "$admin" update "clients/$found" --config "$session" -r REALM -f "$session.json" >/dev/null
            else
              "$admin" create clients --config "$session" -r REALM -f "$session.json" >/dev/null 2>&1
              echo "Keycloak: cliente $1 creado."
            fi' _ "$(basename "$file" .json)" < "$file"
        done
        """;

    private static string Indented(string text) => string.Join("\n", text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.Length == 0 ? l : "                    " + l));

    /// <summary>The StratumServer class of StratumServices.g.cs.</summary>
    internal static string Helper(string publicUrl) => $$""""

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

            /// <summary>A folder of the server's own in .deploy (its backups...): never in git, only yours.</summary>
            public string Folder(string name)
            {
                var folder = Directory.CreateDirectory(Path.Combine(state, name));
                if (!OperatingSystem.IsWindows())
                {
                    folder.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                }

                return Path.Combine("{{StateFolder}}", name);
            }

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
                Registration(realm);
                var services = new global::System.Collections.Generic.List<global::System.Text.Json.Nodes.JsonObject>();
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

                    if (id is not null && id.StartsWith(realm["realm"]?.GetValue<string>() + "-service-", StringComparison.Ordinal))
                    {
                        client["secret"] = Secret(id);   // a service that reads others on its own account
                        services.Add(client);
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

                ServiceClients(realm["realm"]!.GetValue<string>(), services, Roles(realm));
                var folder = Path.Combine(state, "realm");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, Path.GetFileName(realmFile)),
                    realm.ToJsonString(new global::System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
                return Path.Combine("{{StateFolder}}", "realm");
            }

            /// <summary>
            /// Customers that register ("stratum identity registration"): the realm goes in closed, and clients.sh opens it once Keycloak has
            /// where to send its emails (its console: Realm settings, Email). Without them nobody could prove their address.
            /// </summary>
            private void Registration(global::System.Text.Json.Nodes.JsonObject realm)
            {
                var file = Path.Combine(state, "registration.txt");
                File.Delete(file);
                var attributes = realm["attributes"] as global::System.Text.Json.Nodes.JsonObject;
                if (attributes?["{{IdentityGenerator.RegistrationAttribute}}"]?.GetValue<string>() is not { } wanted)
                {
                    return;   // yours: as the realm's file says
                }

                File.WriteAllText(file, $"{wanted} {attributes["{{IdentityGenerator.RegistrationRoleAttribute}}"]?.GetValue<string>()}".TrimEnd() + "\n");
                if (realm["smtpServer"]?["from"]?.GetValue<string>()?.EndsWith(".test", StringComparison.Ordinal) == true)
                {
                    realm.Remove("smtpServer");   // the inbox of "aspire run"
                }

                realm["registrationAllowed"] = false;
                realm["verifyEmail"] = false;
            }

            /// <summary>"employee demo ana": each role of the realm and the users that have it there.</summary>
            private static global::System.Collections.Generic.List<string> Roles(global::System.Text.Json.Nodes.JsonObject realm)
            {
                var users = (realm["users"] as global::System.Text.Json.Nodes.JsonArray ?? []).OfType<global::System.Text.Json.Nodes.JsonObject>().ToList();
                return [.. ((realm["roles"] as global::System.Text.Json.Nodes.JsonObject)?["realm"] as global::System.Text.Json.Nodes.JsonArray ?? [])
                    .OfType<global::System.Text.Json.Nodes.JsonObject>().Select(r => r["name"]?.GetValue<string>()).OfType<string>()
                    .Where(role => role.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && role is not ("offline_access" or "uma_authorization") && !role.StartsWith("default-roles-", StringComparison.Ordinal))
                    .Select(role => string.Join(' ', users
                        .Where(u => (u["realmRoles"] as global::System.Text.Json.Nodes.JsonArray ?? []).Any(r => r?.GetValue<string>() == role))
                        .Select(u => u["username"]?.GetValue<string>()).OfType<string>().Prepend(role)))];
            }

            /// <summary>
            /// Keycloak imports the realm only the first time: the clients of the services it doesn't have yet are made by clients.sh, that the
            /// deployment from GitHub runs (by hand: bash .deploy/clients.sh, next to the AppHost, once the system is up).
            /// </summary>
            private void ServiceClients(string realm, global::System.Collections.Generic.List<global::System.Text.Json.Nodes.JsonObject> clients, global::System.Collections.Generic.List<string> roles)
            {
                var folder = Path.Combine(state, "clients");
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                var script = Path.Combine(state, "clients.sh");
                File.Delete(script);
                File.WriteAllText(Path.Combine(state, "roles.txt"), string.Concat(roles.Select(r => r + "\n")));
                if (clients.Count == 0 && roles.Count == 0 && !File.Exists(Path.Combine(state, "registration.txt")))
                {
                    return;
                }

                Folder("clients");
                foreach (var client in clients)
                {
                    File.WriteAllText(Path.Combine(folder, client["clientId"]!.GetValue<string>() + ".json"), client.ToJsonString() + "\n");
                }

                File.WriteAllText(script, """
        {{Indented(ClientsScript)}}
                            """.Replace("REALM", realm, StringComparison.Ordinal).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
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
                        service.Ports = [.. service.Ports.Where(p => p.Contains(':', StringComparison.Ordinal))
                            .Select(p => p.StartsWith("127.0.0.1:", StringComparison.Ordinal) ? p : "127.0.0.1:" + p)];
                    }

                    // Aspire points every service's telemetry at its dashboard when it writes the file: with the monitoring,
                    // at Grafana's collector instead (not Grafana's own: it passes everything on to the dashboard).
                    if (Collector is not null && name != "grafana" && service.Environment.ContainsKey("OTEL_EXPORTER_OTLP_ENDPOINT"))
                    {
                        service.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = Collector;
                        service.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc";
                    }
                }
            }

            /// <summary>Where the services send their telemetry (OTLP/gRPC) with the monitoring on, or null: the dashboard.</summary>
            public string? Collector { get; set; }
        }

        """";
}
