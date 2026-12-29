using System.Net.Http.Json;
using System.Text.Json;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

// What each running service reports on GET /_stratum/processes (Stratum.Messaging.ProcessesSnapshot), as JSON.

/// <param name="History">A line each: date | step | what | where it went.</param>
public sealed record RunningProcess(
    Guid Id, string Process, Guid EntityId, string Step, string Status, DateTime StartedAt, DateTime UpdatedAt, DateTime? DueAt, DateTime? FinishedAt,
    int Attempts, string? LastError, string? History)
{
    public const string Running = "running";
    public const string Stuck = "stuck";

    /// <summary>What has happened to it, oldest first.</summary>
    public IReadOnlyList<ProcessEntry> Entries => [.. (History ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Split('|')).Where(p => p.Length == 4 && DateTime.TryParse(p[0], null, System.Globalization.DateTimeStyles.RoundtripKind, out _))
        .Select(p => new ProcessEntry(DateTime.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind), p[1], p[2], p[3]))];

    /// <summary>Its time ran out and the service hasn't dealt with it (it's stopped, or its clock is).</summary>
    public bool IsLate(DateTime utcNow) => Status == Running && DueAt < utcNow.AddMinutes(-2);
}

public sealed record ProcessEntry(DateTime At, string Step, string What, string Goes)
{
    /// <summary>In words: "event:PaymentCaptured" → "llegó PaymentCaptured".</summary>
    public string Text => (What.Split(':', 2) is [var kind, var name] ? (kind, name) : (What, string.Empty)) switch
    {
        ("start", _) => "empieza",
        ("event", var e) => $"llegó {e}",
        ("late", var e) => $"llegó {e} cuando ya no se esperaba",
        ("operation", var o) => $"se hizo {o}",
        ("limit", _) => Goes == RunningProcess.Stuck ? "se acabó el tiempo y no hay nada previsto" : "se acabó el tiempo",
        ("notNeeded", var e) => e.Length > 0 ? $"llegó {e}, pero ya no hacía falta" : "se acabó el tiempo, pero ya no hacía falta nada",
        ("failed", _) => "falló varias veces lo que toca al acabarse el tiempo",
        ("deleted", _) => "se borró",
        ("retry", _) => "alguien pide intentarlo otra vez",
        _ => What,
    };
}

public sealed record RunningShape(string Name, string Entity, IReadOnlyList<RunningStep> Steps);

public sealed record RunningStep(string Name, double? LimitSeconds, string? OnLimit);

public sealed record RunningSnapshot(string Service, DateTime GeneratedAt, IReadOnlyList<RunningShape> Processes, IReadOnlyDictionary<string, int> Counts, IReadOnlyList<RunningProcess> Instances, string? Problem);

/// <param name="Problem">Why there's no snapshot, in words; null with one.</param>
public sealed record ProcessProbe(string Service, string Url, RunningSnapshot? Snapshot, string? Problem);

/// <summary>What the processes of the system are doing now: asked to each service that has some and is running in Development.</summary>
public static class RunningProcesses
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<IReadOnlyList<ProcessProbe>> ProbeAsync(HttpClient http, string root, string? status, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        var services = AspireGenerator.Discover(root).Where(s => s.Definition.Processes is { Count: > 0 });
        return await Task.WhenAll(services.Select(s => ProbeAsync(http, s.Definition.Service.Name, ServiceUrls.Http(Path.GetFullPath(Path.Combine(root, s.RelativeDirectory)), s.Definition.Service.Name), status, max, cancellationToken))).ConfigureAwait(false);
    }

    private static async Task<ProcessProbe> ProbeAsync(HttpClient http, string service, string url, string? status, int max, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(new Uri($"{url}/_stratum/processes?max={max}{(status is null ? string.Empty : "&status=" + Uri.EscapeDataString(status))}"), cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new(service, url, null, "Responde, pero sin sus procesos: vuelve a arrancarlo con el código de ahora, en Development.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new(service, url, null, $"HTTP {(int)response.StatusCode}");
            }

            var snapshot = await response.Content.ReadFromJsonAsync<RunningSnapshot>(Json, cancellationToken).ConfigureAwait(false);
            return new(service, url, snapshot, snapshot?.Problem is { } problem ? $"No puede leer sus procesos (¿falta aplicar la migración?): {problem}" : null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(service, url, null, "No está arrancado.");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return new(service, url, null, e.Message);
        }
    }

    /// <summary>Asks a service to do now what comes when the time of a process runs out.</summary>
    /// <returns>What to say; throws a <see cref="StratumException"/> when it can't.</returns>
    public static async Task<string> RetryAsync(HttpClient http, string root, string service, Guid id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        var found = AspireGenerator.Discover(root).FirstOrDefault(s => s.Definition.Service.Name.Equals(service, StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"No encuentro el servicio {service}.");
        try
        {
            using var response = await http.PostAsync(new Uri($"{ServiceUrls.Http(Path.GetFullPath(Path.Combine(root, found.RelativeDirectory)), found.Definition.Service.Name)}/_stratum/processes/retry/{id}"), null, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? $"{found.Definition.Service.Name} lo intenta otra vez en unos segundos."
                : throw new StratumException(response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity ? "Ese proceso ya ha terminado, o acaba de moverse solo: míralo otra vez." : $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new StratumException($"{found.Definition.Service.Name} no está arrancado.");
        }
    }
}
