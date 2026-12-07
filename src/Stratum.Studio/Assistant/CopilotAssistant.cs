using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Stratum.Core;
using Stratum.Studio.Localization;

namespace Stratum.Studio.Assistant;

/// <summary>What the Copilot CLI says about itself: found or not, signed in as whom, and the models of the plan.</summary>
public sealed record CopilotStatus(bool Available, string? Cli, bool SignedIn, string? Login, string? Message, IReadOnlyList<CopilotModel> Models);

/// <summary>A model Copilot offers (its multiplier: how many premium requests a message costs).</summary>
public sealed record CopilotModel(string Id, string Name, double? Multiplier);

/// <summary>
/// GitHub Copilot as the assistant's model, with the person's own Copilot subscription: the official Copilot SDK
/// drives the Copilot CLI they have installed and signed in (copilot login), as a child process. Only Stratum's tools:
/// none of the CLI's (shell, editing files…), so it changes the system the same way Claude does, with plans.
/// </summary>
public sealed partial class CopilotAssistant(ILogger<CopilotAssistant> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private CopilotClient? client;
    private string? clientCli;
    private IReadOnlyList<CopilotModel>? models;

    /// <summary>The Copilot CLI: STRATUM_COPILOT_CLI, else COPILOT_CLI_PATH, else the copilot of the PATH or its installers' folders.</summary>
    public static string? CliPath()
    {
        foreach (var variable in new[] { "STRATUM_COPILOT_CLI", "COPILOT_CLI_PATH" })
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path && File.Exists(path))
            {
                return path;
            }
        }

        var found = ToolLocator.Find("copilot");
        return Path.IsPathRooted(found) && File.Exists(found) ? found : null;
    }

    /// <summary>The CLI's data folder: the same as the person's own copilot (their sign-in), ~/.copilot or COPILOT_HOME.</summary>
    private static string Home =>
        Environment.GetEnvironmentVariable("COPILOT_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");

    /// <summary>Whether the CLI is there and signed in, and the models of the plan (it starts the CLI: a few seconds).</summary>
    public async Task<CopilotStatus> StatusAsync(CancellationToken cancellationToken)
    {
        var cli = CliPath();
        if (cli is null)
        {
            return new CopilotStatus(false, null, false, null, null, []);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var copilot = await ClientAsync(timeout.Token).ConfigureAwait(false);
            if (TestProvider() is { } test)
            {
                return new CopilotStatus(true, cli, true, "BYOK " + test.BaseUrl, null, [new CopilotModel("test-model", "Test model", 1)]);
            }

            var auth = await copilot.GetAuthStatusAsync(timeout.Token).ConfigureAwait(false);
            if (!auth.IsAuthenticated)
            {
                return new CopilotStatus(true, cli, false, null, auth.StatusMessage, []);
            }

            return new CopilotStatus(true, cli, true, auth.Login, null, await ModelsAsync(copilot, timeout.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await ResetAsync().ConfigureAwait(false);
            return new CopilotStatus(true, cli, false, null, I18n.L("La Copilot CLI no respondió a tiempo.", "The Copilot CLI didn't answer in time."), []);
        }
        catch (Exception e) when (IsCopilotFailure(e))
        {
            LogFailed(logger, e);
            await ResetAsync().ConfigureAwait(false);
            return new CopilotStatus(true, cli, false, null, Friendly(e), []);
        }
    }

    /// <summary>
    /// A conversation with Copilot: <paramref name="model"/>, the system prompt after the CLI's own, and only
    /// <paramref name="tools"/> (Stratum's), which run in this process.
    /// </summary>
    public async Task<CopilotSession> SessionAsync(string model, string systemPrompt, IReadOnlyList<AIFunction> tools, CancellationToken cancellationToken)
    {
        var copilot = await ClientAsync(cancellationToken).ConfigureAwait(false);
        var test = TestProvider();
        if (test is null && !(await copilot.GetAuthStatusAsync(cancellationToken).ConfigureAwait(false)).IsAuthenticated)
        {
            throw new CopilotUnavailableException(I18n.L(
                "La Copilot CLI no tiene la sesión iniciada: ejecuta «copilot login» en una consola y vuelve a probar.",
                "The Copilot CLI isn't signed in: run \"copilot login\" in a terminal and try again."));
        }

        var options = new CreateSessionOptions
        {
            Model = model,
            SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Append, Content = systemPrompt },
            Tools = new SessionToolOptions { Definitions = [.. tools], AvailableTools = [.. tools.Select(t => t.Name)] },
            Events = new SessionEventOptions { Streaming = true },
            Permissions = new SessionPermissionOptions { OnRequest = AllowStratumTools(tools) },
        };
        if (test is not null)
        {
            UseTestProvider(options, test);
        }

        return await copilot.CreateSessionAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// For Stratum's tests: STRATUM_COPILOT_TEST_PROVIDER=type|baseUrl|key makes the CLI answer with that provider
    /// (a fake of the model) instead of GitHub's, without signing in.
    /// </summary>
#pragma warning disable MCPSDK001 // Named providers are "experimental" in the SDK.
    private static void UseTestProvider(CreateSessionOptions options, Microsoft.Copilot.NamedProviderConfig test)
    {
        options.GitHub = new SessionGitHubOptions { Capi = new Microsoft.Copilot.CapiSessionOptions { Enabled = false } };
        options.Inference = new SessionInferenceOptions { DefaultProvider = test.Name, Providers = [test] };
    }

    private static Microsoft.Copilot.NamedProviderConfig? TestProvider() =>
        Environment.GetEnvironmentVariable("STRATUM_COPILOT_TEST_PROVIDER")?.Split('|') is [var type, var baseUrl, var key]
            ? new Microsoft.Copilot.NamedProviderConfig { Name = "test", Type = type, BaseUrl = baseUrl, ApiKey = key }
            : null;
#pragma warning restore MCPSDK001

    /// <summary>Forgets the CLI process (it died, or answers wrong): the next request starts another.</summary>
    public async Task ResetAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync().ConfigureAwait(false);
        gate.Dispose();
    }

    /// <summary>What a failure of the CLI or of Copilot is, for the person.</summary>
    public static string Friendly(Exception e) => e switch
    {
        CopilotUnavailableException => e.Message,
        IOException => I18n.L($"Se perdió la conexión con la Copilot CLI ({e.Message}).", $"The connection with the Copilot CLI was lost ({e.Message})."),
        RemoteRpcException remote when remote.Message.Contains("protocol", StringComparison.OrdinalIgnoreCase) => I18n.L(
            $"La Copilot CLI no habla la versión que espera el Studio: actualízala («copilot update»). {remote.Message}",
            $"The Copilot CLI doesn't speak the version the Studio expects: update it (\"copilot update\"). {remote.Message}"),
        _ => I18n.L($"Copilot: {e.Message}", $"Copilot: {e.Message}"),
    };

    public static bool IsCopilotFailure(Exception e) =>
        e is IOException or RemoteRpcException or InvalidOperationException or CopilotUnavailableException
            or System.ComponentModel.Win32Exception or JsonException or ObjectDisposedException or TimeoutException;

    private async Task<CopilotClient> ClientAsync(CancellationToken cancellationToken)
    {
        var cli = CliPath() ?? throw new CopilotUnavailableException(I18n.L(
            "No se encuentra la Copilot CLI: instálala (winget install GitHub.Copilot, o npm install -g @github/copilot) e inicia sesión con «copilot login».",
            "The Copilot CLI can't be found: install it (winget install GitHub.Copilot, or npm install -g @github/copilot) and sign in with \"copilot login\"."));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (client is not null && clientCli == cli)
            {
                return client;
            }

            await StopAsync().ConfigureAwait(false);
            var runtime = RuntimeConnection.ForSpawnedStdio(cli, baseDirectory: Home);
            var started = new CopilotClient(new CopilotClientOptions { Mode = CopilotClientMode.Empty, Runtime = runtime });
            try
            {
                await started.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await started.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            (client, clientCli, models) = (started, cli, null);
            LogStarted(logger, cli);
            return started;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IReadOnlyList<CopilotModel>> ModelsAsync(CopilotClient copilot, CancellationToken cancellationToken)
    {
        if (models is { } known)
        {
            return known;
        }

        var listed = await copilot.ListModelsAsync(cancellationToken).ConfigureAwait(false);
        var result = listed
            .Where(m => m.Policy is null || m.Policy.State != Microsoft.Copilot.Rpc.ModelPolicyState.Disabled)
            .Select(m => new CopilotModel(m.Id, string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name, m.Billing?.Multiplier))
            .ToList();
        if (!result.Any(m => m.Id == AssistantSettings.DefaultCopilotModel))
        {
            result.Insert(0, new CopilotModel(AssistantSettings.DefaultCopilotModel, "Auto", null));
        }

        models = result;
        return result;
    }

    private async Task StopAsync()
    {
        var old = client;
        (client, clientCli, models) = (null, null, null);
        if (old is null)
        {
            return;
        }

        try
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (IsCopilotFailure(e))
        {
            LogFailed(logger, e);
        }
    }

    /// <summary>Only Stratum's tools run (they're the only ones the session has); anything else is refused.</summary>
#pragma warning disable MCPSDK001 // PermissionDecision is still "experimental" in the SDK: it's how a request is answered.
    private static Func<PermissionRequest, PermissionInvocation, Task<Microsoft.Copilot.Rpc.PermissionDecision>> AllowStratumTools(IReadOnlyList<AIFunction> tools)
    {
        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return (request, _) => Task.FromResult<Microsoft.Copilot.Rpc.PermissionDecision>(request switch
        {
            PermissionRequestCustomTool custom when names.Contains(custom.ToolName) => Microsoft.Copilot.Rpc.PermissionDecision.ApproveOnce(),
            _ => Microsoft.Copilot.Rpc.PermissionDecision.Reject(I18n.L("En el Studio solo se usan las herramientas de Stratum.", "In the Studio only Stratum's tools are used.")),
        });
    }
#pragma warning restore MCPSDK001

    [LoggerMessage(Level = LogLevel.Information, Message = "Copilot CLI started: {Cli}")]
    private static partial void LogStarted(ILogger logger, string cli);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Copilot CLI failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

/// <summary>Copilot can't be used now (no CLI, not signed in): the message says what to do.</summary>
public sealed class CopilotUnavailableException(string message) : Exception(message);

/// <summary>
/// One of Stratum's tools as the Copilot SDK sees it (Microsoft.Extensions.AI): its JSON schema as it is, and a call
/// that goes to the assistant (which shows it, makes plans of the changes and runs the rest).
/// </summary>
public sealed class StratumFunction(AssistantTool tool, Func<string, string, JsonObject, CancellationToken, Task<string>> call) : AIFunction
{
    private static readonly IReadOnlyDictionary<string, object?> NoPrompt = new Dictionary<string, object?>(StringComparer.Ordinal) { ["skip_permission"] = true };

    private readonly JsonElement schema = JsonDocument.Parse(tool.InputSchema.ToJsonString()).RootElement.Clone();

    public override string Name => tool.Name;

    public override string Description => tool.Description;

    public override JsonElement JsonSchema => schema;

    public override IReadOnlyDictionary<string, object?> AdditionalProperties => NoPrompt;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var input = new JsonObject();
        foreach (var (key, value) in arguments)
        {
            input[key] = value switch
            {
                null => null,
                JsonElement element => JsonNode.Parse(element.GetRawText()),
                JsonNode node => node.DeepClone(),
                _ => JsonValue.Create(value.ToString()),
            };
        }

        var id = arguments.Context is { } context && context.TryGetValue(typeof(ToolInvocation), out var found) && found is ToolInvocation invocation
            ? invocation.ToolCallId
            : Guid.NewGuid().ToString("N");
        return await call(id, tool.Name, input, cancellationToken).ConfigureAwait(false);
    }
}
