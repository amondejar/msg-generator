using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Stratum.Studio.Localization;

namespace Stratum.Studio.Assistant;

/// <summary>
/// The assistant's side panel (App.razor, stratumAssistant) talks to these: its settings, a turn of the conversation
/// (streamed as JSON lines while Claude answers and the tools run) and the plans applied with "Apply".
/// </summary>
public static class AssistantApi
{
    public const string BasePath = "/_studio/assistant";

    public sealed record SettingsRequest(string? ApiKey, string? Model);

    public sealed record ChatRequest(
        string Conversation, string Message, string? Page, string? Service, string? ServiceName, string? File, string? FileText, bool FileDirty);

    public sealed record ApplyRequest(string Conversation, string Plan);

    public sealed record ForgetRequest(string Conversation);

    public static void MapAssistant(this IEndpointRouteBuilder app)
    {
        // Only the Studio's own pages (another site open in the browser can't spend the person's key).
        var api = app.MapGroup(BasePath).AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            if (request.Headers.Origin is { Count: > 0 } origin && !string.Equals(origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return await next(context).ConfigureAwait(false);
        });

        api.MapGet("/status", (AssistantSettings settings, AssistantChat chat) =>
        {
            var key = settings.ApiKey();
            return Results.Ok(new
            {
                configured = key is not null,
                keySource = key?.Source,
                model = settings.Model,
                models = AssistantSettings.Models.Select(m => new { id = m.Id, name = m.Name }),
                tools = chat.Tools.Count,
                language = I18n.Current,
            });
        });

        api.MapPost("/settings", (SettingsRequest request, AssistantSettings settings) =>
        {
            settings.Save(request.ApiKey, request.Model);
            return Results.NoContent();
        });

        api.MapPost("/chat", async (ChatRequest request, AssistantChat chat, HttpContext http) =>
        {
            if (string.IsNullOrWhiteSpace(request.Conversation) || string.IsNullOrWhiteSpace(request.Message))
            {
                return Results.BadRequest();
            }

            http.Response.ContentType = "application/x-ndjson; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";
            var gate = new SemaphoreSlim(1, 1);
            async Task Emit(JsonObject item)
            {
                await gate.WaitAsync(http.RequestAborted).ConfigureAwait(false);
                try
                {
                    await http.Response.WriteAsync(item.ToJsonString() + "\n", Encoding.UTF8, http.RequestAborted).ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }

            try
            {
                var context = new AssistantContext(request.Page, request.Service, request.ServiceName, request.File, request.FileText, request.FileDirty);
                await chat.RunAsync(request.Conversation, request.Message, context, Emit, http.RequestAborted).ConfigureAwait(false);
                await Emit(new JsonObject { ["type"] = "done" }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                // The person pressed "Stop" (or closed the page).
            }

            return Results.Empty;
        });

        api.MapPost("/apply", (ApplyRequest request, AssistantChat chat) =>
        {
            try
            {
                return Results.Ok(new { ok = true, text = chat.Apply(request.Conversation, request.Plan) });
            }
            catch (Core.StratumException e)
            {
                return Results.Ok(new { ok = false, text = e.Message });
            }
        });

        api.MapPost("/forget", (ForgetRequest request, AssistantChat chat) =>
        {
            chat.Forget(request.Conversation);
            return Results.NoContent();
        });
    }
}
