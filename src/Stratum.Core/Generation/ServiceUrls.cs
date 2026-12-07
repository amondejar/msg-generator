using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Where the services of a system answer in Development (their launchSettings.json, the same with "aspire run" as
/// with "dotnet run"), and what each one tells about its messages (GET /_stratum/messaging): for Stratum Studio's
/// event traces and for the scenarios.
/// </summary>
public static class ServiceUrls
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new UtcDateTimeConverter() } };

    /// <summary>The service's http address: its launchSettings.json, else the port Stratum gave it.</summary>
    public static string Http(string serviceDirectory, string serviceName) =>
        FromLaunchSettings(Path.Combine(serviceDirectory, "src", $"{serviceName}.Api", "Properties", "launchSettings.json"))
        ?? $"http://localhost:{ServiceName.DevPort(serviceName)}";

    /// <summary>The gateway's http address (Shop.Gateway), or null when the system has none.</summary>
    public static string? Gateway(string root)
    {
        var full = Path.GetFullPath(root);
        var name = AspireGenerator.DefaultSystemName(full);
        var folder = Path.Combine(full, GatewayGenerator.ProjectName(name));
        return Directory.Exists(folder)
            ? FromLaunchSettings(Path.Combine(folder, "Properties", "launchSettings.json")) ?? $"http://localhost:{ServiceName.DevPort(name + "Gateway")}"
            : null;
    }

    /// <summary>What a running service sent and received lately; Offline when nothing answers.</summary>
    public static async Task<ServiceProbe> ProbeAsync(HttpClient http, string name, string directory, string url, int minutes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        try
        {
            using var response = await http.GetAsync(new Uri($"{url}/_stratum/messaging?minutes={minutes}&max=300"), cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new(name, directory, url, ProbeState.NoEndpoint,
                    "Responde, pero sin /_stratum/messaging: actualiza sus paquetes (stratum upgrade) y arráncalo en Development.", null);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new(name, directory, url, ProbeState.Error, $"HTTP {(int)response.StatusCode}", null);
            }

            var snapshot = await response.Content.ReadFromJsonAsync<ServiceSnapshot>(Json, cancellationToken).ConfigureAwait(false);
            return new(name, directory, url, ProbeState.Ok, null, snapshot);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(name, directory, url, ProbeState.Offline, "No está arrancado (nada responde en ese puerto).", null);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return new(name, directory, url, ProbeState.Error, e.Message, null);
        }
    }

    private static string? FromLaunchSettings(string launch)
    {
        try
        {
            if (File.Exists(launch) && JsonNode.Parse(File.ReadAllText(launch))?["profiles"] is JsonObject profiles)
            {
                foreach (var (_, profile) in profiles)
                {
                    var urls = profile?["applicationUrl"]?.GetValue<string>()?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
                    if (urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) is { } http)
                    {
                        return http.TrimEnd('/');
                    }
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Unreadable launchSettings: the default port.
        }

        return null;
    }

    /// <summary>Dates from the services are UTC; some come without the "Z".</summary>
    private sealed class UtcDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var value = reader.GetDateTime();
            return value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            };
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }
}
