using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Copilot;
using Microsoft.Extensions.Logging;
using Stratum.Studio.Localization;
using Stratum.Studio.State;

namespace Stratum.Studio.Assistant;

/// <summary>Where the person is when they write: the Studio's page, the open service and the editor's file.</summary>
public sealed record AssistantContext(string? Page, string? Service, string? ServiceName, string? File, string? FileText, bool FileDirty);

/// <summary>A plan the model asked for, waiting for the person to apply it.</summary>
public sealed record AssistantPlan(string Tool, string Title, JsonObject Arguments, bool Destructive)
{
    /// <summary>A file to save (propose_file) instead of a tool to call.</summary>
    public FileProposal? File { get; init; }

    public bool Applied { get; set; }
}

/// <summary>A conversation: its messages (in the Messages API's shape), its plans and what the model must know next.</summary>
public sealed class AssistantConversation(string id)
{
    public string Id { get; } = id;

    public JsonArray Messages { get; } = [];

    public ConcurrentDictionary<string, AssistantPlan> Plans { get; } = new(StringComparer.Ordinal);

    /// <summary>What happened outside the chat (plans applied) for the next message.</summary>
    public List<string> Notes { get; } = [];

    public SemaphoreSlim Turn { get; } = new(1, 1);

    public string? LastFileSent { get; set; }

