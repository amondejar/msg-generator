using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Stratum.Core;
using Stratum.Core.Processes;
using Stratum.Studio.Assistant;
using Stratum.Studio.Components;
using Stratum.Studio.Editor;
using Stratum.Studio.State;

namespace Stratum.Studio;

/// <summary>Hosts stratum studio on localhost: a Blazor Server app over the same engine as the CLI.</summary>
public static class StudioServer
{
    private const string Icon = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><path d="M16 3 30 10 16 17 2 10z" fill="#5EEAD4"/><path d="M4.5 15 16 20.8 27.5 15 30 16.3 16 23.3 2 16.3z" fill="#2DD4BF"/><path d="M4.5 21 16 26.8 27.5 21 30 22.3 16 29.3 2 22.3z" fill="#0D9488"/></svg>
        """;

    public static WebApplication Build(StudioOptions options, int port, string[]? args = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args ?? [],
            ContentRootPath = AppContext.BaseDirectory,
        });

        // Framework assets (blazor.web.js) when running from the build output instead of a published tool.
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");   // local only: the Studio writes to your disk
        builder.Logging.SetMinimumLevel(LogLevel.Error);   // keep the console clean; the UI reports problems
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.None);   // a busy port is told in a sentence, not in a stack trace

        // Closing doesn't wait for the open pages (they keep a connection, 30 seconds by default): Ctrl+C closes at once.
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<StratumUpdateCheck>();
        builder.Services.AddScoped<StudioState>();
        builder.Services.AddSingleton<ProcessRunner>();   // disposed on shutdown: kills every process it started
        builder.Services.AddSingleton<Toolchain>();
        builder.Services.AddSingleton<MigrationAssistant>();
        builder.Services.AddSingleton<EditorLauncher>();
        builder.Services.AddSingleton<BuildRunner>();
        builder.Services.AddSingleton<ChangeBuilds>();
        builder.Services.AddSingleton<CodeWorkspace>();   // the editor's IntelliSense (Roslyn)

        // The assistant (side panel): Claude with Stratum's tools. Its key is kept encrypted with these keys, in
        // ~/.stratum/keys (a fixed application name: they keep working after updating Stratum).
        var protection = builder.Services.AddDataProtection()
            .SetApplicationName("Stratum.Studio")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(AssistantSettings.Home, "keys")));
        if (OperatingSystem.IsWindows())
        {
            protection.ProtectKeysWithDpapi();
        }

        builder.Services.AddSingleton<AssistantSettings>();
        builder.Services.AddSingleton<CopilotAssistant>();
        builder.Services.AddSingleton(new ClaudeClient(new HttpClient { Timeout = TimeSpan.FromMinutes(10) }));
        builder.Services.AddSingleton<StudioTools>();
        builder.Services.AddSingleton<AssistantChat>();
        if (options.Tools is { } tools)
        {
            builder.Services.AddSingleton(tools);
        }
        builder.Services.AddRazorComponents().AddInteractiveServerComponents()
            .AddHubOptions(hub => hub.MaximumReceiveMessageSize = 1024 * 1024);   // the editor of "Your code" sends whole files

        var app = builder.Build();

        // The tab's icon, for every page (the designers and the traces too): browsers ask for it by this name.
        app.MapGet("/favicon.ico", () => Results.Text(Icon, "image/svg+xml"));
        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapMonaco();
        app.MapCode();
        app.MapAssistant();
        app.MapFiles();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        DesignerApi.Map(app, options);
        EntityDesignerApi.Map(app, options);
        TracesApi.Map(app, options);
        ScenariosApi.Map(app, options);
        return app;
    }

    public static async Task RunAsync(StudioOptions options, int port, bool openBrowser, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);

        // Closing the window (or the terminal) isn't Ctrl+C: Windows ends the process as soon as the handler returns, so it
        // waits until everything is closed.
        using var closed = new ManualResetEventSlim();
        try
        {
            await using var app = Build(options, port);
            using var windowClosed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, signal =>
            {
                signal.Cancel = true;
                app.Lifetime.StopApplication();
                closed.Wait(TimeSpan.FromSeconds(4));
            });
            app.Lifetime.ApplicationStopping.Register(ChildProcesses.KillAll);   // first of all: open pages can delay the rest
            await ServeAsync(app, options, port, openBrowser, output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ChildProcesses.KillAll();
            closed.Set();
        }
    }

    private static async Task ServeAsync(WebApplication app, StudioOptions options, int port, bool openBrowser, TextWriter output, CancellationToken cancellationToken)
    {
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            var other = StratumProcesses.List().FirstOrDefault(p => p.Kind == StratumProcesses.Studio && p.Port == port);
            throw new StratumException(other is null
                ? $"El puerto {port} está ocupado. Prueba con otro: stratum studio --port {port + 1}"
                : $"Ya hay un Studio en http://localhost:{port} (sistema {other.Workspace}). Úsalo, ciérralo con «stratum stop {other.Pid}» o abre este en otro puerto: --port {port + 1}");
        }

        using var registered = StratumProcesses.RegisterCurrent(StratumProcesses.Studio, "Studio", options.Workspace, port);
        var url = $"http://localhost:{port}";
        await output.WriteLineAsync($"✔ Stratum Studio en {url}  (Ctrl+C para salir)").ConfigureAwait(false);
        await output.WriteLineAsync($"  sistema: {Path.GetFullPath(options.Workspace)}").ConfigureAwait(false);

        if (StratumProcesses.Leftovers() is { Count: > 0 } left)
        {
            await output.WriteLineAsync($"⚠ De una sesión anterior queda en marcha: {string.Join(", ", left.Select(p => $"{p.Title} ({p.Pid})"))}. Ciérralo desde el Studio o con: stratum stop --left").ConfigureAwait(false);
        }

        if (openBrowser)
        {
            TryOpenBrowser(url);
        }

        await app.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No default browser (e.g. a server or a container): the URL is printed anyway.
        }
    }
}
