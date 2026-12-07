using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stratum.Studio.Assistant;

/// <summary>What arrives from Claude while it answers (the Messages API's stream, simplified).</summary>
public abstract record ClaudeEvent
{
    public sealed record Started(int InputTokens, int CacheReadTokens, int CacheWriteTokens) : ClaudeEvent;

    public sealed record TextDelta(int Index, string Text) : ClaudeEvent;

    public sealed record ToolStarted(int Index, string Id, string Name) : ClaudeEvent;

    public sealed record ToolInputDelta(int Index, string PartialJson) : ClaudeEvent;

    public sealed record BlockStopped(int Index) : ClaudeEvent;

    public sealed record Finished(string? StopReason, int OutputTokens) : ClaudeEvent;
}

/// <summary>An error of the API (the key, the limits, the model…), with a message for the person.</summary>
public sealed class ClaudeException(HttpStatusCode? status, string kind, string message) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;

    public string Kind { get; } = kind;
}

/// <summary>
/// Claude's Messages API with streaming (server-sent events) and tools, with HttpClient: no SDK to keep in step.
/// ANTHROPIC_BASE_URL points it elsewhere (a proxy of the company, or the tests' fake).
/// </summary>
public sealed class ClaudeClient(HttpClient http)
{
    public const string ApiVersion = "2023-06-01";

    public static Uri BaseUri =>
        Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL") is { Length: > 0 } custom && Uri.TryCreate(custom.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            ? uri
            : new Uri("https://api.anthropic.com/");

    /// <summary>Sends <paramref name="request"/> (model, system, tools, messages…) with "stream": true and yields what arrives.</summary>
    public async IAsyncEnumerable<ClaudeEvent> StreamAsync(string apiKey, JsonObject request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        request["stream"] = true;
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, "v1/messages"))
        {
            Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Add("x-api-key", apiKey);
        message.Headers.Add("anthropic-version", ApiVersion);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new ClaudeException(null, "network", $"No se puede llegar a la API de Claude ({BaseUri.Host}): {e.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw Failure(response.StatusCode, body);
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;   // "event: …", blank lines between events
                }

                var data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]")
                {
                    continue;
                }

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(data);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (node is not JsonObject item || Parse(item) is not { } parsed)
                {
                    continue;
                }

                yield return parsed;
            }
        }
    }

    private static ClaudeEvent? Parse(JsonObject item)
    {
        var index = item["index"] is JsonValue i && i.TryGetValue<int>(out var number) ? number : 0;
        switch ((string?)item["type"])
        {
            case "message_start":
                var usage = item["message"]?["usage"];
                return new ClaudeEvent.Started(Int(usage?["input_tokens"]), Int(usage?["cache_read_input_tokens"]), Int(usage?["cache_creation_input_tokens"]));
            case "content_block_start" when item["content_block"] is JsonObject block:
                return (string?)block["type"] switch
                {
                    "tool_use" => new ClaudeEvent.ToolStarted(index, (string?)block["id"] ?? string.Empty, (string?)block["name"] ?? string.Empty),
                    "text" when (string?)block["text"] is { Length: > 0 } text => new ClaudeEvent.TextDelta(index, text),
                    _ => null,
                };
            case "content_block_delta" when item["delta"] is JsonObject delta:
                return (string?)delta["type"] switch
                {
                    "text_delta" => new ClaudeEvent.TextDelta(index, (string?)delta["text"] ?? string.Empty),
                    "input_json_delta" => new ClaudeEvent.ToolInputDelta(index, (string?)delta["partial_json"] ?? string.Empty),
                    _ => null,
                };
            case "content_block_stop":
                return new ClaudeEvent.BlockStopped(index);
            case "message_delta":
                return new ClaudeEvent.Finished((string?)item["delta"]?["stop_reason"], Int(item["usage"]?["output_tokens"]));
            case "error":
                var error = item["error"];
                throw new ClaudeException(null, (string?)error?["type"] ?? "error", Friendly(null, (string?)error?["type"], (string?)error?["message"]));
            default:
                return null;   // ping, message_stop, and whatever comes in the future
        }
    }

    private static ClaudeException Failure(HttpStatusCode status, string body)
    {
        string? kind = null;
        string? detail = null;
        try
        {
            var error = JsonNode.Parse(body)?["error"];
            kind = (string?)error?["type"];
            detail = (string?)error?["message"];
        }
        catch (JsonException)
        {
            detail = body.Length > 300 ? body[..300] : body;
        }

        return new ClaudeException(status, kind ?? ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), Friendly(status, kind, detail));
    }

    private static string Friendly(HttpStatusCode? status, string? kind, string? detail) => (status, kind) switch
    {
        (HttpStatusCode.Unauthorized, _) or (_, "authentication_error") => "La clave de API de Claude no es válida (Ajustes del asistente).",
        (HttpStatusCode.Forbidden, _) or (_, "permission_error") => $"La clave no tiene permiso para esto: {detail}",
        ((HttpStatusCode)429, _) or (_, "rate_limit_error") => "Claude ha llegado al límite de peticiones de tu cuenta: espera un momento y vuelve a intentarlo.",
        ((HttpStatusCode)529, _) or (_, "overloaded_error") => "Claude está saturado ahora mismo: vuelve a intentarlo en unos segundos.",
        (_, "not_found_error") => $"No existe ese modelo o recurso: {detail}",
        _ => $"Error de la API de Claude{(status is null ? string.Empty : $" ({(int)status})")}: {detail}",
    };

    private static int Int(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
}
