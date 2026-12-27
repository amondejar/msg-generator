using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Stratum.Studio.State;

namespace Stratum.Studio.Editor;

/// <summary>
/// The IntelliSense of the code editor: each project of the system (the .csproj of the file being edited, and the
/// projects of the system it references) as a Roslyn compilation, kept up to date with the disk and with what's being
/// typed. What msbuild says of the project (references, implicit usings, source generators, C# options) is asked once,
/// in the background, and again when the .csproj or its restore change.
/// </summary>
public sealed class CodeWorkspace(StudioOptions options, ILogger<CodeWorkspace> logger) : IDisposable
{
    private readonly string workspace = Path.GetFullPath(options.Workspace);
    private readonly ConcurrentDictionary<string, Lazy<Task<CodeProject>>> projects = new(PathComparer);
    private readonly ConcurrentDictionary<string, DateTimeOffset> failures = new(PathComparer);
    private readonly CancellationTokenSource stopping = new();

    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Why the last load of a project failed (shown once in the editor).</summary>
    public string? LastError { get; private set; }

    /// <summary>The .csproj that compiles <paramref name="file"/>: the nearest one above it, inside the system.</summary>
    public string? ProjectOf(string file)
    {
        var full = Path.GetFullPath(file);
        if (!IsInside(full))
        {
            return null;
        }

        for (var folder = Path.GetDirectoryName(full); folder is not null && IsInside(folder); folder = Path.GetDirectoryName(folder))
        {
            var found = Directory.EnumerateFiles(folder, "*.csproj").ToList();
            if (found.Count == 1)
            {
                return found[0];
            }

            if (found.Count > 1)
            {
                return null;   // several projects in one folder: not knowable which compiles the file
            }
        }

        return null;
    }

    /// <summary>
    /// The project, loaded (msbuild the first time: seconds). Null when it can't be: no SDK, a restore that fails…
    /// (<see cref="LastError"/>); it's tried again after a while.
    /// </summary>
    public async Task<CodeProject?> ProjectAsync(string projectFile, CancellationToken cancellationToken)
    {
        projectFile = Path.GetFullPath(projectFile);
        if (failures.TryGetValue(projectFile, out var failedAt) && DateTimeOffset.UtcNow - failedAt < TimeSpan.FromSeconds(30))
        {
            return null;
        }

        var lazy = projects.GetOrAdd(projectFile, file => new Lazy<Task<CodeProject>>(() => LoadAsync(file, [])));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CodeProjectException e)
        {
            projects.TryRemove(new KeyValuePair<string, Lazy<Task<CodeProject>>>(projectFile, lazy));
            failures[projectFile] = DateTimeOffset.UtcNow;
            LastError = e.Message;
            logger.LogWarning("IntelliSense: {Project} could not be loaded: {Reason}", projectFile, e.Message);
            return null;
        }
    }

    /// <summary>Forgets a project and the ones it references: the next request loads them again.</summary>
    public void Forget(string projectFile)
    {
        projectFile = Path.GetFullPath(projectFile);
        failures.TryRemove(projectFile, out _);
        if (projects.TryRemove(projectFile, out var lazy) && lazy is { IsValueCreated: true, Value.IsCompletedSuccessfully: true })
        {
            foreach (var referenced in lazy.Value.Result.Info.ProjectReferences)
            {
                Forget(referenced);
            }
        }
    }

    private async Task<CodeProject> LoadAsync(string projectFile, ImmutableHashSet<string> loading)
    {
        var info = await CodeProjectInfo.QueryAsync(projectFile, stopping.Token).ConfigureAwait(false);
        var referenced = new List<CodeProject>();
        foreach (var other in info.ProjectReferences.Where(p => IsInside(p) && !loading.Contains(p) && !PathComparer.Equals(p, projectFile)))
        {
            // The system's own projects (Domain, Application…) by their source: what's typed there is seen at once.
            var lazy = projects.GetOrAdd(other, file => new Lazy<Task<CodeProject>>(() => LoadAsync(file, loading.Add(projectFile))));
            try
            {
                referenced.Add(await lazy.Value.ConfigureAwait(false));
            }
            catch (CodeProjectException e)
            {
                // Without it the project would have half its types (and every one of them marked as an error) until the
                // Studio is restarted: better none for now, saying why, and again in a while.
                projects.TryRemove(new KeyValuePair<string, Lazy<Task<CodeProject>>>(other, lazy));
                throw new CodeProjectException(e.Message);
            }
        }

        return new CodeProject(info, referenced, this);
    }

    /// <summary>Asks msbuild again (the .csproj or its restore changed).</summary>
    internal async Task<CodeProjectInfo?> RequeryAsync(string projectFile)
    {
        try
        {
            return await CodeProjectInfo.QueryAsync(projectFile, stopping.Token).ConfigureAwait(false);
        }
        catch (CodeProjectException e)
        {
            LastError = e.Message;
            return null;
        }
    }

    internal bool IsInside(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = workspace.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.Equals(root, comparison) || full.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    public void Dispose()
    {
        stopping.Cancel();
        stopping.Dispose();
    }
}