    public DateTimeOffset Used { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>With Copilot: its session (it keeps the conversation) and the model it was made with.</summary>
    public CopilotSession? Copilot { get; set; }

    public string? CopilotModel { get; set; }

    /// <summary>With Copilot: where the tools of the turn in progress send what they do.</summary>
    public Func<JsonObject, Task>? CopilotEmit { get; set; }
}

/// <summary>
/// The Studio's assistant: Claude (or GitHub Copilot) with Stratum's tools (the MCP's, run here) and the Studio's
/// (code, errors). Everything that changes the system becomes a plan the person applies with a button: the model never
/// applies.
/// </summary>
public sealed partial class AssistantChat(
    ClaudeClient claude,
    CopilotAssistant copilot,
    AssistantSettings settings,
    StudioTools studioTools,
    StudioOptions options,
    IEnumerable<IStratumTools> stratumTools,
    ILogger<AssistantChat> logger)
{
    private const int MaxTurns = 16;
    private const int MaxToolResult = 60_000;
    private const int MaxFileLines = 600;
    private static readonly TimeSpan CopilotTurnLimit = TimeSpan.FromMinutes(20);

    private readonly IStratumTools? stratum = stratumTools.FirstOrDefault();
    private readonly ConcurrentDictionary<string, AssistantConversation> conversations = new(StringComparer.Ordinal);

    /// <summary>All the tools the model sees (Stratum's without "apply": in the Studio the person applies).</summary>
    public IReadOnlyList<AssistantTool> Tools =>
        [.. (stratum?.Tools ?? []).Select(WithoutApply), .. StudioTools.Definitions];

    public AssistantConversation Conversation(string id)
    {
        if (conversations.Count > 50)
        {
            foreach (var old in conversations.Values.OrderBy(c => c.Used).Take(conversations.Count - 40).ToList())
            {
                if (conversations.TryRemove(old.Id, out _))
                {
                    EndCopilot(old);
                }
            }
        }

        var conversation = conversations.GetOrAdd(id, key => new AssistantConversation(key));
        conversation.Used = DateTimeOffset.UtcNow;
        return conversation;
    }

    public void Forget(string id)
    {
        if (conversations.TryRemove(id, out var conversation))
        {
            EndCopilot(conversation);
        }
    }

    /// <summary>
    /// One turn: the person's message, then Claude (and the tools it asks for, as many rounds as it needs) until it
    /// answers. What happens is sent to <paramref name="emit"/> as it happens (text, tools, plans, usage, errors).
    /// </summary>
    public async Task RunAsync(string conversationId, string text, AssistantContext context, Func<JsonObject, Task> emit, CancellationToken cancellationToken)
    {
        var conversation = Conversation(conversationId);
        if (settings.Provider == AssistantSettings.Copilot)
        {
            await RunCopilotAsync(conversation, text, context, emit, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (settings.ApiKey() is not { } key)
        {
            await emit(new JsonObject { ["type"] = "error", ["message"] = L("Falta la clave de API de Claude: ponla en Ajustes del asistente (o en la variable ANTHROPIC_API_KEY).", "The Claude API key is missing: set it in the assistant's Settings (or in the ANTHROPIC_API_KEY variable)."), ["settings"] = true }).ConfigureAwait(false);
            return;
        }

        await conversation.Turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var usage = (Input: 0, Output: 0, CacheRead: 0);
        try
        {
            conversation.Messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = UserText(conversation, text, context) }),
            });
            lock (conversation.Notes)
            {
                conversation.Notes.Clear();
            }

            var tools = Tools;
            for (var turn = 0; turn < MaxTurns; turn++)
            {
                var request = new JsonObject
                {
                    ["model"] = settings.Model,
                    ["max_tokens"] = 8192,
                    ["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = SystemPrompt(), ["cache_control"] = new JsonObject { ["type"] = "ephemeral" } }),
                    ["tools"] = ToolsJson(tools),
                    ["messages"] = conversation.Messages.DeepClone(),
                };

                var blocks = new SortedDictionary<int, Block>();
                string? stop = null;
                await foreach (var item in claude.StreamAsync(key.Key, request, cancellationToken).ConfigureAwait(false))
                {
                    switch (item)
                    {
                        case ClaudeEvent.Started started:
                            usage = (usage.Input + started.InputTokens + started.CacheWriteTokens, usage.Output, usage.CacheRead + started.CacheReadTokens);
                            break;
                        case ClaudeEvent.TextDelta delta:
                            Get(blocks, delta.Index).Text.Append(delta.Text);
                            await emit(new JsonObject { ["type"] = "text", ["text"] = delta.Text }).ConfigureAwait(false);
                            break;
                        case ClaudeEvent.ToolStarted started:
                            var block = Get(blocks, started.Index);
                            (block.ToolId, block.ToolName) = (started.Id, started.Name);
                            await emit(new JsonObject { ["type"] = "tool", ["id"] = started.Id, ["name"] = started.Name, ["title"] = Title(tools, started.Name), ["status"] = "preparing" }).ConfigureAwait(false);
                            break;
                        case ClaudeEvent.ToolInputDelta delta:
                            Get(blocks, delta.Index).Input.Append(delta.PartialJson);
                            break;
                        case ClaudeEvent.Finished finished:
                            stop = finished.StopReason ?? stop;
                            usage = (usage.Input, usage.Output + finished.OutputTokens, usage.CacheRead);
                            break;
                    }
                }

                var content = new JsonArray();
                var calls = new List<(string Id, string Name, JsonObject Input)>();
                foreach (var block in blocks.Values)
                {
                    if (block.ToolId is { } id)
                    {
                        var input = ParseInput(block.Input.ToString());
                        content.Add(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = block.ToolName, ["input"] = input.DeepClone() });
                        calls.Add((id, block.ToolName!, input));
                    }
                    else if (block.Text.Length > 0)
                    {
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = block.Text.ToString() });
                    }
                }

