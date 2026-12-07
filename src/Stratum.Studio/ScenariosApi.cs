using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Stratum.Core;
using Stratum.Core.Scenarios;
using Stratum.Studio.Localization;
using Stratum.Studio.State;

namespace Stratum.Studio;

/// <summary>
/// The system's scenarios in the Studio (Editor/scenarios.js on the "Escenarios" page): the list with their problems,
/// reading, saving, creating and deleting them, the JSON schema for the editor (built from the system: its services,
/// topics, routes and users), running them with live progress (NDJSON, one line per step) and a scenario from a chain
/// of events of the traces. The last result of each one is kept while the Studio runs.
/// </summary>
internal static class ScenariosApi
{
    public const string BasePath = "/_studio/scenarios";

    public sealed record SaveRequest(string Id, string Text);

    public sealed record CreateRequest(string Name, string? Description);

    public sealed record IdRequest(string Id);

    public sealed record RunRequest(IReadOnlyList<string>? Ids);

    public sealed record FromTraceRequest(string Name, string MessageId, int? Minutes);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The last result of each scenario, and whether a run is going on (one at a time).</summary>
    private static readonly Dictionary<string, ScenarioResult> Last = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim Running = new(1, 1);
    private static readonly object Gate = new();

    public static void Map(WebApplication app, StudioOptions options)
    {
        app.MapGet("/_studio/scenarios.js", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Text(Script.Value, "text/javascript; charset=utf-8");
        });