/// <summary>A project that couldn't be loaded, and why.</summary>
public sealed class CodeProjectException(string message) : Exception(message)
{
    /// <summary>The error's code (NETSDK1064, NU1101), if it has one.</summary>
    public string? Code { get; init; }

    /// <summary>The error alone, without the project.</summary>
    public string? Detail { get; init; }
}

/// <summary>What msbuild says of a project: enough to compile it as the build does.</summary>
public sealed record CodeProjectInfo(
    string ProjectFile,
    string AssemblyName,
    CSharpParseOptions ParseOptions,
    CSharpCompilationOptions CompilationOptions,
    IReadOnlyList<string> References,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> Analyzers,
    string GlobalUsings,
    string Stamp)
{
    public string Directory => Path.GetDirectoryName(ProjectFile)!;

    private static readonly string[] Properties =
    [
        "AssemblyName", "OutputType", "LangVersion", "DefineConstants", "Nullable", "AllowUnsafeBlocks", "NoWarn",
        "TreatWarningsAsErrors", "WarningsAsErrors", "InterceptorsNamespaces", "InterceptorsPreviewNamespaces", "Features",
    ];

    /// <summary>What changes when msbuild must be asked again: the .csproj and its restore.</summary>
    public static string StampOf(string projectFile)
    {
        var assets = Path.Combine(Path.GetDirectoryName(projectFile)!, "obj", "project.assets.json");
        return $"{File.GetLastWriteTimeUtc(projectFile).Ticks}|{(File.Exists(assets) ? File.GetLastWriteTimeUtc(assets).Ticks : 0)}";
    }

    /// <summary>
    /// The packages of the project's last restore that are no longer on this machine (somebody emptied NuGet's cache).
    /// "dotnet build" downloads them again by itself; this query doesn't restore, and without them it fails (NETSDK1064)
    /// or, worse, says nothing and the editor marks as errors all the types they bring.
    /// </summary>
    public static IReadOnlyList<string> MissingPackages(string projectFile)
    {
        var assets = Path.Combine(Path.GetDirectoryName(projectFile)!, "obj", "project.assets.json");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(assets));
            if (!document.RootElement.TryGetProperty("libraries", out var libraries) || !document.RootElement.TryGetProperty("packageFolders", out var packageFolders))
            {
                return [];
            }

            var folders = packageFolders.EnumerateObject().Select(f => f.Name).ToList();
            return [.. libraries.EnumerateObject()
                .Where(l => l.Value.TryGetProperty("type", out var type) && type.GetString() == "package"
                            && l.Value.TryGetProperty("path", out var path) && path.GetString() is { Length: > 0 } relative
                            && !folders.Any(f => System.IO.Directory.Exists(Path.Combine(f, relative))))
                .Select(l => l.Name.Replace('/', ' '))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>
    /// Runs "dotnet msbuild -getItem/-getProperty" (a design-time resolve of the references: no build). It restores first
    /// only when it was never restored or its packages aren't on this machine any more.
    /// </summary>
    public static async Task<CodeProjectInfo> QueryAsync(string projectFile, CancellationToken cancellationToken)
    {
        var missing = MissingPackages(projectFile);
        var restore = missing.Count > 0 || !File.Exists(Path.Combine(Path.GetDirectoryName(projectFile)!, "obj", "project.assets.json"));
        try
        {
            try
            {
                return await QueryAsync(projectFile, restore, cancellationToken).ConfigureAwait(false);
            }
            catch (CodeProjectException ex) when (!restore && (ex.Code is "NETSDK1064" or "NETSDK1004" || IsNuGet(ex)))
            {
                // NU…: what a restore that failed left written (no network then); it may work now.
                return await QueryAsync(projectFile, restore: true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (CodeProjectException ex) when (IsNuGet(ex))
        {
            var what = missing.Count switch
            {
                0 => "no se pudieron descargar sus paquetes",
                1 => $"falta {missing[0]} en este equipo y no se pudo descargar",
                _ => $"faltan {missing[0]} y {missing.Count - 1} más en este equipo y no se pudieron descargar",
            };
            throw new CodeProjectException($"{Path.GetFileName(projectFile)}: {what} ({ex.Detail})") { Code = ex.Code };
        }

        static bool IsNuGet(CodeProjectException ex) => ex.Code?.StartsWith("NU", StringComparison.Ordinal) == true;
    }

    private static async Task<CodeProjectInfo> QueryAsync(string projectFile, bool restore, CancellationToken cancellationToken)
    {
        var stamp = StampOf(projectFile);
        var start = new ProcessStartInfo(DotnetHost())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(projectFile)!,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "msbuild", projectFile, "-nologo", "-t:ResolveAssemblyReferences", "-p:DesignTimeBuild=true", "-p:BuildProjectReferences=false" })
        {
            start.ArgumentList.Add(argument);
        }

        if (restore)
        {
            start.ArgumentList.Add("-restore");   // its packages are needed to know its types
        }

        foreach (var item in new[] { "ReferencePath", "Using", "Analyzer" })
        {
            start.ArgumentList.Add("-getItem:" + item);
        }

        foreach (var property in Properties)
        {
            start.ArgumentList.Add("-getProperty:" + property);
        }

        start.Environment["MSBUILDTERMINALLOGGER"] = "off";
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        start.Environment["DOTNET_NOLOGO"] = "1";

        string output;
        string errors;
        int exitCode;
        try
        {
            using var process = Process.Start(start) ?? throw new CodeProjectException("dotnet msbuild no arranca.");
            Stratum.Core.Processes.ChildProcesses.Own(process);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var reading = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var readingErrors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new CodeProjectException("dotnet msbuild no terminó a tiempo.");
            }

            output = await reading.ConfigureAwait(false);
            errors = await readingErrors.ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new CodeProjectException($"No se encuentra dotnet ({e.Message}).");
        }

        var json = output.IndexOf('{', StringComparison.Ordinal);
        if (exitCode != 0 || json < 0)
        {
            var reason = (output + "\n" + errors).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains(": error ", StringComparison.OrdinalIgnoreCase)) is { } line
                ? line[(line.IndexOf(": error ", StringComparison.OrdinalIgnoreCase) + 2)..]
                : $"dotnet msbuild terminó con el código {exitCode}";
            var code = reason.StartsWith("error ", StringComparison.OrdinalIgnoreCase) ? reason[6..].Split(':')[0].Trim() : null;
            throw new CodeProjectException($"{Path.GetFileName(projectFile)}: {reason}") { Code = code, Detail = reason };
        }

        using var document = JsonDocument.Parse(output[json..]);
        return FromMsbuild(projectFile, document.RootElement, restore ? StampOf(projectFile) : stamp);   // the restore writes what the stamp looks at
    }

    /// <summary>The project from msbuild's JSON (separate, for the tests).</summary>
    public static CodeProjectInfo FromMsbuild(string projectFile, JsonElement root, string stamp)
    {
        string Property(string name) =>
            root.TryGetProperty("Properties", out var properties) && properties.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;

        IEnumerable<JsonElement> Items(string name) =>
            root.TryGetProperty("Items", out var items) && items.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                : [];

        static string Metadata(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

        var references = new List<string>();
        var projectReferences = new List<string>();
        foreach (var item in Items("ReferencePath"))
        {
            var path = Metadata(item, "Identity");
            var source = Metadata(item, "MSBuildSourceProjectFile");
            if (Metadata(item, "ReferenceSourceTarget") == "ProjectReference" && source.Length > 0)
            {
                projectReferences.Add(Path.GetFullPath(source));
            }

            if (path.Length > 0)
            {
                references.Add(path);   // a project of the system replaces its .dll later (CodeProject)
            }
        }

        var usings = new StringBuilder("// <auto-generated/> The project's implicit usings.\n");
        foreach (var item in Items("Using"))
        {
            var name = Metadata(item, "Identity");
            if (name.Length == 0)
            {
                continue;
            }

            var alias = Metadata(item, "Alias");
            usings.Append(Metadata(item, "Static").Equals("true", StringComparison.OrdinalIgnoreCase)
                ? $"global using static global::{name};\n"
                : alias.Length > 0 ? $"global using {alias} = global::{name};\n" : $"global using global::{name};\n");
        }

        var language = LanguageVersionFacts.TryParse(Property("LangVersion") is { Length: > 0 } lang ? lang : "latest", out var version) ? version : LanguageVersion.Latest;
        var symbols = Property("DefineConstants").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var features = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var feature in Property("Features").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = feature.IndexOf('=', StringComparison.Ordinal);
            features[equals > 0 ? feature[..equals] : feature] = equals > 0 ? feature[(equals + 1)..] : "true";
        }

        var interceptors = string.Join(';', new[] { Property("InterceptorsNamespaces"), Property("InterceptorsPreviewNamespaces") }.Where(v => v.Length > 0));
        if (interceptors.Length > 0)
        {
            features["InterceptorsNamespaces"] = interceptors;
        }

        var parse = new CSharpParseOptions(language, DocumentationMode.Parse, SourceCodeKind.Regular, symbols).WithFeatures(features);

        var noWarn = Property("NoWarn").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Code)
            .Concat(["CS1701", "CS1702"])   // the SDK's defaults (assembly unification)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(code => code, _ => ReportDiagnostic.Suppress, StringComparer.OrdinalIgnoreCase);
        foreach (var code in Property("WarningsAsErrors").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Code))
        {
            noWarn.TryAdd(code, ReportDiagnostic.Error);
        }

        var kind = Property("OutputType").ToLowerInvariant() switch
        {
            "exe" => OutputKind.ConsoleApplication,
            "winexe" => OutputKind.WindowsApplication,
            _ => OutputKind.DynamicallyLinkedLibrary,
        };
        var compilation = new CSharpCompilationOptions(
                kind,
                nullableContextOptions: Property("Nullable").ToLowerInvariant() switch
                {
                    "enable" => NullableContextOptions.Enable,
                    "warnings" => NullableContextOptions.Warnings,
                    "annotations" => NullableContextOptions.Annotations,
                    _ => NullableContextOptions.Disable,
                },
                allowUnsafe: Property("AllowUnsafeBlocks").Equals("true", StringComparison.OrdinalIgnoreCase),
                generalDiagnosticOption: Property("TreatWarningsAsErrors").Equals("true", StringComparison.OrdinalIgnoreCase) ? ReportDiagnostic.Error : ReportDiagnostic.Default,
                specificDiagnosticOptions: noWarn)
            .WithConcurrentBuild(false);

        var assemblyName = Property("AssemblyName") is { Length: > 0 } assembly ? assembly : Path.GetFileNameWithoutExtension(projectFile);
        var analyzers = Items("Analyzer").Select(i => Metadata(i, "FullPath") is { Length: > 0 } full ? full : Metadata(i, "Identity")).Where(p => p.Length > 0).Distinct().ToList();
        return new CodeProjectInfo(projectFile, assemblyName, parse, compilation, references, projectReferences.Distinct(CodeWorkspace.PathComparer).ToList(), analyzers, usings.ToString(), stamp);

        static string Code(string code) => int.TryParse(code, out var number) ? $"CS{number:D4}" : code.ToUpperInvariant();
    }

    /// <summary>The dotnet that runs the Studio (the SDK's), else the one on the PATH.</summary>
    private static string DotnetHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)
            ? host
            : Environment.ProcessPath is { } process && Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? process
                : Stratum.Core.ToolLocator.Find("dotnet");
}

