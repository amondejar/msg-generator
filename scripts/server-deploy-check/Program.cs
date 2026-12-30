// The server's helpers of a generated AppHost, run against a copy of its Realms folder:
//   dotnet run -- <apphost copy> <realm file> <gateway client> <spa client> <scenarios client>
// Prints what it checked; exit code 1 at the first thing that isn't right.
#nullable enable
using System.Text.Json.Nodes;
using Aspire.Hosting.Docker.Resources;

var (appHost, realmFile, gatewayClient, spaClient, scenariosClient) = (args[0], args[1], args[2], args[3], args[4]);
var failures = new List<string>();
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok" : "FAIL")}: {what}");
    if (!ok)
    {
        failures.Add(what);
    }
}

var builder = new Builder(appHost, new Dictionary<string, string?>());
var server = new StratumServer(builder, "https://1-2-3-4.sslip.io");
Check(server.Url == "https://1-2-3-4.sslip.io" && server.Host == "1-2-3-4.sslip.io", "the public address and Caddy's host");

var folder = server.Realm(realmFile, gatewayClient, spaClient, scenariosClient);
var written = Path.Combine(appHost, folder, Path.GetFileName(realmFile));
var realm = JsonNode.Parse(File.ReadAllText(written))!.AsObject();
var clients = realm["clients"]!.AsArray().OfType<JsonObject>().ToDictionary(c => c["clientId"]!.GetValue<string>());
Check(realm["sslRequired"]?.GetValue<string>() == "external", "the realm requires HTTPS");
Check(clients[gatewayClient]["redirectUris"]!.ToJsonString() == "[\"https://1-2-3-4.sslip.io/*\"]"
      && clients[spaClient]["redirectUris"]!.ToJsonString() == "[\"https://1-2-3-4.sslip.io/*\"]",
    "the browser's clients only go back to the public address");
Check(clients[gatewayClient]["secret"]?.GetValue<string>() == server.Secret("gateway-client"), "the gateway's secret is the server's");
Check(clients[scenariosClient]["enabled"]?.GetValue<bool>() == false, "the scenarios' client (password grant) is off");
var passwords = realm["users"]!.AsArray().OfType<JsonObject>()
    .SelectMany(u => u["credentials"]!.AsArray().OfType<JsonObject>().Select(c => (User: u["username"]!.GetValue<string>(), Value: c["value"]!.GetValue<string>())))
    .ToList();
Check(passwords.Count > 0 && passwords.All(p => p.Value == server.Secret($"user-{p.User}") && p.Value.Length >= 32), "the users' passwords are the server's");

// The services that sign in to read others: their secrets are the server's, and clients.sh makes them in a Keycloak that had its realm already.
var own = clients.Where(c => c.Key.StartsWith(realm["realm"]!.GetValue<string>() + "-service-", StringComparison.Ordinal)).ToList();
var script = Path.Combine(appHost, ".deploy", "clients.sh");
Check(own.All(c => c.Value["secret"]?.GetValue<string>() == server.Secret(c.Key) && File.Exists(Path.Combine(appHost, ".deploy", "clients", c.Key + ".json"))) && (own.Count == 0 || File.Exists(script)),
    $"the clients of the services ({own.Count}) have the server's secrets, and the script that makes them");
if (own.Count > 0)
{
    var text = File.ReadAllText(script);
    Check(text.StartsWith("#!/usr/bin/env bash\n", StringComparison.Ordinal) && !text.Contains('\r') && text.Contains($"-r {realm["realm"]!.GetValue<string>()} ", StringComparison.Ordinal)
          && own.All(c => !text.Contains(server.Secret(c.Key), StringComparison.Ordinal)), "the script is for this realm and has no secret in it");
}

// The roles of the permissions (stratum access), with the users that have each one in the realm: clients.sh makes the ones that aren't there.
var roles = ((realm["roles"] as JsonObject)?["realm"] as JsonArray ?? []).OfType<JsonObject>().Select(r => r["name"]!.GetValue<string>())
    .Where(r => r is not ("offline_access" or "uma_authorization") && !r.StartsWith("default-roles-", StringComparison.Ordinal)).ToList();   // Keycloak's own
var listed = File.ReadAllLines(Path.Combine(appHost, ".deploy", "roles.txt"));
Check(listed.Select(l => l.Split(' ')[0]).SequenceEqual(roles) && (roles.Count == 0 || File.Exists(script))
      && realm["users"]!.AsArray().OfType<JsonObject>().All(u => (u["realmRoles"] as JsonArray ?? []).Select(r => r!.GetValue<string>()).Where(roles.Contains)
          .All(r => listed.Single(l => l.Split(' ')[0] == r).Split(' ').Skip(1).Contains(u["username"]!.GetValue<string>()))),
    $"the roles of the permissions ({roles.Count}) and who has them, for a Keycloak that is already running");