        // Only the Studio's own pages: another site open in the browser can't run or write scenarios.
        var api = app.MapGroup(BasePath).AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            if (request.Headers.Origin is { Count: > 0 } origin && !string.Equals(origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (Exception e) when (e is StratumException or ScenarioException or IOException or UnauthorizedAccessException or ArgumentException or JsonException)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        api.MapGet("/list", () => Results.Json(List(options.Workspace), Json));

        api.MapGet("/read", (string id) => Results.Json(new { id, text = ScenarioFiles.Read(options.Workspace, id) }, Json));

        api.MapPost("/save", (SaveRequest request) =>
        {
            ScenarioFiles.Save(options.Workspace, request.Id, request.Text ?? throw new StratumException(I18n.L("Falta el texto.", "The text is missing.")));
            var (_, problems) = ScenarioFiles.Parse(request.Id, request.Text, ScenarioSystem.Of(options.Workspace));
            return Results.Json(new { id = request.Id, problems }, Json);
        });

        api.MapPost("/check", (SaveRequest request) =>
        {
            var (_, problems) = ScenarioFiles.Parse(request.Id, request.Text ?? string.Empty, ScenarioSystem.Of(options.Workspace));
            return Results.Json(new { id = request.Id, problems }, Json);
        });

        api.MapPost("/create", (CreateRequest request) =>
        {
            var id = ScenarioFiles.Create(options.Workspace, request.Name, string.IsNullOrWhiteSpace(request.Description) ? null : request.Description);
            return Results.Json(new { id, text = ScenarioFiles.Read(options.Workspace, id) }, Json);
        });

        api.MapPost("/delete", (IdRequest request) =>
        {
            ScenarioFiles.Delete(options.Workspace, request.Id);
            lock (Gate)
            {
                Last.Remove(request.Id);
            }

            return Results.Json(new { id = request.Id }, Json);
        });

        api.MapGet("/schema", () => Results.Text(ScenarioSchema.Build(ScenarioSystem.Of(options.Workspace)).ToJsonString(), "application/json; charset=utf-8"));

        api.MapGet("/results", () =>
        {
            lock (Gate)
            {
                return Results.Json(Last.Values.ToList(), Json);
            }
        });

        // One NDJSON line per event: {"type":"start",id,name} · {"type":"step",id,step} · {"type":"done",result} · {"type":"end",ok,failed}.
        api.MapPost("/run", async (RunRequest request, HttpContext context) =>
        {
            if (!await Running.WaitAsync(0, context.RequestAborted).ConfigureAwait(false))
            {
                return Results.Json(new { error = I18n.L("Ya se están ejecutando escenarios: espera a que terminen.", "Scenarios are already running: wait until they finish.") }, Json, statusCode: StatusCodes.Status409Conflict);
            }

            try
            {
                var all = ScenarioFiles.List(options.Workspace);
                var ids = request.Ids is { Count: > 0 } chosen ? chosen.Where(id => all.Any(s => s.Id == id)).Distinct().ToList() : [.. all.Select(s => s.Id)];
                var response = context.Response;
                response.ContentType = "application/x-ndjson; charset=utf-8";
                response.Headers.CacheControl = "no-cache";
                response.Headers["X-Accel-Buffering"] = "no";
                var write = new SemaphoreSlim(1, 1);
                async Task Line(object value)
                {
                    await write.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        await response.WriteAsync(JsonSerializer.Serialize(value, Json) + "\n", context.RequestAborted).ConfigureAwait(false);
                        await response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                    }
                    finally
                    {
                        write.Release();
                    }
                }

                var runner = new ScenarioRunner(options.Workspace);
                var failed = 0;
                foreach (var id in ids)
                {
                    var name = all.First(s => s.Id == id).Name;
                    await Line(new { type = "start", id, name }).ConfigureAwait(false);
                    var pending = new List<Task>();
                    var result = await runner.RunAsync(id, step => pending.Add(Line(new { type = "step", id, step })), context.RequestAborted).ConfigureAwait(false);
                    await Task.WhenAll(pending).ConfigureAwait(false);
                    lock (Gate)
                    {
                        Last[id] = result;
                    }

                    failed += result.Ok ? 0 : 1;
                    await Line(new { type = "done", id, result }).ConfigureAwait(false);
                }

                await Line(new { type = "end", ok = failed == 0, total = ids.Count, failed }).ConfigureAwait(false);
                return Results.Empty;
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
            finally
            {
                Running.Release();
            }
        });

        // «Guardar como escenario» in the traces: the chain of that event (the same request: its trace or correlation id).
        api.MapPost("/from-trace", async (FromTraceRequest request, CancellationToken cancellationToken) =>
        {
            var report = await TracesApi.ReportAsync(options.Workspace, Math.Clamp(request.Minutes ?? 60, 1, 60 * 24 * 7), cancellationToken).ConfigureAwait(false);
            var picked = report.Events.FirstOrDefault(e => string.Equals(e.MessageId.ToString(), request.MessageId, StringComparison.OrdinalIgnoreCase))
                ?? throw new StratumException(I18n.L("Ese evento ya no está en las trazas: recárgalas.", "That event is no longer in the traces: reload them."));
            var key = picked.TraceId ?? picked.CorrelationId;
            var chain = key is null ? [picked]
                : report.Events.Where(e => string.Equals(e.TraceId ?? e.CorrelationId, key, StringComparison.OrdinalIgnoreCase)).ToList();
            var id = ScenarioFiles.Create(options.Workspace, request.Name,
                $"Repite la cadena de {chain.Count} evento(s) que empezó con {picked.Topic}.",
                ScenarioSchema.FromTrace(chain));
            return Results.Json(new { id, events = chain.Count }, Json);
        });
    }

    private static object List(string workspace)
    {
        var system = ScenarioSystem.Of(workspace);
        var scenarios = ScenarioFiles.List(workspace, system);
        lock (Gate)
        {
            return new
            {
                folder = ScenarioFiles.Folder,
                extension = ScenarioFiles.Extension,
                running = Running.CurrentCount == 0,
                users = system.Users.Keys,
                identity = system.Identity,
                scenariosClient = system.ScenariosClient,
                scenarios = scenarios.Select(s => new
                {
                    s.Id,
                    s.File,
                    s.Name,
                    s.Description,
                    s.Steps,
                    s.Problems,
                    last = Last.TryGetValue(s.Id, out var r) ? new { r.Ok, r.StartedAt, r.DurationMs, r.TraceId } : null,
                }),
            };
        }
    }

    private static readonly Lazy<string> Script = new(() =>
    {
        using var stream = typeof(ScenariosApi).Assembly.GetManifestResourceStream("Stratum.Studio.Editor.scenarios.js");
        using var reader = new StreamReader(stream ?? throw new InvalidOperationException("scenarios.js is missing from the Studio."));
        return reader.ReadToEnd();
    });
}