/// <summary>
/// A project as a compilation: its .cs files as they are on disk, plus the text being typed in the editor, plus the
/// output of its source generators ([LoggerMessage], [GeneratedRegex], JSON…), with the projects of the system it
/// references as compilations too.
/// </summary>
public sealed class CodeProject
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IReadOnlyList<CodeProject> referenced;
    private readonly CodeWorkspace owner;
    private readonly Dictionary<string, (DateTime Written, SyntaxTree Tree)> files = new(CodeWorkspace.PathComparer);
    private readonly Dictionary<CodeProject, MetadataReference> projectReferences = [];
    private CodeProjectInfo info;
    private CSharpCompilation? compilation;
    private GeneratorDriver? generators;
    private (string File, string Text, SyntaxTree? Base, SyntaxTree Tree)? typed;
    private Compilation? snapshot;
    private CSharpCompilation? snapshotBase;
    private SyntaxTree? snapshotTree;
    private bool refreshing;

    internal CodeProject(CodeProjectInfo info, IReadOnlyList<CodeProject> referenced, CodeWorkspace owner)
    {
        this.info = info;
        this.referenced = referenced;
        this.owner = owner;
    }

    public CodeProjectInfo Info => info;

    /// <summary>
    /// The compilation now (with the generators' output), and the tree of <paramref name="file"/> in it, made from
    /// <paramref name="text"/> when it's given (what the editor has, saved or not).
    /// </summary>
    public async Task<(Compilation Compilation, SyntaxTree? Tree)> SnapshotAsync(string? file, string? text, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RefreshInfo();
            _ = RefreshFiles();
            _ = await RefreshReferencesAsync(cancellationToken).ConfigureAwait(false);
            file = file is null ? null : Path.GetFullPath(file);

            // What's typed replaces the file on disk (only in this snapshot: the disk stays the truth for the others).
            var current = compilation!;
            SyntaxTree? tree = null;
            if (file is not null && files.TryGetValue(file, out var onDisk))
            {
                tree = onDisk.Tree;
                if (text is not null && !string.Equals(text, onDisk.Tree.GetText(cancellationToken).ToString(), StringComparison.Ordinal))
                {
                    tree = typed is { } last && CodeWorkspace.PathComparer.Equals(last.File, file) && last.Text == text && ReferenceEquals(last.Base, onDisk.Tree)
                        ? last.Tree
                        : onDisk.Tree.WithChangedText(SourceText.From(text, Encoding.UTF8));
                    typed = (file, text, onDisk.Tree, tree);
                    current = current.ReplaceSyntaxTree(onDisk.Tree, tree);
                }
            }
            else if (file is not null && text is not null)
            {
                // A file not on disk yet (or outside the globs): in the snapshot only.
                tree = typed is { Base: null } last && CodeWorkspace.PathComparer.Equals(last.File, file) && last.Text == text
                    ? last.Tree
                    : CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), info.ParseOptions, file, cancellationToken);
                typed = (file, text, null, tree);
                current = current.AddSyntaxTrees(tree);
            }

            // Nothing new since the last time (same disk, same references, same text): the same snapshot.
            if (snapshot is not null && ReferenceEquals(snapshotBase, compilation) && ReferenceEquals(snapshotTree, tree))
            {
                return (snapshot, tree);
            }

            var final = (Compilation)current;
            if (generators is not null)
            {
                generators = generators.RunGeneratorsAndUpdateCompilation(current, out final, out _, cancellationToken);
            }

            (snapshot, snapshotBase, snapshotTree) = (final, compilation, tree);
            return (final, tree);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The compilation as a reference for the projects that use this one (the disk's, with generators).</summary>
    private async Task<Compilation> AsReferenceAsync(CancellationToken cancellationToken) =>
        (await SnapshotAsync(null, null, cancellationToken).ConfigureAwait(false)).Compilation;

    private void RefreshInfo()
    {
        if (refreshing || CodeProjectInfo.StampOf(info.ProjectFile) == info.Stamp)
        {
            return;
        }

        // The .csproj or its restore changed: msbuild in the background; meanwhile, what was known.
        refreshing = true;
        _ = Task.Run(async () =>
        {
            var fresh = await owner.RequeryAsync(info.ProjectFile).ConfigureAwait(false);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (fresh is not null)
                {
                    info = fresh;
                    compilation = null;   // rebuilt with the new references and options
                    generators = null;
                    snapshot = null;
                    typed = null;
                    files.Clear();
                }
            }
            finally
            {
                refreshing = false;
                gate.Release();
            }
        });
    }

    /// <summary>The .cs files of the project now (new, changed and deleted ones). True when anything changed.</summary>
    private bool RefreshFiles()
    {
        var changed = false;
        if (compilation is null)
        {
            compilation = CSharpCompilation.Create(
                info.AssemblyName,
                [CSharpSyntaxTree.ParseText(info.GlobalUsings, info.ParseOptions, Path.Combine(info.Directory, "obj", "Stratum.GlobalUsings.g.cs"))],
                info.References.Where(File.Exists).Select(CodeReferences.Get),
                info.CompilationOptions);
            generators = CodeReferences.Generators(info.Analyzers) is { Length: > 0 } found
                ? CSharpGeneratorDriver.Create(found, parseOptions: info.ParseOptions)
                : null;
            files.Clear();
            projectReferences.Clear();
            changed = true;
        }

        var present = new HashSet<string>(CodeWorkspace.PathComparer);
        foreach (var path in SourceFiles(info.Directory))
        {
            present.Add(path);
            DateTime written;
            try
            {
                written = File.GetLastWriteTimeUtc(path);
            }
            catch (IOException)
            {
                continue;
            }

            if (files.TryGetValue(path, out var known) && known.Written == written)
            {
                continue;
            }

            SourceText source;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                source = SourceText.From(stream, Encoding.UTF8);
            }
            catch (IOException)
            {
                continue;   // being written: next time
            }

            var tree = CSharpSyntaxTree.ParseText(source, info.ParseOptions, path);
            compilation = files.TryGetValue(path, out var old) ? compilation.ReplaceSyntaxTree(old.Tree, tree) : compilation.AddSyntaxTrees(tree);
            files[path] = (written, tree);
            changed = true;
        }

        foreach (var gone in files.Keys.Where(p => !present.Contains(p)).ToList())
        {
            compilation = compilation.RemoveSyntaxTrees(files[gone].Tree);
            files.Remove(gone);
            changed = true;
        }

        return changed;
    }

    /// <summary>The system's projects it references, as their compilations (replacing their .dll). True when any changed.</summary>
    private async Task<bool> RefreshReferencesAsync(CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var project in referenced)
        {
            var reference = (await project.AsReferenceAsync(cancellationToken).ConfigureAwait(false)).ToMetadataReference();
            if (projectReferences.TryGetValue(project, out var old))
            {
                if (old is CompilationReference { Compilation: var before } && reference is CompilationReference { Compilation: var after } && ReferenceEquals(before, after))
                {
                    continue;
                }

                compilation = compilation!.ReplaceReference(old, reference);
            }
            else
            {
                // Its .dll (from the last build, if any) gives way to the compilation.
                var dll = compilation!.References.OfType<PortableExecutableReference>()
                    .FirstOrDefault(r => r.FilePath is { } path && Path.GetFileNameWithoutExtension(path).Equals(project.Info.AssemblyName, StringComparison.OrdinalIgnoreCase));
                compilation = dll is null ? compilation.AddReferences(reference) : compilation.ReplaceReference(dll, reference);
            }

            projectReferences[project] = reference;
            changed = true;
        }

        return changed;
    }

    /// <summary>The project's .cs files as the SDK globs them: all of them but bin/, obj/ and other projects' folders.</summary>
    internal static IEnumerable<string> SourceFiles(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            string[] here;
            string[] below;
            try
            {
                here = Directory.GetFiles(folder, "*.cs");
                below = Directory.GetDirectories(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in here)
            {
                yield return Path.GetFullPath(file);
            }

            foreach (var child in below)
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" or "node_modules" || name.StartsWith('.') || Directory.EnumerateFiles(child, "*.csproj").Any())
                {
                    continue;
                }

                pending.Push(child);
            }
        }
    }
}

