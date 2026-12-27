using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Stratum.Core;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>A .csproj of a system Stratum didn't make: what it says, and its code. Nothing is built, restored or run.</summary>
internal sealed class SourceProject
{
    public required string File { get; init; }

    /// <summary>Relative to the system, with /.</summary>
    public required string Path { get; init; }

    public required string Name { get; init; }

    public required string Sdk { get; init; }

    public string? Framework { get; init; }

    public bool Runs { get; init; }

    public bool ImplicitUsings { get; init; }

    /// <summary>Its code says what may be null (nullable reference types).</summary>
    public bool Nullable { get; init; }

    public IReadOnlySet<string> Packages { get; init; } = new HashSet<string>();

    public IReadOnlyList<string> References { get; set; } = [];

    public IReadOnlyList<string> Usings { get; init; } = [];

    /// <summary>The ones a Directory.Build.props gives to every project: it may not use them.</summary>
    public IReadOnlySet<string> Around { get; init; } = new HashSet<string>();

    /// <summary>What it references is said in a Directory.Build.* with conditions: it's found by what its code uses.</summary>
    public bool Told { get; init; }

    /// <summary>Why it isn't read (tests, a mobile app…); null when it is.</summary>
    public (string Es, string En)? LeftOut { get; init; }

    public bool AppHost { get; init; }

    /// <summary>Views or components: pages for people.</summary>
    public int Pages { get; init; }

    public IReadOnlyList<SyntaxTree> Trees { get; set; } = [];

    public CSharpCompilation Compilation { get; set; } = null!;

    public int Lines { get; set; }

