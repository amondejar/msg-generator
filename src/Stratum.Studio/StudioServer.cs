using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Stratum.Studio.Assistant;
using Stratum.Studio.Components;
using Stratum.Studio.Editor;
using Stratum.Studio.State;

namespace Stratum.Studio;

/// <summary>Hosts stratum studio on localhost: a Blazor Server app over the same engine as the CLI.</summary>
public static class StudioServer
{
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

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<StratumUpdateCheck>();
        builder.Services.AddScoped<StudioState>();
        builder.Services.AddSingleton<ProcessRunner>();   // disposed on shutdown: kills every process it started
        builder.Services.AddSingleton<Toolchain>();
        builder.Services.AddSingleton<MigrationAssistant>();
        builder.Services.AddSingleton<EditorLauncher>();
        builder.Services.AddSingleton<BuildRunner>();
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

        await using var app = Build(options, port);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        var url = $"http://localhost:{port}";
        await output.WriteLineAsync($"✔ Stratum Studio en {url}  (Ctrl+C para salir)").ConfigureAwait(false);
        await output.WriteLineAsync($"  sistema: {Path.GetFullPath(options.Workspace)}").ConfigureAwait(false);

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