/// <summary>The referenced assemblies and source generators, shared by every project (the .NET packs are the same).</summary>
internal static class CodeReferences
{
    private static readonly ConcurrentDictionary<string, (DateTime Written, MetadataReference Reference)> Assemblies = new(CodeWorkspace.PathComparer);
    private static readonly ConcurrentDictionary<string, ImmutableArray<ISourceGenerator>> GeneratorsByPath = new(CodeWorkspace.PathComparer);

    public static MetadataReference Get(string path)
    {
        var written = File.GetLastWriteTimeUtc(path);
        if (Assemblies.TryGetValue(path, out var known) && known.Written == written)
        {
            return known.Reference;
        }

        var reference = MetadataReference.CreateFromFile(path, documentation: XmlDocs.For(path));
        Assemblies[path] = (written, reference);
        return reference;
    }

    /// <summary>The source generators among the analyzers (the analyzers themselves don't run here: the build has them).</summary>
    public static ImmutableArray<ISourceGenerator> Generators(IEnumerable<string> analyzers)
    {
        var result = ImmutableArray.CreateBuilder<ISourceGenerator>();
        foreach (var path in analyzers.Where(File.Exists).Where(MayHaveGenerators))
        {
            result.AddRange(GeneratorsByPath.GetOrAdd(path, Load));
        }

        return result.ToImmutable();
    }

