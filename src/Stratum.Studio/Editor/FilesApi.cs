using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Studio.Localization;
using Stratum.Studio.State;

namespace Stratum.Studio.Editor;

/// <summary>
/// The explorer of "Your code" (Editor/files.js): the service's tree, reading and saving files, creating, renaming,
/// duplicating and deleting them (UserCode keeps Stratum's files and what's outside the folder out of reach), building
/// or testing a project and opening a file in the IDE. Every request names its folder, which has to be one inside the
/// Studio's workspace.
/// </summary>
public static class FilesApi
{
    public const string BasePath = "/_studio/files";

    public sealed record FileRequest(string Root, string Path, string? Text, bool Force, string? Template, int? Line);

    public sealed record RenameRequest(string Root, string Path, string NewPath, bool Force);

    public sealed record BuildRequest(string Root, string? Project, string? Kind);

    public static void MapFiles(this IEndpointRouteBuilder app)
    {
        app.MapGet("/_studio/files.js", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Text(Script.Value, "text/javascript; charset=utf-8");
        });

        // Only the Studio's own pages: another site open in the browser can't touch the files.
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
            catch (Exception e) when (e is StratumException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        api.MapGet("/tree", (string root, StudioOptions options) =>
        {
            var folder = Folder(options, root);
            var tree = UserCode.Tree(folder);
            return Results.Ok(new
            {
                root = folder,
                name = Path.GetFileName(folder),
                folders = tree.Folders,
                files = tree.Files.Select(f => new { path = f.Path, length = f.Length, kind = f.Kind.ToString().ToLowerInvariant(), pair = f.Pair }),
            });
        });

        api.MapGet("/read", (string root, string path, StudioOptions options) =>
        {
            var folder = Folder(options, root);
            var kind = UserCode.Kind(path);
            return Results.Ok(new { path, text = UserCode.ReadAny(folder, path), readOnly = kind != UserCodeKind.User, kind = kind.ToString().ToLowerInvariant() });
        });

        api.MapPost("/save", (FileRequest request, StudioOptions options) =>
        {
            var changed = UserCode.Save(Folder(options, request.Root), request.Path, request.Text ?? throw new StratumException("Falta el texto."));
            return Results.Ok(new { changed });
        });

        api.MapPost("/create", (FileRequest request, StudioOptions options) =>
        {
            var folder = Folder(options, request.Root);
            var template = Enum.TryParse<UserCodeTemplate>(request.Template, ignoreCase: true, out var t) ? t
                : request.Path.Trim().EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? UserCodeTemplate.Class : UserCodeTemplate.Empty;
            var text = request.Text ?? UserCode.Template(folder, request.Path, template);
            UserCode.Create(folder, request.Path, text);
            var path = request.Path.Trim().Replace('\\', '/');
            return Results.Ok(new { path, text = UserCode.Read(folder, path) });
        });

        api.MapPost("/folder", (FileRequest request, StudioOptions options) =>
        {
            UserCode.CreateFolder(Folder(options, request.Root), request.Path);
            return Results.Ok(new { path = request.Path.Trim().Replace('\\', '/').TrimEnd('/') });
        });

        api.MapPost("/rename", (RenameRequest request, StudioOptions options) =>
            Results.Ok(new { path = UserCode.Rename(Folder(options, request.Root), request.Path, request.NewPath, request.Force) }));

        api.MapPost("/duplicate", (FileRequest request, StudioOptions options) =>
            Results.Ok(new { path = UserCode.Duplicate(Folder(options, request.Root), request.Path) }));

        api.MapPost("/delete", (FileRequest request, StudioOptions options) =>
        {
            UserCode.Delete(Folder(options, request.Root), request.Path, request.Force);
            return Results.Ok(new { path = request.Path });
        });

        // The namespace and the content a template would give, for the "New file" dialog.
        api.MapGet("/template", (string root, string path, string? template, StudioOptions options) =>
        {
            var folder = Folder(options, root);
            var kind = Enum.TryParse<UserCodeTemplate>(template, ignoreCase: true, out var t) ? t : UserCodeTemplate.Class;
            return Results.Ok(new { space = UserCode.Namespace(folder, path), text = UserCode.Template(folder, path, kind) });
        });

        api.MapPost("/ide", (FileRequest request, StudioOptions options, EditorLauncher editors) =>
        {
            var folder = Folder(options, request.Root);
            var full = string.IsNullOrWhiteSpace(request.Path) ? folder : Path.GetFullPath(Path.Combine(folder, request.Path));
            if (!IsInside(folder, full) && full != folder)
            {
                throw new StratumException($"{request.Path} está fuera de la carpeta.");
            }

            try
            {
                var message = File.Exists(full) && !full.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) && !full.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                    ? editors.OpenFile(full, request.Line)
                    : editors.Open(full);
                return Results.Ok(new { message, editor = editors.Current.Name });
            }
            catch (Exception e) when (e is FileNotFoundException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return Results.BadRequest(new { error = I18n.L($"No se pudo abrir: {e.Message}", $"Couldn't open it: {e.Message}") });
            }
        });