// Customers that register (stratum identity registration): the realm goes in closed, without the local inbox, and clients.sh opens it.
var wanted = (JsonNode.Parse(File.ReadAllText(Path.Combine(appHost, realmFile)))!["attributes"] as JsonObject)?["stratum.registration"]?.GetValue<string>();
var registration = Path.Combine(appHost, ".deploy", "registration.txt");
Check(wanted is null
        ? !File.Exists(registration)
        : File.ReadAllText(registration).StartsWith(wanted, StringComparison.Ordinal) && realm["registrationAllowed"]!.GetValue<bool>() == false && realm["verifyEmail"]!.GetValue<bool>() == false
          && realm["smtpServer"] is null && File.ReadAllText(script).Contains("registration.txt", StringComparison.Ordinal),
    $"the registration of customers ({wanted ?? "never touched"}) waits for Keycloak to have where to send its emails");

// The web's keys (stratum web): out of its container.
if (typeof(StratumDeploy).GetMethod("KeepWebKeys") is { } keep)
{
    var web = new ComposeFile();
    web.Services["web"] = new Service();
    keep.Invoke(null, [web, "web", "x-web-keys"]);
    keep.Invoke(null, [new ComposeFile(), "web", "x-web-keys"]);   // published without it: nothing to do
    Check(web.Services["web"].Volumes.Single() is { Type: "volume", Source: "x-web-keys", Target: "/home/app" } && web.Volumes.ContainsKey("x-web-keys"), "the web keeps the keys of its forms in a volume");
}

var admin = server.Secret("keycloak-admin");
var again = new StratumServer(builder, "https://1-2-3-4.sslip.io");
Check(again.Secret("gateway-client") == server.Secret("gateway-client") && again.Secret("keycloak-admin") == admin,
    "the passwords stay from one deploy to the next (.deploy/secrets.json)");
Check(File.ReadAllText(Path.Combine(appHost, ".deploy", ".gitignore")).Contains('*'), ".deploy stays out of git");
Check(OperatingSystem.IsWindows() || (File.GetUnixFileMode(Path.Combine(appHost, ".deploy", "secrets.json")) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
    "only you can read secrets.json");

var compose = new ComposeFile();
compose.Services["caddy"] = new Service { Ports = ["80:80", "443:443"] };
compose.Services["gateway"] = new Service { Ports = ["8080"] };
compose.Services["compose-dashboard"] = new Service { Ports = ["18888:18888"], Restart = "always" };
compose.Services["orders"] = new Service { Environment = { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://compose-dashboard:18889", ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc" } };
compose.Services["grafana"] = new Service { Environment = { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://compose-dashboard:18890" } };
server.Lockdown(compose);
Check(compose.Services["orders"].Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] == "http://compose-dashboard:18889",
    "without the monitoring, the telemetry goes to the dashboard");
server.Collector = "http://grafana:4317";
server.Lockdown(compose);
Check(compose.Services["orders"].Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] == "http://grafana:4317"
      && compose.Services["grafana"].Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] == "http://compose-dashboard:18890",
    "with the monitoring, the services' telemetry goes to Grafana's collector, which passes it on to the dashboard");
Check(string.Join(",", compose.Services["caddy"].Ports) == "80:80,443:443" && compose.Services["gateway"].Ports.Count == 0
      && string.Join(",", compose.Services["compose-dashboard"].Ports) == "127.0.0.1:18888:18888",
    "only Caddy is public; the rest only on the server");
Check(compose.Services["gateway"].Restart == "unless-stopped" && compose.Services["compose-dashboard"].Restart == "always", "the containers come back after a restart");

var moved = new StratumServer(new Builder(appHost, new Dictionary<string, string?> { ["STRATUM_PUBLIC_URL"] = "https://shop.example.com" }), "https://1-2-3-4.sslip.io");
Check(moved.Url == "https://shop.example.com", "STRATUM_PUBLIC_URL changes the address at deploy time");
var rejected = false;
try
{
    _ = new StratumServer(new Builder(appHost, new Dictionary<string, string?> { ["STRATUM_PUBLIC_URL"] = "http://shop.example.com/x" }), "https://1-2-3-4.sslip.io");
}
catch (InvalidOperationException)
{
    rejected = true;
}

Check(rejected, "an address without https or with a path is refused");
return failures.Count == 0 ? 0 : 1;

internal sealed class Builder(string directory, Dictionary<string, string?> settings) : IDistributedApplicationBuilder, Microsoft.Extensions.Configuration.IConfiguration
{
    public string AppHostDirectory => directory;

    public Microsoft.Extensions.Configuration.IConfiguration Configuration => this;

    public string? this[string key] => settings.GetValueOrDefault(key);
}