    /// <summary>The SDK's analyzers and code fixes have no generators: not loading them saves time and memory.</summary>
    private static bool MayHaveGenerators(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return !name.EndsWith("Analyzers", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("CodeFixes", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".Fixes", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("CodeStyle", StringComparison.OrdinalIgnoreCase);
    }

    private static ImmutableArray<ISourceGenerator> Load(string path)
    {
        try
        {
            return new AnalyzerFileReference(path, GeneratorLoader.Instance).GetGenerators(LanguageNames.CSharp);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or FileLoadException or ReflectionTypeLoadException or TypeLoadException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>
    /// Loads generators in their own context per folder (each pack brings its own dependencies); Roslyn itself comes
    /// from the Studio (newer than the one they were built against, which they accept).
    /// </summary>
    private sealed class GeneratorLoader : IAnalyzerAssemblyLoader
    {
        public static readonly GeneratorLoader Instance = new();

        private readonly ConcurrentDictionary<string, FolderContext> contexts = new(CodeWorkspace.PathComparer);

        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath) =>
            contexts.GetOrAdd(Path.GetDirectoryName(fullPath)!, folder => new FolderContext(folder)).LoadFromAssemblyPath(fullPath);

        private sealed class FolderContext(string folder) : AssemblyLoadContext("stratum-generators:" + folder)
        {
            protected override Assembly? Load(AssemblyName assemblyName)
            {
                if (assemblyName.Name is null || assemblyName.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
                {
                    return null;   // the Studio's Roslyn
                }

                var candidate = Path.Combine(folder, assemblyName.Name + ".dll");
                return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
            }
        }
    }
}