    public bool Uses(params string[] packages) => packages.Any(p => Packages.Any(x => x.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// The code of a whole system, as the compiler sees it without its packages (they aren't restored): the types of the system
/// itself and of .NET are known; the ones of a package, only by their name. That's enough, and it works on a system that
/// doesn't build here, or whose packages are private.
/// </summary>
internal sealed class SystemSources
{
    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git", ".vs", "TestResults", "wwwroot", "dist"];

    private static readonly Lazy<IReadOnlyList<MetadataReference>> Framework = new(() =>
        [.. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty).Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(f => System.IO.Path.GetFileName(f) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal)
                        || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) || name is "mscorlib.dll" or "netstandard.dll" or "System.dll"))
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f))]);

    private static readonly CSharpParseOptions Language = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private readonly Dictionary<SyntaxTree, SourceProject> owners = [];

    // Asking the same one again reuses what it already worked out.
    private readonly Dictionary<SyntaxTree, SemanticModel> models = [];

    public required string Root { get; init; }

    public IReadOnlyList<SourceProject> Projects { get; private set; } = [];

    /// <summary>Code of the system that isn't in the folder: submodules not downloaded, references to projects that don't exist.</summary>
    public IReadOnlyList<MissingCode> Missing { get; private set; } = [];

    /// <summary>The projects whose code is read.</summary>
    public IEnumerable<SourceProject> Read => Projects.Where(p => p.LeftOut is null);

    public SourceProject Owner(SyntaxNode node) => owners[node.SyntaxTree];

    public SemanticModel Model(SyntaxNode node) =>
        models.TryGetValue(node.SyntaxTree, out var model) ? model : models[node.SyntaxTree] = Owner(node).Compilation.GetSemanticModel(node.SyntaxTree);

    public SourcePlace Place(SyntaxNode node) => Place(node.GetLocation());

    public SourcePlace Place(Location location) =>
        new(System.IO.Path.GetRelativePath(Root, location.SourceTree?.FilePath ?? Root).Replace('\\', '/'), location.GetLineSpan().StartLinePosition.Line + 1);

    public static SystemSources Load(string root, CancellationToken cancellationToken = default)
    {
        root = System.IO.Path.GetFullPath(root);
        if (!Directory.Exists(root))
        {
            throw new StratumException($"No existe la carpeta '{root}'.");
        }

        var files = Files(root, "*.csproj").ToList();
        if (files.Count == 0)
        {
            throw new StratumException($"No hay ningún proyecto de C# (.csproj) en '{root}'.");
        }

        var sources = new SystemSources { Root = root };
        sources.Projects = [.. files.Select(f => Project(root, f)).OfType<SourceProject>().OrderBy(p => p.Path, StringComparer.Ordinal)];
        sources.Missing = [.. Submodules(root), .. sources.Read.SelectMany(p => p.References.Where(r => !System.IO.File.Exists(r))).Select(r => System.IO.Path.GetRelativePath(root, r).Replace('\\', '/')).Distinct()
            .Order(StringComparer.Ordinal).Select(r => new MissingCode(r, "un proyecto lo referencia y no está", "a project references it and it isn't there"))];
        var folders = sources.Projects.Select(p => (Folder: System.IO.Path.GetDirectoryName(p.File)! + System.IO.Path.DirectorySeparatorChar, Project: p)).OrderByDescending(p => p.Folder.Length).ToList();
        foreach (var project in sources.Read)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = System.IO.Path.GetDirectoryName(project.File)!;
            var trees = new List<SyntaxTree>();
            foreach (var file in Files(folder, "*.cs"))
            {
                // A project inside another's folder has its own code; what a tool made says nothing new.
                if (folders.First(f => file.StartsWith(f.Folder, StringComparison.Ordinal)).Project != project
                    || file.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) || file.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using var stream = System.IO.File.OpenRead(file);
                    var text = SourceText.From(stream);
                    trees.Add(CSharpSyntaxTree.ParseText(text, Language, file, cancellationToken));
                    project.Lines += text.Lines.Count;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException or InvalidDataException)
                {
                    // Not a text: nothing to read in it.
                }
            }

            project.Trees = trees;
            foreach (var tree in trees)
            {
                sources.owners[tree] = project;
            }
        }

        sources.Untold();
        sources.Compile();
        return sources;
    }

    /// <summary>The projects <paramref name="project"/> is made of: itself and the ones it references, however far.</summary>
    public IReadOnlyList<SourceProject> Closure(SourceProject project)
    {
        var seen = new List<SourceProject>();
        void Add(SourceProject p)
        {
            if (seen.Contains(p))
            {
                return;
            }

            seen.Add(p);
            foreach (var reference in p.References)
            {
                if (Projects.FirstOrDefault(x => Same(x.File, reference)) is { } found)
                {
                    Add(found);
                }
            }
        }

        Add(project);
        return seen;
    }

    /// <summary>For the ones whose references aren't in their .csproj: the projects that declare the namespaces they use.</summary>
    private void Untold()
    {
        var pending = Read.Where(p => p.Told).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        static IEnumerable<string> Declared(SourceProject project) => project.Trees.SelectMany(t => t.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .OfType<BaseNamespaceDeclarationSyntax>().Where(n => n.Members.Any(m => m is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)).Select(n => n.Name.ToString())).Distinct();
        var from = Read.SelectMany(p => Declared(p).Select(n => (Namespace: n, Project: p))).ToLookup(n => n.Namespace, n => n.Project, StringComparer.Ordinal);
        foreach (var project in pending)
        {
            var used = project.Trees.SelectMany(t => t.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().Select(u => u.Name?.ToString())).OfType<string>().Concat(project.Usings).Distinct();
            project.References = [.. project.References.Concat(used.SelectMany(u => from[u]).Where(p => p != project).Select(p => p.File)).Distinct()];
        }
    }

    private void Compile()
    {
        var done = new Dictionary<SourceProject, CSharpCompilation>();
        CSharpCompilation Of(SourceProject project, HashSet<SourceProject> open)
        {
            if (done.TryGetValue(project, out var ready))
            {
                return ready;
            }

            open.Add(project);
            var references = Closure(project).Skip(1).Where(p => p.LeftOut is null && !open.Contains(p))
                .Select(p => Of(p, open).ToMetadataReference()).Cast<MetadataReference>().ToList();
            open.Remove(project);
            var trees = project.Trees.ToList();
            var usings = project.Usings.Concat(project.ImplicitUsings ? Implicit(project.Sdk) : []).Distinct().ToList();
            if (usings.Count > 0)
            {
                trees.Add(CSharpSyntaxTree.ParseText(string.Concat(usings.Select(u => $"global using {u};\n")), Language));
            }

            return done[project] = CSharpCompilation.Create(project.Name, trees, [.. Framework.Value, .. references],
                new CSharpCompilationOptions(project.Runs ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: project.Nullable ? NullableContextOptions.Enable : NullableContextOptions.Disable));
        }

        foreach (var project in Read)
        {
            project.Compilation = Of(project, []);
        }
    }

    private static SourceProject? Project(string root, string file)
    {
        XElement xml;
        try
        {
            xml = XElement.Load(file);
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        IEnumerable<XElement> All(string name) => xml.Descendants().Where(e => e.Name.LocalName == name);
        string? Value(string name) => All(name).Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0);
        var folder = System.IO.Path.GetDirectoryName(file)!;
        var name = System.IO.Path.GetFileNameWithoutExtension(file);
        var sdk = xml.Attribute("Sdk")?.Value ?? All("Sdk").Select(e => e.Attribute("Name")?.Value).FirstOrDefault(v => v is not null) ?? string.Empty;
        var packages = All("PackageReference").Select(e => (e.Attribute("Include") ?? e.Attribute("Update"))?.Value).OfType<string>()
            .Concat(All("Reference").Select(e => e.Attribute("Include")?.Value.Split(',')[0]).OfType<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var old = System.IO.Path.Combine(folder, "packages.config");
        if (System.IO.File.Exists(old))
        {
            try
            {
                packages.UnionWith(XElement.Load(old).Elements().Select(e => e.Attribute("id")?.Value).OfType<string>());
            }
            catch (System.Xml.XmlException)
            {
                // What it uses stays unknown.
            }
        }

        var around = Around(root, folder);
        string? Inherited(string property) => around.SelectMany(a => a.Descendants()).FirstOrDefault(e => e.Name.LocalName == property)?.Value.Trim();
        var framework = Value("TargetFramework") ?? Value("TargetFrameworks") ?? Value("TargetFrameworkVersion") ?? Inherited("TargetFramework");
        if (framework?.StartsWith("$(", StringComparison.Ordinal) == true)
        {
            framework = Inherited(framework[2..].TrimEnd(')'));
        }

        var isAppHost = sdk.Contains("Aspire.AppHost", StringComparison.OrdinalIgnoreCase) || Value("IsAspireHost") == "true" || All("Sdk").Any(e => e.Attribute("Name")?.Value.Contains("Aspire.AppHost", StringComparison.Ordinal) == true)
            || packages.Contains("Aspire.Hosting.AppHost");
        var webGuid = Value("ProjectTypeGuids")?.Contains("349c5851-65df-11da-9384-00065b846f21", StringComparison.OrdinalIgnoreCase) == true;
        var runs = !isAppHost && (sdk.StartsWith("Microsoft.NET.Sdk.Web", StringComparison.Ordinal) || sdk.StartsWith("Microsoft.NET.Sdk.Worker", StringComparison.Ordinal)
                                  || sdk.StartsWith("Microsoft.NET.Sdk.Functions", StringComparison.Ordinal) || Value("AzureFunctionsVersion") is not null || webGuid
                                  || (Value("OutputType") ?? string.Empty).Equals("Exe", StringComparison.OrdinalIgnoreCase));
        var tests = Value("IsTestProject") == "true" || packages.Any(p => p.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase) || p.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
                                                                         || p.StartsWith("nunit", StringComparison.OrdinalIgnoreCase) || p.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase))
                    || name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase);
        var devices = Value("UseMaui") == "true" || Value("UseWPF") == "true" || Value("UseWindowsForms") == "true" || Value("TargetPlatformIdentifier") is not null
                      || packages.Any(p => p.StartsWith("Xamarin.", StringComparison.OrdinalIgnoreCase)) || sdk.StartsWith("MSBuild.Sdk.Extras", StringComparison.Ordinal);
        var samples = System.IO.Path.GetRelativePath(root, file).Split('/', '\\').SkipLast(1).Any(f => f.Equals("samples", StringComparison.OrdinalIgnoreCase));
        return new SourceProject
        {
            File = System.IO.Path.GetFullPath(file),
            Path = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/'),
            Name = name,
            Sdk = sdk,
            Framework = framework,
            Runs = runs,
            AppHost = isAppHost,
            Nullable = (Value("Nullable") ?? Inherited("Nullable")) is "enable" or "annotations",
            ImplicitUsings = (Value("ImplicitUsings") ?? Inherited("ImplicitUsings")) is "enable" or "true",
            Packages = packages,
            Around = around.SelectMany(a => a.Descendants()).Where(e => e.Name.LocalName == "PackageReference").Select(e => e.Attribute("Include")?.Value).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase),
            Told = around.SelectMany(a => a.Descendants()).Any(e => e.Name.LocalName == "ProjectReference"),
            References = [.. All("ProjectReference").Select(e => e.Attribute("Include")?.Value).OfType<string>().SelectMany(r => References(folder, r)).Where(r => !Same(r, System.IO.Path.GetFullPath(file)))],
            Usings = [.. All("Using").Where(e => e.Attribute("Include") is not null).Select(e =>
                (e.Attribute("Static")?.Value == "true" ? "static " : string.Empty) + (e.Attribute("Alias") is { } alias ? alias.Value + " = " : string.Empty) + e.Attribute("Include")!.Value)],
            Pages = Files(folder, "*.cshtml").Concat(Files(folder, "*.razor")).Concat(Files(folder, "*.aspx")).Take(50).Count(),
            LeftOut = tests ? ("tests", "tests") : devices ? ("aplicación de escritorio o de móvil", "a desktop or mobile app") : samples ? ("ejemplo", "a sample") : null,
        };
    }

    // Parts of the system in another repository that git hasn't brought.
    private static IEnumerable<MissingCode> Submodules(string root)
    {
        var file = System.IO.Path.Combine(root, ".gitmodules");
        return !System.IO.File.Exists(file) ? [] : System.IO.File.ReadLines(file).Select(l => l.Split('=', 2)).Where(l => l.Length == 2 && l[0].Trim() == "path").Select(l => l[1].Trim())
            .Where(p => System.IO.Path.Combine(root, p) is var folder && (!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any()))
            .Select(p => new MissingCode(p, "es otro repositorio (submódulo) y está vacío. Tráelo con «git submodule update --init» y vuelve a leer", "it's another repository (a submodule) and it's empty. Bring it with 'git submodule update --init' and read again"));
    }

    // What the Directory.Build.* of the folders above say for every project: the nearest one of each (MSBuild stops there).
    private static List<XElement> Around(string root, string folder)
    {
        var found = new List<XElement>();
        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
        {
            for (var at = new DirectoryInfo(folder); at is not null && at.FullName.StartsWith(root, StringComparison.Ordinal); at = at.Parent)
            {
                var file = System.IO.Path.Combine(at.FullName, name);
                if (!System.IO.File.Exists(file))
                {
                    continue;
                }

                try
                {
                    var xml = XElement.Load(file);
                    found.Add(xml);
                    if (!xml.Descendants().Any(e => e.Name.LocalName == "Import"))
                    {
                        break;
                    }
                }
                catch (System.Xml.XmlException)
                {
                    break;
                }
            }
        }

        return found;
    }

    // ..\BuildingBlocks\src\**\*.csproj: all of them.
    private static IEnumerable<string> References(string folder, string reference)
    {
        reference = reference.Replace('\\', System.IO.Path.DirectorySeparatorChar);
        var star = reference.IndexOf('*', StringComparison.Ordinal);
        if (star < 0)
        {
            return reference.Contains("$(", StringComparison.Ordinal) ? [] : [System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, reference))];
        }

        var from = System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, reference[..(reference.LastIndexOf(System.IO.Path.DirectorySeparatorChar, star) + 1)]));
        return Directory.Exists(from) ? Files(from, "*.csproj").Select(System.IO.Path.GetFullPath) : [];
    }

    private static IEnumerable<string> Implicit(string sdk)
    {
        string[] common = ["System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks"];
        string[] web = ["System.Net.Http.Json", "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Http", "Microsoft.AspNetCore.Routing",
            "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging"];
        string[] worker = ["Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging"];
        return sdk.StartsWith("Microsoft.NET.Sdk.Web", StringComparison.Ordinal) ? common.Concat(web) : sdk.StartsWith("Microsoft.NET.Sdk.Worker", StringComparison.Ordinal) ? common.Concat(worker) : common;
    }

    /// <summary>The files of a folder, without what is built, downloaded or not the system's (and without following links).</summary>
    internal static IEnumerable<string> Files(string folder, string pattern)
    {
        var pending = new Stack<string>([folder]);
        while (pending.Count > 0)
        {
            var at = pending.Pop();
            string[] files, folders;
            try
            {
                files = Directory.GetFiles(at, pattern);
                folders = Directory.GetDirectories(at);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files.Order(StringComparer.Ordinal))
            {
                yield return file;
            }

            foreach (var next in folders.OrderDescending(StringComparer.Ordinal))
            {
                if (!SkippedFolders.Contains(System.IO.Path.GetFileName(next), StringComparer.OrdinalIgnoreCase) && new DirectoryInfo(next).LinkTarget is null)
                {
                    pending.Push(next);
                }
            }
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
