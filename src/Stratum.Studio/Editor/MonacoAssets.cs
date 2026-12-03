using System.Collections.Frozen;
using System.IO.Compression;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Stratum.Studio.Editor;

/// <summary>
/// The code editor of "Your code": Monaco (the editor of VS Code, MIT), a trimmed build embedded in the Studio as one
/// zip (no CDN: it works offline) and served from /_studio/monaco/.
/// </summary>
public static class MonacoAssets
{
    public const string BasePath = "/_studio/monaco";

    /// <summary>The script each editor worker starts with (language services run there, off the page).</summary>
    public const string WorkerPath = "worker.js";

    private const string WorkerBootstrap =
        "self.MonacoEnvironment = { baseUrl: self.location.origin + '" + BasePath + "/' };\n" +
        "importScripts(self.location.origin + '" + BasePath + "/vs/base/worker/workerMain.js');\n";

    private static readonly Lazy<FrozenDictionary<string, byte[]>> Files = new(Load);

    public static void MapMonaco(this IEndpointRouteBuilder app) =>
        app.MapGet(BasePath + "/{**path}", (string path, HttpContext context) =>
        {
            if (path == WorkerPath)
            {
                // Same origin as the page, so the worker may load Monaco's worker code (a data: worker could not).
                context.Response.Headers.CacheControl = "no-cache";
                return Results.Text(WorkerBootstrap, "text/javascript; charset=utf-8");
            }

            if (!Files.Value.TryGetValue(path, out var bytes))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.Bytes(bytes, ContentType(path));
        });

    private static FrozenDictionary<string, byte[]> Load()
    {
        using var stream = typeof(MonacoAssets).Assembly.GetManifestResourceStream("Stratum.Studio.Editor.monaco.zip");
        if (stream is null)
        {
            return FrozenDictionary<string, byte[]>.Empty;
        }

        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.Length > 0 || !e.FullName.EndsWith('/')))
        {
            using var content = entry.Open();
            using var memory = new MemoryStream();
            content.CopyTo(memory);
            files[entry.FullName.Replace('\\', '/')] = memory.ToArray();
        }

        return files.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".ttf" => "font/ttf",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };
}
