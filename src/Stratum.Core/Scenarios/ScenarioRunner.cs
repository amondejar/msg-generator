using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Stratum.Core.Generation;

namespace Stratum.Core.Scenarios;

/// <summary>Values of <see cref="StepResult.Status"/>.</summary>
public static class StepStatus
{
    public const string Running = "running";
    public const string Ok = "ok";
    public const string Failed = "failed";

    /// <summary>Not run: an earlier step failed.</summary>
    public const string Skipped = "skipped";
}

/// <summary>How a step went: <see cref="Details"/> are the differences, errors and what was seen.</summary>
public sealed record StepResult(int Number, string Kind, string Title, string Status, int DurationMs, string? Message, IReadOnlyList<string> Details, string? MessageId = null);

/// <summary>How a scenario went. <see cref="TraceId"/> is the trace of every request and event of the run.</summary>
public sealed record ScenarioResult(string Id, string Name, bool Ok, DateTime StartedAt, int DurationMs, string TraceId, IReadOnlyList<StepResult> Steps, IReadOnlyList<ScenarioProblem> Problems);

/// <summary>
/// Runs a scenario against the running system (Development): each request and test event carries the run's own trace
/// (traceparent), which the services pass on to the events they publish and to those their handlers publish; the
/// event steps look at what the services report (GET /_stratum/messaging) and only at that trace, so runs and
/// people sharing the system don't get in each other's way.
/// </summary>
public sealed class ScenarioRunner(string root, HttpClient? client = null)
{
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);
    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly HttpClient http = client ?? Shared;

    /// <summary>Runs <paramref name="id"/>; <paramref name="progress"/> hears of each step as it starts and ends.</summary>
    public async Task<ScenarioResult> RunAsync(string id, Action<StepResult>? progress = null, CancellationToken cancellationToken = default)
    {
        var system = ScenarioSystem.Of(root);
        var (scenario, problems) = ScenarioFiles.Load(root, id, system);
        var traceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var started = DateTime.UtcNow;
        if (scenario is null || problems.Count > 0)
        {
            return new ScenarioResult(id, scenario?.Name ?? id, false, started, 0, traceId, [], problems);
        }

        var run = new Run(system, traceId, started.AddSeconds(-2), new ScenarioJson.Variables(traceId[..8]));
        var results = new List<StepResult>();
        var clock = Stopwatch.StartNew();
        var failed = false;
        foreach (var step in scenario.Steps)
        {
            if (failed)
            {
                var skipped = new StepResult(step.Number, step.Kind, step.Title, StepStatus.Skipped, 0, null, []);
                results.Add(skipped);
                progress?.Invoke(skipped);
                continue;
            }

            progress?.Invoke(new StepResult(step.Number, step.Kind, step.Title, StepStatus.Running, 0, null, []));
            var watch = Stopwatch.StartNew();
            StepResult result;
            try
            {
                result = step.Kind switch
                {
                    StepKinds.Request => await RequestAsync(run, step, cancellationToken).ConfigureAwait(false),
                    StepKinds.Publish => await PublishAsync(run, step, cancellationToken).ConfigureAwait(false),
                    StepKinds.Event => await EventAsync(run, step, cancellationToken).ConfigureAwait(false),
                    StepKinds.NoEvent => await NoEventAsync(run, step, cancellationToken).ConfigureAwait(false),
                    _ => await WaitAsync(step, cancellationToken).ConfigureAwait(false),
                };
            }
            catch (ScenarioException e)
            {
                result = Fail(step, e.Message);
            }

            result = result with { DurationMs = (int)watch.ElapsedMilliseconds };
            failed = result.Status == StepStatus.Failed;
            results.Add(result);
            progress?.Invoke(result);
        }

        return new ScenarioResult(id, scenario.Name, !failed, started, (int)clock.ElapsedMilliseconds, traceId, results, problems);
    }

    /// <summary>The results as a JUnit report (GitHub Actions, Azure DevOps…): one test per scenario.</summary>
    public static string JUnit(IReadOnlyList<ScenarioResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var suite = new XElement("testsuite",
            new XAttribute("name", "stratum scenarios"),
            new XAttribute("tests", results.Count),
            new XAttribute("failures", results.Count(r => !r.Ok)),
            new XAttribute("time", Seconds(results.Sum(r => r.DurationMs))),
            results.Select(r => new XElement("testcase",
                new XAttribute("classname", "scenarios"),
                new XAttribute("name", r.Name),
                new XAttribute("time", Seconds(r.DurationMs)),
                r.Ok ? null : new XElement("failure",
                    new XAttribute("message", r.Problems.FirstOrDefault()?.ToString() ?? r.Steps.FirstOrDefault(s => s.Status == StepStatus.Failed)?.Message ?? "failed"),
                    string.Join("\n", r.Problems.Select(p => p.ToString()).Concat(r.Steps.Select(s =>
                        $"{(s.Status == StepStatus.Ok ? "✔" : s.Status == StepStatus.Failed ? "✕" : "·")} {s.Number}. {s.Title}{(s.Message is null ? string.Empty : ": " + s.Message)}" +
                        string.Concat(s.Details.Select(d => "\n      " + d)))))),
                new XElement("system-out", $"trace id: {r.TraceId}"))));
        return new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("testsuites", suite)).ToString();

        static string Seconds(int ms) => (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
    }

    private sealed record Run(ScenarioSystem System, string TraceId, DateTime Since, ScenarioJson.Variables Variables)
    {
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Tokens { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<StepResult> RequestAsync(Run run, ScenarioStep step, CancellationToken cancellationToken)
    {
        var target = run.System.Url(step.Target!) ?? throw new ScenarioException($"No sé dónde está {step.Target}.");
        var path = run.Variables.Text(step.Path!);
        using var request = new HttpRequestMessage(new HttpMethod(step.Method!), new Uri(target + path));
        Trace(request, run.TraceId);
        if (step.Source["headers"] is JsonObject headers)
        {
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, run.Variables.Text(ScenarioFiles.Text(value) ?? string.Empty));
            }
        }

        if (ScenarioFiles.Text(step.Source["as"]) is { } user)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(run, user, cancellationToken).ConfigureAwait(false));
        }

        if (step.Source["body"] is { } body)
        {
            request.Content = new StringContent(run.Variables.Apply(body)?.ToJsonString() ?? "null", Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Fail(step, e is TaskCanceledException
                ? $"{step.Target} no respondió en {http.Timeout.TotalSeconds:0} s."
                : $"{step.Target} no está arrancado (nada responde en {target}): arranca el sistema (aspire run) en Development.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var json = ScenarioJson.Parse(text);
            var status = (int)response.StatusCode;
            var expected = step.Source["expect"] is JsonValue e && e.TryGetValue<int>(out var code) ? code : (int?)null;
            if (expected is { } wanted ? status != wanted : status is < 200 or > 299)
            {
                return Fail(step, $"Esperaba {(expected is { } w ? w.ToString(CultureInfo.InvariantCulture) : "un 2xx")} y llegó {status} {response.ReasonPhrase}.", Snippet(json, text));
            }

            if (step.Source["response"] is { } wantedBody)
            {
                var differences = ScenarioJson.Differences(run.Variables.Apply(wantedBody), json);
                if (differences.Count > 0)
                {
                    return Fail(step, "La respuesta no es la esperada.", [.. differences, .. Snippet(json, text)]);
                }
            }

            var captured = Capture(run, step, json);
            return Ok(step, $"{status} {response.ReasonPhrase}", captured);
        }
    }

    private async Task<StepResult> PublishAsync(Run run, ScenarioStep step, CancellationToken cancellationToken)
    {
        var target = run.System.Url(step.From!) ?? throw new ScenarioException($"No sé dónde está {step.From}.");
        var payload = run.Variables.Apply(step.Source["payload"]) as JsonObject ?? [];
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{target}/_stratum/messaging/publish"))
        {
            Content = new StringContent(new JsonObject { ["topic"] = step.Topic, ["payload"] = payload.DeepClone() }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        Trace(request, run.TraceId);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var json = ScenarioJson.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return Fail(step, $"{step.From} no acepta eventos de prueba: actualiza sus paquetes (stratum upgrade) y arráncalo en Development.");
            }

            if (json?["ok"]?.GetValue<bool>() != true)
            {
                return Fail(step, ScenarioFiles.Text(json?["message"]) ?? $"HTTP {(int)response.StatusCode}");
            }

            var captured = Capture(run, step, payload);
            return Ok(step, ScenarioFiles.Text(json?["message"]), captured, ScenarioFiles.Text(json?["messageId"]));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Fail(step, $"{step.From} no está arrancado (nada responde en {target}).");
        }
    }

    private async Task<StepResult> EventAsync(Run run, ScenarioStep step, CancellationToken cancellationToken)
    {
        var expected = run.Variables.Apply(step.Source["payload"]);
        var deadline = DateTime.UtcNow + step.Within;
        List<string> lastDetails = [];
        string lastMessage = $"No se ha publicado {step.Topic} en {ScenarioFiles.Seconds(step.Within)}.";
        while (true)
        {
            var report = await ReportAsync(run, cancellationToken).ConfigureAwait(false);
            var (found, near) = Find(run, step, report, expected);
            if (found is not null)
            {
                var pending = new List<string>();
                var required = step.HandledBy ?? [.. found.Deliveries.Where(d => d.Status is not (DeliveryStatus.Unknown or DeliveryStatus.NotSubscribed)).Select(d => d.Service)];
                foreach (var service in required)
                {
                    var delivery = found.Deliveries.FirstOrDefault(d => ScenarioSystem.SameName(d.Service, service));
                    switch (delivery?.Status)
                    {
                        case DeliveryStatus.Processed:
                            break;
                        case DeliveryStatus.DeadLettered or DeliveryStatus.Unreadable:
                            return Fail(step, $"{delivery.Service} no pudo procesarlo ({(delivery.Status == DeliveryStatus.Unreadable ? "no puede leerlo" : $"falló {delivery.Attempts} veces")} → dead-letter).",
                                [delivery.LastError ?? "(sin error)"], found.MessageId);
                        case DeliveryStatus.NotSubscribed:
                            return Fail(step, $"{delivery.Service} no tiene handler para {found.Topic}: ¿falta recompilarlo y arrancarlo de nuevo?", [], found.MessageId);
                        case null:
                            pending.Add($"{service}: no lo escucha");
                            break;
                        default:
                            pending.Add($"{delivery.Service}: {Describe(delivery)}");
                            break;
                    }
                }

                if (pending.Count == 0)
                {
                    var payload = ScenarioJson.Parse(found.Payload);
                    var captured = Capture(run, step, payload);
                    run.Seen.Add(found.MessageId);
                    var handled = found.Deliveries.Where(d => d.Status == DeliveryStatus.Processed).Select(d => $"{d.Service} ({d.DurationMs} ms)").ToList();
                    return Ok(step, $"Publicado por {found.Publisher}{(handled.Count > 0 ? "; procesado por " + string.Join(", ", handled) : string.Empty)}.",
                        [.. captured, .. Untraced(run, found)], found.MessageId);
                }

                lastMessage = $"{found.Topic} se publicó, pero no lo han procesado todos en {ScenarioFiles.Seconds(step.Within)}.";
                lastDetails = pending;
            }
            else if (near is not null)
            {
                lastMessage = $"Se publicó {near.Topic}, pero no con esos datos.";
                lastDetails = [.. ScenarioJson.Differences(expected, ScenarioJson.Parse(near.Payload))];
            }
            else if (report.Events.Any(e => string.Equals(e.Topic, step.Topic, StringComparison.OrdinalIgnoreCase) && e.At >= run.Since && !run.Seen.Contains(e.MessageId)))
            {
                lastMessage = $"Se publicó {step.Topic}, pero sin la traza de esta ejecución: su servicio no la pasa a sus eventos (actualiza sus paquetes: stratum upgrade), " +
                              "o di qué datos lleva (\"payload\") para reconocerlo.";
                lastDetails = Offline(report);
            }
            else
            {
                lastDetails = Offline(report);
            }

            if (DateTime.UtcNow >= deadline)
            {
                return Fail(step, lastMessage, lastDetails, found?.MessageId);
            }

            await Task.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<StepResult> NoEventAsync(Run run, ScenarioStep step, CancellationToken cancellationToken)
    {
        var expected = run.Variables.Apply(step.Source["payload"]);
        var deadline = DateTime.UtcNow + step.Within;
        while (true)
        {
            var report = await ReportAsync(run, cancellationToken).ConfigureAwait(false);
            if (Find(run, step, report, expected).Found is { } found)
            {
                return Fail(step, $"Se publicó {found.Topic} (por {found.Publisher}) y no debía.", [found.Payload ?? string.Empty], found.MessageId);
            }

            if (DateTime.UtcNow >= deadline)
            {
                // Only the publisher matters: stopped, it can't be told whether it published it.
                var publisher = run.System.Route(step.Topic)?.Publisher;
                return Ok(step, $"No se publicó en {ScenarioFiles.Seconds(step.Within)}.",
                    Offline(report).Where(line => publisher is not null && line.StartsWith(publisher + ":", StringComparison.OrdinalIgnoreCase)));
            }

            await Task.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<StepResult> WaitAsync(ScenarioStep step, CancellationToken cancellationToken)
    {
        await Task.Delay(step.Within, cancellationToken).ConfigureAwait(false);
        return Ok(step, null, []);
    }

    /// <summary>
    /// The event of the step: of its topic, after the run started, not taken by an earlier step, of this run's trace
    /// (or, from services whose packages don't pass the trace on, one with the expected data) and with that data.
    /// <c>Near</c>: one of this run that has other data (to say what differs).
    /// </summary>
    private static (EventTrace? Found, EventTrace? Near) Find(Run run, ScenarioStep step, TraceReport report, JsonNode? expected)
    {
        var candidates = report.Events
            .Where(e => string.Equals(e.Topic, step.Topic, StringComparison.OrdinalIgnoreCase) && e.At >= run.Since && !run.Seen.Contains(e.MessageId))
            .Where(e => step.From is null || ScenarioSystem.SameName(e.Publisher, step.From))
            .OrderBy(e => e.At)
            .ToList();
        var traced = candidates.Where(e => e.CorrelationId == run.TraceId || e.TraceId == run.TraceId).ToList();
        bool Matches(EventTrace e) => expected is null || ScenarioJson.Differences(expected, ScenarioJson.Parse(e.Payload)).Count == 0;
        var found = traced.FirstOrDefault(Matches) ?? (expected is null ? null : candidates.Where(e => !traced.Contains(e)).FirstOrDefault(Matches));
        return (found, found is null ? traced.FirstOrDefault() : null);
    }

    private async Task<TraceReport> ReportAsync(Run run, CancellationToken cancellationToken)
    {
        var minutes = (int)Math.Ceiling((DateTime.UtcNow - run.Since).TotalMinutes) + 1;
        var services = run.System.Services.Where(s => s.Definition.Messaging is not null).ToList();
        var probes = await Task.WhenAll(services.Select(s =>
        {
            var directory = Path.GetFullPath(Path.Combine(run.System.Root, s.RelativeDirectory));
            return ServiceUrls.ProbeAsync(client ?? ProbeHttp, s.Name, s.RelativeDirectory, ServiceUrls.Http(directory, s.Name), minutes, cancellationToken);
        })).ConfigureAwait(false);
        return EventTraces.Build(run.System.Routes, probes, DateTime.UtcNow);
    }

    /// <summary>A token of the realm's user (password grant with the scenarios' client), once per run.</summary>
    private async Task<string> TokenAsync(Run run, string user, CancellationToken cancellationToken)
    {
        if (run.Tokens.TryGetValue(user, out var known))
        {
            return known;
        }

        var password = run.System.Users.TryGetValue(user, out var p) ? p : throw new ScenarioException($"No hay ningún usuario '{user}' en el realm.");
        var url = IdentityGenerator.Authority(run.System.AppHostName) + "/protocol/openid-connect/token";
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = IdentityGenerator.ScenariosClient(run.System.AppHostName),
            ["username"] = user,
            ["password"] = password,
            ["scope"] = "openid",
        });
        try
        {
            using var response = await http.PostAsync(new Uri(url), form, cancellationToken).ConfigureAwait(false);
            var json = ScenarioJson.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var token = ScenarioFiles.Text(json?["access_token"]) ?? throw new ScenarioException(
                $"Keycloak no dio un token a {user}: {ScenarioFiles.Text(json?["error_description"]) ?? ScenarioFiles.Text(json?["error"]) ?? $"HTTP {(int)response.StatusCode}"}" +
                " (¿el realm tiene el cliente de los escenarios? Regenera el AppHost y arranca de nuevo).");
            run.Tokens[user] = token;
            return token;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ScenarioException($"Keycloak no responde ({url}): arranca el sistema con aspire run.");
        }
    }

    private static IReadOnlyList<string> Capture(Run run, ScenarioStep step, JsonNode? source)
    {
        if (step.Source["capture"] is not JsonObject capture)
        {
            return [];
        }

        var lines = new List<string>();
        foreach (var (name, path) in capture)
        {
            var text = ScenarioFiles.Text(path) ?? "$";
            if (!ScenarioJson.TryRead(source, text, out var value))
            {
                throw new ScenarioException($"No se pudo guardar {name}: no hay nada en {text}.");
            }

            run.Variables.Set(name, value);
            var shown = value?.ToJsonString(Readable) ?? "null";
            lines.Add($"{name} = {(shown.Length > 60 ? shown[..60] + "…" : shown)}");
        }

        return lines;
    }

    /// <summary>The same trace in the request: the services take it (traceparent) and pass it on to their events.</summary>
    private static void Trace(HttpRequestMessage request, string traceId)
    {
        var span = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        request.Headers.TryAddWithoutValidation("traceparent", $"00-{traceId}-{span}-01");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", traceId);
    }

    private static IEnumerable<string> Untraced(Run run, EventTrace found) =>
        found.CorrelationId == run.TraceId || found.TraceId == run.TraceId
            ? []
            : [$"{found.Publisher} no pasa la traza a sus eventos (se reconoció por sus datos): actualiza sus paquetes (stratum upgrade)."];

    private static List<string> Offline(TraceReport report) =>
        [.. report.Services.Where(s => s.State != ProbeState.Ok).Select(s => $"{s.Name}: {s.Message ?? s.State}")];

    private static string Describe(EventDelivery delivery) => delivery.Status switch
    {
        DeliveryStatus.Retrying => $"falla y lo reintenta ({delivery.Attempts} intentos): {delivery.LastError}",
        DeliveryStatus.Waiting => "aún no lo ha recibido",
        DeliveryStatus.Missing => "está arrancado y no le ha llegado",
        DeliveryStatus.Unknown => "no está arrancado",
        _ => delivery.Status,
    };

    private static IReadOnlyList<string> Snippet(JsonNode? json, string text)
    {
        if (json is JsonObject problem && (problem["title"] is not null || problem["detail"] is not null || problem["errors"] is not null))
        {
            var lines = new List<string>();
            if (ScenarioFiles.Text(problem["title"]) is { } title)
            {
                lines.Add(title);
            }

            if (ScenarioFiles.Text(problem["detail"]) is { } detail)
            {
                lines.Add(detail);
            }

            if (problem["errors"] is JsonObject errors)
            {
                lines.AddRange(errors.Select(e => $"{e.Key}: {(e.Value is JsonArray a ? string.Join(" ", a.Select(x => ScenarioFiles.Text(x))) : e.Value?.ToJsonString())}"));
            }

            return lines;
        }

        var shown = text.Trim();
        return shown.Length == 0 ? [] : [shown.Length > 300 ? shown[..300] + "…" : shown];
    }

    private static StepResult Ok(ScenarioStep step, string? message, IEnumerable<string> details, string? messageId = null) =>
        new(step.Number, step.Kind, step.Title, StepStatus.Ok, 0, message, [.. details], messageId);

    private static StepResult Fail(ScenarioStep step, string message, IEnumerable<string>? details = null, string? messageId = null) =>
        new(step.Number, step.Kind, step.Title, StepStatus.Failed, 0, message, [.. details ?? []], messageId);
}