                if (content.Count == 0)
                {
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = "…" });
                }

                conversation.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });
                if (stop != "tool_use" || calls.Count == 0)
                {
                    if (stop == "max_tokens")
                    {
                        await emit(new JsonObject { ["type"] = "notice", ["message"] = L("La respuesta llegó al máximo de longitud: pide que siga.", "The answer reached the maximum length: ask it to go on.") }).ConfigureAwait(false);
                    }

                    break;
                }

                var results = new JsonArray();
                foreach (var (id, name, input) in calls)
                {
                    results.Add(await ExecuteAsync(conversation, tools, id, name, input, emit, cancellationToken).ConfigureAwait(false));
                }

                conversation.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = results });
                await emit(new JsonObject { ["type"] = "step" }).ConfigureAwait(false);   // a new block of text follows
            }
        }
        catch (OperationCanceledException)
        {
            Close(conversation, L("(Respuesta interrumpida.)", "(Answer stopped.)"));
            throw;
        }
        catch (ClaudeException e)
        {
            Close(conversation, $"({e.Message})");
            await emit(new JsonObject { ["type"] = "error", ["message"] = e.Message, ["settings"] = e.Kind == "authentication_error" || e.Status == System.Net.HttpStatusCode.Unauthorized }).ConfigureAwait(false);
        }
        finally
        {
            conversation.Turn.Release();
        }

        await emit(new JsonObject { ["type"] = "usage", ["input"] = usage.Input, ["output"] = usage.Output, ["cacheRead"] = usage.CacheRead, ["model"] = settings.Model }).ConfigureAwait(false);
    }

    /// <summary>
    /// One turn with Copilot: its session (made the first time, and again when the model changes) runs the tool loop
    /// itself and calls Stratum's tools here; what happens reaches <paramref name="emit"/> in order.
    /// </summary>
    private async Task RunCopilotAsync(AssistantConversation conversation, string text, AssistantContext context, Func<JsonObject, Task> emit, CancellationToken cancellationToken)
    {
        await conversation.Turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var model = settings.CopilotModel;
        var usage = (Input: 0L, Output: 0L, CacheRead: 0L);
        string? usedModel = null;
        var events = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true });
        try
        {
            var prompt = UserText(conversation, text, context);
            lock (conversation.Notes)
            {
                conversation.Notes.Clear();
            }

            if (conversation.Copilot is null || conversation.CopilotModel != model)
            {
                EndCopilot(conversation);
                var tools = Tools;
                var functions = tools.Select(tool => (Microsoft.Extensions.AI.AIFunction)new StratumFunction(tool, async (id, name, input, token) =>
                {
                    var answer = await ExecuteAsync(conversation, tools, id, name, input, item => conversation.CopilotEmit?.Invoke(item) ?? Task.CompletedTask, token).ConfigureAwait(false);
                    var content = (string?)answer["content"] ?? string.Empty;
                    return answer["is_error"] is not null ? "Error: " + content : content;
                })).ToList();
                conversation.Copilot = await copilot.SessionAsync(model, SystemPrompt(), functions, cancellationToken).ConfigureAwait(false);
                conversation.CopilotModel = model;
            }

            var session = conversation.Copilot;
            conversation.CopilotEmit = item =>
            {
                events.Writer.TryWrite(item);
                return Task.CompletedTask;
            };
            var after = false;   // text after a tool starts a new block in the panel
            using var subscription = session.On<SessionEvent>(e =>
            {
                switch (e)
                {
                    case AssistantMessageDeltaEvent delta when delta.Data.DeltaContent.Length > 0:
                        if (after)
                        {
                            events.Writer.TryWrite(new JsonObject { ["type"] = "step" });
                            after = false;
                        }

                        events.Writer.TryWrite(new JsonObject { ["type"] = "text", ["text"] = delta.Data.DeltaContent });
                        break;
                    case ToolExecutionCompleteEvent:
                        after = true;
                        break;
                    case AssistantUsageEvent used:
                        usage = (usage.Input + (used.Data.InputTokens ?? 0), usage.Output + (used.Data.OutputTokens ?? 0), usage.CacheRead + (used.Data.CacheReadTokens ?? 0));
                        usedModel = used.Data.Model;
                        break;
                    case SessionErrorEvent error:
                        events.Writer.TryWrite(new JsonObject { ["type"] = "error", ["message"] = CopilotAssistant.Friendly(new InvalidOperationException(error.Data.Message)) });
                        events.Writer.TryComplete();
                        break;
                    case SessionIdleEvent:
                        events.Writer.TryComplete();
                        break;
                }
            });
            await using var stop = cancellationToken.Register(() => _ = AbortQuietly(session)).ConfigureAwait(false);
            await session.SendAsync(new MessageOptions { Prompt = prompt }, cancellationToken).ConfigureAwait(false);

            // A turn that never ends (the CLI died without saying so) gives up after a while.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CopilotTurnLimit);
            await foreach (var item in events.Reader.ReadAllAsync(limit.Token).ConfigureAwait(false))
            {
                await emit(item).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            EndCopilot(conversation);
            await copilot.ResetAsync().ConfigureAwait(false);
            await emit(new JsonObject { ["type"] = "error", ["message"] = L("Copilot no terminó la respuesta: inténtalo otra vez.", "Copilot didn't finish the answer: try again.") }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (CopilotAssistant.IsCopilotFailure(e))
        {
            LogCopilotFailed(logger, e);
            EndCopilot(conversation);
            if (e is not CopilotUnavailableException)
            {
                await copilot.ResetAsync().ConfigureAwait(false);
            }

            await emit(new JsonObject { ["type"] = "error", ["message"] = CopilotAssistant.Friendly(e), ["settings"] = e is CopilotUnavailableException }).ConfigureAwait(false);
        }
        finally
        {
            conversation.CopilotEmit = null;
            conversation.Turn.Release();
        }

        if (usage.Input + usage.Output > 0)
        {
            await emit(new JsonObject { ["type"] = "usage", ["input"] = usage.Input, ["output"] = usage.Output, ["cacheRead"] = usage.CacheRead, ["model"] = usedModel ?? model, ["provider"] = AssistantSettings.Copilot }).ConfigureAwait(false);
        }
    }

    private static async Task AbortQuietly(CopilotSession session)
    {
        try
        {
            await session.AbortAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (CopilotAssistant.IsCopilotFailure(e))
        {
            // It ended (or the CLI is gone): nothing to stop.
        }
    }

    /// <summary>Closes a conversation's Copilot session (the CLI frees it).</summary>
    private static void EndCopilot(AssistantConversation conversation)
    {
        if (conversation.Copilot is not { } session)
        {
            return;
        }

        (conversation.Copilot, conversation.CopilotModel) = (null, null);
        _ = Task.Run(async () =>
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (CopilotAssistant.IsCopilotFailure(e))
            {
                // The CLI went away first.
            }
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Copilot turn failed")]
    private static partial void LogCopilotFailed(ILogger logger, Exception exception);

    /// <summary>Applies a plan the model proposed (the person pressed "Apply"): the tool again, with "apply": true.</summary>
    public string Apply(string conversationId, string planId)
    {
        var conversation = Conversation(conversationId);
        if (!conversation.Plans.TryGetValue(planId, out var plan))
        {
            throw new Core.StratumException(L("Ese plan ya no existe (¿una conversación nueva?).", "That plan no longer exists (a new conversation?)."));
        }

        if (plan.Applied)
        {
            throw new Core.StratumException(L("Ese plan ya está aplicado.", "That plan is already applied."));
        }

        string result;
        if (plan.File is { } proposal)
        {
            // The file as the person saw it: if it changed meanwhile, it isn't written.
            Core.Generation.CodeWriter.Save(proposal.Service, new Core.Generation.WrittenCode([proposal.File], false));
            result = L($"✔ Guardado: {proposal.Shown}", $"✔ Saved: {proposal.Shown}");
        }
        else if (stratum is null)
        {
            throw new Core.StratumException("Stratum tools are not available.");
        }
        else
        {
            var arguments = (JsonObject)plan.Arguments.DeepClone();
            arguments["apply"] = true;
            result = stratum.Call(plan.Tool, arguments);
        }

        plan.Applied = true;
        lock (conversation.Notes)
        {
            conversation.Notes.Add($"[{L("El usuario ha aplicado el plan de", "The user applied the plan of")} {plan.Title} ({plan.Tool}). {L("Resultado", "Result")}:\n{Truncate(result, 4000)}]");
        }

        return result;
    }

    private async Task<JsonObject> ExecuteAsync(
        AssistantConversation conversation, IReadOnlyList<AssistantTool> tools, string id, string name, JsonObject input,
        Func<JsonObject, Task> emit, CancellationToken cancellationToken)
    {
        var title = Title(tools, name);
        await emit(new JsonObject { ["type"] = "tool", ["id"] = id, ["name"] = name, ["title"] = title, ["status"] = "running", ["input"] = Summary(input) }).ConfigureAwait(false);
        string result;
        var failed = false;
        try
        {
            if (name == StudioTools.ProposeFile)
            {
                var (proposal, errors) = await studioTools.ProposeAsync(input, cancellationToken).ConfigureAwait(false);
                if (proposal is null)
                {
                    result = L("No compila: el usuario no lo ha visto. Corrige estos errores y vuelve a llamar a propose_file con el archivo completo:", "It doesn't compile: the user hasn't seen it. Fix these errors and call propose_file again with the whole file:") + "\n" + errors;
                    failed = true;
                }
                else
                {
                    var planId = Guid.NewGuid().ToString("N");
                    conversation.Plans[planId] = new AssistantPlan(name, proposal.Shown, [], false) { File = proposal };
                    var text = string.Join("\n\n", new[] { proposal.Why, proposal.Note, proposal.Changes() }.Where(t => t.Length > 0));
                    await emit(new JsonObject
                    {
                        ["type"] = "plan", ["id"] = planId, ["tool"] = name, ["title"] = proposal.Shown + (proposal.File.Previous is null ? L(" (nuevo)", " (new)") : string.Empty), ["text"] = text, ["destructive"] = false,
                    }).ConfigureAwait(false);
                    result = L(
                        "(Compila. El Studio enseña el archivo al usuario con un botón «Guardar»: NO está guardado. No repitas la llamada ni copies el código en tu respuesta; di en una frase qué hace y espera.)",
                        "(It compiles. The Studio shows the file to the user with a \"Save\" button: it is NOT saved. Don't call it again nor copy the code in your answer; say in a sentence what it does and wait.)");
                    if (proposal.Note.Length > 0)
                    {
                        result = proposal.Note + "\n" + result.Replace("Compila. ", string.Empty, StringComparison.Ordinal).Replace("It compiles. ", string.Empty, StringComparison.Ordinal);
                    }
                }
            }
            else if (studioTools.Handles(name))
            {
                result = await studioTools.CallAsync(name, input, cancellationToken).ConfigureAwait(false);
            }
            else if (stratum is not null && stratum.Tools.FirstOrDefault(t => t.Name == name) is { } tool)
            {
                var arguments = (JsonObject)input.DeepClone();
                if (tool.ReadOnly)
                {
                    arguments.Remove("apply");
                    result = await Task.Run(() => stratum.Call(name, arguments), cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Only the plan: the Studio shows it with an "Apply" button.
                    arguments["apply"] = false;
                    // Without the CLI's "(Plan: … repeat with "apply": true)": here the person applies, with the button.
                    var plan = PlanNote().Replace(await Task.Run(() => stratum.Call(name, arguments), cancellationToken).ConfigureAwait(false), string.Empty).TrimEnd();
                    arguments.Remove("apply");
                    if (name == "spec_change_design" && plan.Contains("paso(s) fallan", StringComparison.Ordinal))
                    {
                        // A design proposal with ✕ steps isn't a plan to offer: the model fixes it and checks it again.
                        result = plan + "\n\n" + L("(Corrige los pasos ✕ y vuelve a llamar a spec_change_design: el usuario solo ve la propuesta cuando todos salen ✓.)",
                                                    "(Fix the ✕ steps and call spec_change_design again: the user only sees the proposal once they're all ✓.)");
                    }
                    else
                    {
                        var planId = Guid.NewGuid().ToString("N");
                        conversation.Plans[planId] = new AssistantPlan(name, tool.Title, arguments, tool.Destructive);
                        await emit(new JsonObject
                        {
                            ["type"] = "plan", ["id"] = planId, ["tool"] = name, ["title"] = tool.Title, ["text"] = Truncate(plan, 20_000), ["destructive"] = tool.Destructive,
                        }).ConfigureAwait(false);
                        result = plan + "\n\n" + L(
                            "(El Studio muestra este plan al usuario con un botón «Aplicar»: NO está aplicado. No repitas la llamada; resume el plan y espera. Si lo aplica, lo verás en su siguiente mensaje.)",
                            "(The Studio shows this plan to the user with an \"Apply\" button: it is NOT applied. Don't call it again; summarize the plan and wait. If they apply it, you'll see it in their next message.)");
                    }
                }
            }
            else
            {
                throw new Core.StratumException($"Herramienta desconocida '{name}'.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (e is Core.StratumException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or ArgumentException or FormatException or KeyNotFoundException)
        {
            result = e.Message;
            failed = true;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Assistant tool {Tool} failed", name);
            result = e.Message;
            failed = true;
        }

        await emit(new JsonObject { ["type"] = "tool", ["id"] = id, ["name"] = name, ["title"] = title, ["status"] = failed ? "error" : "done", ["summary"] = FirstLine(result) }).ConfigureAwait(false);
        var answer = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = Truncate(result, MaxToolResult) };
        if (failed)
        {
            answer["is_error"] = true;
        }

        return answer;
    }

    /// <summary>The person's text, after what happened meanwhile and where they are.</summary>
    private string UserText(AssistantConversation conversation, string text, AssistantContext context)
    {
        var message = new StringBuilder();
        lock (conversation.Notes)
        {
            foreach (var note in conversation.Notes)
            {
                message.Append(note).Append("\n\n");
            }
        }

        var where = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context.Page))
        {
            where.Append(L("Página del Studio", "Studio page")).Append(": ").Append(context.Page).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(context.Service))
        {
            where.Append(L("Servicio abierto", "Open service")).Append(": ").Append(context.ServiceName ?? context.Service)
                .Append(" (").Append(L("carpeta", "folder")).Append(' ').Append(context.Service).Append(")\n");
        }

        if (!string.IsNullOrWhiteSpace(context.File))
        {
            var shown = Path.IsPathRooted(context.File) ? Path.GetRelativePath(options.Workspace, context.File).Replace('\\', '/') : context.File;
            where.Append(L("Archivo abierto en el editor", "File open in the editor")).Append(": ").Append(shown)
                .Append(context.FileDirty ? L(" (con cambios sin guardar)", " (with unsaved changes)") : string.Empty).Append('\n');
            if (context.FileText is { } fileText)
            {
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context.File + "\n" + fileText)));
                var lines = fileText.Split('\n');
                if (hash == conversation.LastFileSent)
                {
                    where.Append(L("(Su contenido no ha cambiado desde que te lo envié.)", "(Its content hasn't changed since I sent it.)")).Append('\n');
                }
                else if (lines.Length > MaxFileLines)
                {
                    where.Append(L($"(Tiene {lines.Length} líneas: léelo con read_file si lo necesitas.)", $"(It has {lines.Length} lines: read it with read_file if needed.)")).Append('\n');
                }
                else
                {
                    conversation.LastFileSent = hash;
                    where.Append("```\n");
                    for (var i = 0; i < lines.Length; i++)
                    {
                        where.Append(i + 1).Append(": ").Append(lines[i].TrimEnd('\r')).Append('\n');
                    }

                    where.Append("```\n");
                }
            }
        }

        if (where.Length > 0)
        {
            message.Append(L("<contexto>\n", "<context>\n")).Append(where).Append(L("</contexto>\n\n", "</context>\n\n"));
        }

        return message.Append(text).ToString();
    }

    private string SystemPrompt()
    {
        var system = Path.GetFileName(Path.GetFullPath(options.Workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var prompt = I18n.IsEnglish
            ? $"""
              You are Stratum's assistant inside the Studio, the web app where the person designs and maintains a system of .NET microservices with Stratum (system "{system}", folder {options.Workspace}). Answer in the language they write in, briefly and to the point, with Markdown.

              How you work:
              - The system's architecture rules (architecture_rules) are the user's decisions: read them before proposing a design or writing code, don't break them and don't change them. When you finish, check with system_check, and don't say it's ready if it isn't.
              - Look before answering, with the tools: list_services, get_service, event_map, get_specification, read_file, list_files, search_code, code_problems. Don't make up names of services, entities or files.
              - The tools that change something (services, entities, relations, events, features…) return a plan that the Studio shows with an "Apply" button: you never apply anything. Explain the plan in a sentence or two and wait; when the user applies it you'll see it in their next message.
              - You write the user's code (tests, handlers, rules) with propose_file: the whole file, one at a time. It isn't saved: Stratum checks that it compiles and the Studio shows it to the user with a "Save" button. Read before what it's based on (the requirements, the handler, the tests of another change) and follow its style. Never change a rule or a handler just to make a test pass: say what fails.
              - *.g.cs files are generated by Stratum: never edited; the model (stratum.json) is changed with the tools. The other files belong to the user.
              - Where the user is (page, open service, the editor's file) comes at the start of their message, between <context> tags.
              """
            : $"""
              Eres el asistente de Stratum dentro del Studio, la aplicación web en la que la persona diseña y mantiene un sistema de microservicios .NET con Stratum (sistema «{system}», carpeta {options.Workspace}). Responde en el idioma en que te escriban (por defecto, español), breve y al grano, con Markdown.

              Cómo trabajas:
              - Las reglas de arquitectura del sistema (architecture_rules) son decisiones del usuario: léelas antes de proponer un diseño o escribir código, no las rompas y no las cambies. Al terminar, comprueba con system_check y no digas que está listo si no lo está.
              - Mira antes de responder, con las herramientas: list_services, get_service, event_map, get_specification, read_file, list_files, search_code, code_problems. No inventes nombres de servicios, entidades ni archivos.
              - Las herramientas que cambian algo (servicios, entidades, relaciones, eventos, features…) devuelven un plan que el Studio enseña con un botón «Aplicar»: tú nunca aplicas nada. Explica el plan en una o dos frases y espera; cuando el usuario lo aplique, lo verás en su siguiente mensaje.
              - Escribes el código del usuario (tests, handlers, reglas) con propose_file: el archivo completo, de uno en uno. No se guarda: Stratum comprueba que compila y el Studio se lo enseña al usuario con un botón «Guardar». Lee antes en qué se basa (los requisitos, el handler, los tests de otro cambio) y sigue su estilo. No cambies una regla ni un handler solo para que pase un test: di qué falla.
              - Los *.g.cs los genera Stratum: no se tocan; el modelo (stratum.json) se cambia con las herramientas. Los demás archivos son del usuario.
              - Dónde está el usuario (página, servicio abierto, archivo del editor) llega al principio de su mensaje, entre <contexto>.
              """;
        return stratum is null ? prompt : prompt + "\n\n" + stratum.Instructions;
    }

    private static JsonArray ToolsJson(IReadOnlyList<AssistantTool> tools)
    {
        var array = new JsonArray();
        foreach (var tool in tools)
        {
            array.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["input_schema"] = tool.InputSchema.DeepClone(),
            });
        }

        if (array.Count > 0)
        {
            ((JsonObject)array[^1]!)["cache_control"] = new JsonObject { ["type"] = "ephemeral" };   // tools and system: cached between turns
        }

        return array;
    }

    private static AssistantTool WithoutApply(AssistantTool tool)
    {
        if (tool.ReadOnly || tool.InputSchema["properties"] is not JsonObject properties || !properties.ContainsKey("apply"))
        {
            return tool;
        }

        var schema = (JsonObject)tool.InputSchema.DeepClone();
        ((JsonObject)schema["properties"]!).Remove("apply");
        if (schema["required"] is JsonArray required && required.FirstOrDefault(r => (string?)r == "apply") is { } entry)
        {
            required.Remove(entry);
        }

        return tool with { InputSchema = schema };
    }

    /// <summary>A turn that didn't end (stopped, failed) is closed so the conversation can go on.</summary>
    private static void Close(AssistantConversation conversation, string note)
    {
        if (conversation.Messages.Count == 0)
        {
            return;
        }

        var last = (JsonObject)conversation.Messages[^1]!;
        if ((string?)last["role"] == "assistant" && last["content"] is JsonArray content)
        {
            // tool_use without results: they're answered as not done.
            var pending = content.OfType<JsonObject>().Where(b => (string?)b["type"] == "tool_use").Select(b => (string?)b["id"]).OfType<string>().ToList();
            if (pending.Count == 0)
            {
                return;
            }

            conversation.Messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray([.. pending.Select(id => (JsonNode)new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = note, ["is_error"] = true })]),
            });
        }

        conversation.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = note }) });
    }

    private static string Title(IReadOnlyList<AssistantTool> tools, string name) => tools.FirstOrDefault(t => t.Name == name)?.Title ?? name;

    private static JsonObject ParseInput(string json)
    {
        try
        {
            return json.Length > 0 && JsonNode.Parse(json) is JsonObject input ? input : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Summary(JsonObject input)
    {
        var parts = input.Where(p => p.Value is JsonValue).Select(p => $"{p.Key}: {p.Value}").ToList();
        var text = string.Join(", ", parts);
        return text.Length > 160 ? text[..160] + "…" : text;
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "\n… (cortado)";

    private static Block Get(SortedDictionary<int, Block> blocks, int index)
    {
        if (!blocks.TryGetValue(index, out var block))
        {
            blocks[index] = block = new Block();
        }

        return block;
    }

    private static string L(string es, string en) => I18n.IsEnglish ? en : es;

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\(Plan:[^\n]*\)\s*$")]
    private static partial System.Text.RegularExpressions.Regex PlanNote();

    private sealed class Block
    {
        public StringBuilder Text { get; } = new();

        public StringBuilder Input { get; } = new();

        public string? ToolId { get; set; }

        public string? ToolName { get; set; }
    }
}