        // Build (or test) the folder or one of its projects, and what it said about each file (paths from the folder).
        api.MapPost("/build", async (BuildRequest request, StudioOptions options, BuildRunner builds, HttpContext http) =>
        {
            var folder = Folder(options, request.Root);
            var kind = request.Kind == BuildRunner.Test ? BuildRunner.Test : BuildRunner.Build;
            string? project = null;
            if (!string.IsNullOrWhiteSpace(request.Project))
            {
                project = Path.GetFullPath(Path.Combine(folder, request.Project));
                if (!IsInside(folder, project) || !File.Exists(project) || !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    throw new StratumException($"{request.Project} no es un proyecto de la carpeta.");
                }
            }

            var name = project is null ? Path.GetFileName(folder) : Path.GetFileNameWithoutExtension(project);
            var title = kind == BuildRunner.Test ? I18n.L($"Probar {name}", $"Test {name}") : I18n.L($"Compilar {name}", $"Build {name}");
            var job = builds.Start(kind, folder, title, project);
            await job.Completion.WaitAsync(http.RequestAborted).ConfigureAwait(false);
            return Results.Ok(Report(builds, kind, folder, job.ExitCode));
        });

        // The last build's errors and warnings of the folder (the explorer's badges when the page opens).
        api.MapGet("/issues", (string root, StudioOptions options, BuildRunner builds) =>
        {
            var folder = Folder(options, root);
            return builds.Report(BuildRunner.Build, folder) is null ? Results.NoContent() : Results.Ok(Report(builds, BuildRunner.Build, folder, null));
        });
    }

    private static object Report(BuildRunner builds, string kind, string folder, int? exitCode)
    {
        var report = builds.Report(kind, folder);
        var issues = report is null ? [] : report.Errors.Concat(report.Warnings).Select(i =>
        {
            var file = i.File is { Length: > 0 } f ? SafeFull(f, folder) : null;
            return new
            {
                file = file is not null && IsInside(folder, file) ? Path.GetRelativePath(folder, file).Replace('\\', '/') : null,
                line = i.Line,
                column = i.Column,
                code = i.Code,
                message = i.Message,
                error = i.IsError,
            };
        }).ToList();
        return new
        {
            ok = exitCode is null ? report is not null && report.Errors.Count == 0 : exitCode == 0,
            exitCode,
            errors = report?.Errors.Count ?? 0,
            warnings = report?.Warnings.Count ?? 0,
            passed = report?.Passed,
            failed = report?.Failed,
            failures = report?.Failures.Select(f => new { name = f.Name, message = f.Message }),
            issues,
        };
    }

    /// <summary>The folder a request names, when it's one inside the Studio's workspace.</summary>
    private static string Folder(StudioOptions options, string root)
    {
        var workspace = Path.GetFullPath(options.Workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var folder = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (folder.Length == 0 || !IsInside(workspace, folder) || !Directory.Exists(folder))
        {
            throw new StratumException(I18n.L("Esa carpeta no es del sistema abierto en el Studio.", "That folder isn't part of the system open in the Studio."));
        }

        return folder;
    }

    private static bool IsInside(string folder, string path) =>
        path.StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string SafeFull(string path, string relativeTo)
    {
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(relativeTo, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static readonly Lazy<string> Script = new(() =>
    {
        using var stream = typeof(FilesApi).Assembly.GetManifestResourceStream("Stratum.Studio.Editor.files.js");
        using var reader = new StreamReader(stream ?? throw new InvalidOperationException("files.js is missing from the Studio."));
        return reader.ReadToEnd();
    });
}
