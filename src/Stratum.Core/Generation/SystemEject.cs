using System.Text;
using System.Text.RegularExpressions;

namespace Stratum.Core.Generation;

/// <summary>What "stratum eject" did.</summary>
/// <param name="Services">The services, relative to the system.</param>
/// <param name="Libraries">The libraries that are now source code of the system.</param>
/// <param name="Renamed">Generated files that are now ordinary files.</param>
/// <param name="Removed">Stratum's own files, which aren't in the copy (relative).</param>
/// <param name="Mentions">Texts of yours (docs, a README) that still talk about Stratum: nothing breaks, they're to be read.</param>
/// <param name="ToFix">Files that still use the tool, to change by hand (a workflow of yours).</param>
public sealed record EjectResult(string Output, IReadOnlyList<string> Services, IReadOnlyList<string> Libraries, int Renamed,
    IReadOnlyList<string> Removed, IReadOnlyList<string> Mentions, IReadOnlyList<string> ToFix);

/// <summary>
/// "stratum eject" (1.0): the system as an ordinary .NET solution, in another folder. The packages of Stratum become source
/// code in it, the generated files ordinary files, and the models, the CI steps and the notes that need the tool go away.
/// The system isn't touched: if you don't like what you get, delete the folder.
/// </summary>
public static partial class SystemEject
{
    // Not part of the system, or made again when it's built. ".deploy" has passwords: they stay where they are.
    private static readonly string[] Left = ["bin", "obj", "node_modules", "TestResults", ".git", ".vs", ".idea", ".stratum", ".deploy", "aspire-output"];

    private static readonly string[] Texts = [".cs", ".csproj", ".props", ".targets", ".md", ".yml", ".yaml", ".http", ".json", ".sh", ".ts", ".tsx"];

    /// <summary>Copies the system (or the service) of a folder to another one that doesn't exist, without Stratum.</summary>
    public static EjectResult Run(string root, string output)
    {
        var full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var to = Path.GetFullPath(output).TrimEnd(Path.DirectorySeparatorChar);
        var services = SpecChanges.Services(full);
        if (services.Count == 0)
        {
            throw new StratumException($"No hay servicios de Stratum en '{full}'.");
        }

        if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any())
        {
            throw new StratumException($"{to} ya existe y no está vacía: elige otra carpeta.");
        }

        if ((to + Path.DirectorySeparatorChar).StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new StratumException("La copia tiene que ir fuera de la carpeta del sistema.");
        }

        // The libraries go in as this version has them: the generated code has to be of the same one.
        var others = services.Where(s => s.Definition.StratumVersion != StratumInfo.Version).Select(s => $"{Folder(s)} ({s.Definition.StratumVersion})").ToList();
        if (others.Count > 0)
        {
            throw new StratumException($"Antes, pon el sistema en la versión {StratumInfo.Version} (stratum upgrade): {string.Join(", ", others)}.");
        }

        var removed = new List<string>();
        Copy(full, to, string.Empty, removed);

        var libraries = new SortedSet<string>(StringComparer.Ordinal);
        var own = services.Select(s => Path.GetFullPath(Path.Combine(to, s.RelativeDirectory)).TrimEnd(Path.DirectorySeparatorChar)).ToList();
        foreach (var service in own)
        {
            libraries.UnionWith(Libraries(service, Path.Combine(service, "src", "Shared"), Files(service, "*.csproj").ToList()));
            Packages(service);
            Docker(service);
            Solution(service);
            Notes(service);
            Rewrite(Path.Combine(service, "README.md"), text => text.Replace(".g.cs", ".Generated.cs", StringComparison.Ordinal));
        }

        foreach (var solution in Directory.EnumerateFiles(to, "*.slnx").Where(_ => !own.Contains(to)))
        {
            foreach (var service in own)
            {
                AddTo(solution, $"/{Path.GetRelativePath(to, service).Replace('\\', '/')}/Shared/", Path.Combine(service, "src", "Shared"));
            }
        }

        // The gateway and the rest of the system: one copy for all of them, next to them.
        libraries.UnionWith(Libraries(to, Path.Combine(to, "shared"),
            [.. Files(to, "*.csproj").Where(p => !own.Any(s => p.StartsWith(s + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))]));

        foreach (var solution in Directory.EnumerateFiles(to, "*.slnx"))
        {
            AddTo(solution, "/shared/", Path.Combine(to, "shared"));
        }

        var renamed = Rename(to);
        Specs(to);
        foreach (var attributes in Files(to, ".gitattributes"))
        {
            Rewrite(attributes, text => string.Concat(Lines(text).Where(l => !l.StartsWith("*.g.", StringComparison.Ordinal) && !l.Contains("tratum", StringComparison.Ordinal))));
        }

        foreach (var workflow in Files(to, "*.yml").Where(f => f.Replace('\\', '/').Contains("/.github/workflows/", StringComparison.Ordinal)))
        {
            Rewrite(workflow, Workflow);
        }

        var mentions = new List<string>();
        var toFix = new List<string>();
        foreach (var file in Files(to, "*").Where(f => Texts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && !Shared(to, f)))
        {
            var text = File.ReadAllText(file);
            var relative = Path.GetRelativePath(to, file).Replace('\\', '/');
            if (UsesTool().IsMatch(text) || text.Contains("Include=\"StratumKit.", StringComparison.Ordinal))
            {
                toFix.Add(relative);
            }
            else if (file.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && text.Contains("tratum", StringComparison.Ordinal))
            {
                mentions.Add(relative);
            }
        }

        return new(to, [.. services.Select(Folder)], [.. libraries], renamed, removed, mentions, toFix);
    }

    // ---- the copy ----

    private static void Copy(string from, string to, string relative, List<string> removed)
    {
        Directory.CreateDirectory(to);
        foreach (var file in new DirectoryInfo(from).EnumerateFiles())
        {
            var path = relative + file.Name;
            if (file.Name.StartsWith("stratum.", StringComparison.Ordinal) && file.Extension == ".json")   // the models, the rules, the map
            {
                removed.Add(path);
                continue;
            }

            // The one of "stratum new --package-source": a folder with Stratum's packages, that nothing uses now.
            if (file.Name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase) && File.ReadAllText(file.FullName).Contains("Generated by \"stratum new\"", StringComparison.Ordinal))
            {
                removed.Add(path);
                continue;
            }

            file.CopyTo(Path.Combine(to, file.Name));
        }

        foreach (var folder in new DirectoryInfo(from).EnumerateDirectories().Where(d => !Left.Contains(d.Name, StringComparer.OrdinalIgnoreCase) && d.LinkTarget is null))
        {
            Copy(folder.FullName, Path.Combine(to, folder.Name), $"{relative}{folder.Name}/", removed);
        }
    }

    // ---- the packages, as source ----

    // PackageReference StratumKit.X → ProjectReference to its source, which is written in "shared". Returns the libraries.
    private static IReadOnlyCollection<string> Libraries(string root, string shared, IReadOnlyList<string> projects)
    {
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            Rewrite(project, text => Package().Replace(text, m =>
            {
                var library = "Stratum." + m.Groups["name"].Value;
                used.Add(library);
                var path = Path.GetRelativePath(Path.GetDirectoryName(project)!, Path.Combine(shared, library, library + ".csproj")).Replace('/', '\\');
                return $"<ProjectReference Include=\"{path}\" />";
            }));
        }

        if (used.Count == 0)
        {
            return used;
        }

        // With the ones they need.
        var pending = new Queue<string>(used);
        while (pending.TryDequeue(out var library))
        {
            foreach (Match reference in Reference().Matches(Source($"{library}/{library}.csproj")))
            {
                if (used.Add(reference.Groups["name"].Value))
                {
                    pending.Enqueue(reference.Groups["name"].Value);
                }
            }
        }

        var packages = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var library in used)
        {
            foreach (var name in Resources().Where(n => n.StartsWith(library + "/", StringComparison.Ordinal)))
            {
                var file = Path.Combine(shared, name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var text = Source(name);
                if (name.EndsWith(".csproj", StringComparison.Ordinal))
                {
                    packages.UnionWith(ThirdParty().Matches(text).Select(m => m.Groups["name"].Value));
                    text = OnlyStratum().Replace(text, string.Empty);
                    text = Regex.Replace(text, @"[ \t]*<ItemGroup>\s*</ItemGroup>\n?\n?", string.Empty);
                }

                File.WriteAllText(file, text);
            }
        }

        var versions = Source("Directory.Packages.props");
        File.WriteAllText(Path.Combine(shared, "Directory.Packages.props"), $"""
            <Project>
              <!-- What the libraries of this folder need. -->
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
            {string.Join('\n', packages.Select(p => $"    <PackageVersion Include=\"{p}\" Version=\"{Regex.Match(versions, $"Include=\"{Regex.Escape(p)}\" Version=\"([^\"]+)\"").Groups[1].Value}\" />"))}
              </ItemGroup>
            </Project>

            """.ReplaceLineEndings("\n"));
        File.WriteAllText(Path.Combine(shared, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <LangVersion>latest</LangVersion>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <InvariantGlobalization>true</InvariantGlobalization>
              </PropertyGroup>
            </Project>

            """.ReplaceLineEndings("\n"));
        File.WriteAllText(Path.Combine(shared, ".editorconfig"), "# These libraries keep their own style.\nroot = true\n");
        File.WriteAllText(Path.Combine(shared, "LICENSE"), Source("LICENSE"));
        File.WriteAllText(Path.Combine(shared, "README.md"), $"""
            # Shared code

            What the services have in common: {string.Join(", ", used)}. It came from the packages of Stratum {StratumInfo.Version}
            (MIT license, in this folder) when the system stopped using it. It's yours: change it, rename it or remove what you don't need.

            """.ReplaceLineEndings("\n"));
        return used;
    }

    private static void Packages(string service) => Rewrite(Path.Combine(service, "Directory.Packages.props"), text =>
    {
        text = StratumVersions().Replace(text, string.Empty);
        text = Regex.Replace(text, @"[ \t]*<!--(?:(?!-->)[\s\S])*Stratum platform packages(?:(?!-->)[\s\S])*-->[ \t]*\r?\n", string.Empty);
        return Regex.Replace(text, @"[ \t]*<ItemGroup>\s*</ItemGroup>[ \t]*\r?\n", string.Empty);
    });

    // The restore step only copies the projects: it needs the libraries' too.
    private static void Docker(string service)
    {
        if (Directory.Exists(Path.Combine(service, "src", "Shared")))
        {
            Rewrite(Path.Combine(service, "Dockerfile"), text =>
                text.Contains("src/Shared/", StringComparison.Ordinal) ? text : new Regex(@"^COPY src/\S+\.csproj ", RegexOptions.Multiline).Replace(text, m => "COPY src/Shared/ src/Shared/\n" + m.Value, 1));
        }
    }

    private static void Solution(string service)
    {
        foreach (var solution in Directory.EnumerateFiles(service, "*.slnx"))
        {
            AddTo(solution, "/src/Shared/", Path.Combine(service, "src", "Shared"));
        }
    }

    // Each service has its copy, with the same names: in a solution they need folders of their own.
    private static void AddTo(string solution, string folder, string shared)
    {
        if (Directory.Exists(shared))
        {
            var projects = string.Concat(Files(shared, "*.csproj").Select(p => $"    <Project Path=\"{Path.GetRelativePath(Path.GetDirectoryName(solution)!, p).Replace('\\', '/')}\" />\n"));
            Rewrite(solution, text => text.Replace("</Solution>", $"  <Folder Name=\"{folder}\">\n{projects}  </Folder>\n</Solution>", StringComparison.Ordinal));
        }
    }

    // AGENTS.md: the conventions of the code stay; how to work with Stratum, not.
    private static void Notes(string service) => Rewrite(Path.Combine(service, "AGENTS.md"), text =>
    {
        var architecture = text.IndexOf("## Architecture", StringComparison.Ordinal);
        if (architecture < 0)
        {
            return text;
        }

        var title = text.Split('\n')[0].TrimEnd('\r');
        return $"{title}\n\nRead this before changing code. Every file is yours to edit; `src/Shared` is the code the services have in common.\n\n"
               + text[architecture..].Replace("don't edit the `.g.cs`:", "adjust the sample:", StringComparison.Ordinal);
    });

    // ---- the generated code, as ordinary files ----

    // Booking.g.cs → Booking.Generated.cs: next to Booking.cs, its other half. (The compiler keeps treating it as generated: the
    // style rules of the service don't stop the build on day one.)
    private static int Rename(string root)
    {
        var count = 0;
        foreach (var file in Files(root, "*.cs").ToList())
        {
            var generated = file.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase);
            Rewrite(file, text =>
            {
                if (generated)
                {
                    text = Hash().Replace(text, string.Empty);
                    text = Header().Replace(text, "// Written by Stratum until this system stopped using it. Now it's an ordinary file: edit it.\n", 1);
                }

                return Shared(root, file) ? text : text.Replace(".g.cs", ".Generated.cs", StringComparison.Ordinal);
            });
            if (generated)
            {
                File.Move(file, file[..^".g.cs".Length] + ".Generated.cs");
                count++;
            }
        }

        return count;
    }

    // docs/especificacion.g.md → especificacion.md, and the links to it.
    private static void Specs(string root)
    {
        foreach (var file in Files(root, "*.md").ToList())
        {
            Rewrite(file, text => SpecNote().Replace(text, "> Escrita por Stratum mientras el sistema lo usaba. Desde entonces es tuya: mantenla o bórrala.\n", 1)
                .Replace(".g.md", ".md", StringComparison.Ordinal));
            if (file.EndsWith(".g.md", StringComparison.Ordinal) && !File.Exists(file[..^".g.md".Length] + ".md"))
            {
                File.Move(file, file[..^".g.md".Length] + ".md");
            }
        }
    }

    // ---- the CI, without the steps that need the tool ----

    /// <summary>A workflow without the steps that run Stratum, nor the jobs that only existed for them.</summary>
    internal static string Workflow(string text)
    {
        if (!text.Contains("tratum", StringComparison.Ordinal))
        {
            return text;
        }

        text = Regex.Replace(text, @"^ +with:\r?\n +fetch-depth: 0 +# the base branch, to compare[^\n]*\n", string.Empty, RegexOptions.Multiline);
        var lines = Lines(text).Where(l => !l.StartsWith("# Generado por Stratum", StringComparison.Ordinal)).ToList();
        var jobs = lines.FindIndex(l => l.StartsWith("jobs:", StringComparison.Ordinal));
        if (jobs < 0)
        {
            return string.Concat(lines);
        }

        var result = new StringBuilder(string.Concat(lines.Take(jobs + 1)));
        foreach (var job in Blocks(lines.Skip(jobs + 1).ToList(), 2, _ => true))
        {
            var steps = job.FindIndex(l => l.TrimEnd() == "    steps:");
            if (steps < 0)
            {
                result.Append(string.Concat(job));
                continue;
            }

            var all = Blocks(job.Skip(steps + 1).ToList(), 6, l => l.StartsWith("      - ", StringComparison.Ordinal));
            var kept = all.Where(s => !UsesTool().IsMatch(string.Concat(s))).ToList();
            if (kept.Count < all.Count && kept.All(s => s.Any(l => PrepareStep().IsMatch(l))))
            {
                continue;   // it only had Stratum's
            }

            result.Append(string.Concat(job.Take(steps + 1))).Append(string.Concat(kept.SelectMany(s => s)));
        }

        return result.ToString().TrimEnd() + "\n";
    }

    // Blocks that start at an indentation, each with the comments above it.
    private static List<List<string>> Blocks(List<string> lines, int indent, Func<string, bool> starts)
    {
        var blocks = new List<List<string>>();
        var above = new List<string>();
        foreach (var line in lines)
        {
            var at = line.Length - line.TrimStart(' ').Length;
            var blank = line.Trim().Length == 0;
            if (!blank && at == indent && line[at] == '#')
            {
                above.Add(line);
            }
            else if (!blank && at == indent && starts(line))
            {
                blocks.Add([.. above, line]);
                above.Clear();
            }
            else if (blocks.Count > 0 && above.Count == 0)
            {
                blocks[^1].Add(line);
            }
            else
            {
                above.Add(line);
            }
        }

        if (above.Count > 0 && blocks.Count > 0)
        {
            blocks[^1].AddRange(above);
        }

        return blocks;
    }

    // ---- helpers ----

    private static string Folder(AspireService service) => service.RelativeDirectory.Replace('\\', '/').TrimEnd('/');

    private static bool Shared(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/') is var path
        && (path.StartsWith("shared/", StringComparison.Ordinal) || path.Contains("src/Shared/", StringComparison.Ordinal));

    private static IEnumerable<string> Files(string root, string pattern) =>
        Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None }).Order(StringComparer.Ordinal);

    private static IEnumerable<string> Lines(string text)
    {
        var at = 0;
        while (at < text.Length)
        {
            var end = text.IndexOf('\n', at) is >= 0 and var newline ? newline + 1 : text.Length;
            yield return text[at..end];
            at = end;
        }
    }

    // Keeping how the file is written (its line endings and its byte order mark), and only if it changes.
    private static void Rewrite(string file, Func<string, string> change)
    {
        if (!File.Exists(file))
        {
            return;
        }

        var text = File.ReadAllText(file);
        var changed = change(text);
        if (changed != text)
        {
            if (text.Contains("\r\n", StringComparison.Ordinal))
            {
                changed = changed.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            }

            var mark = File.ReadAllBytes(file) is [0xEF, 0xBB, 0xBF, ..];
            File.WriteAllText(file, changed, new UTF8Encoding(mark));
        }
    }

    private static IEnumerable<string> Resources() =>
        typeof(SystemEject).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("shared/", StringComparison.Ordinal)).Select(n => n["shared/".Length..]).Order(StringComparer.Ordinal);

    private static string Source(string name)
    {
        using var stream = typeof(SystemEject).Assembly.GetManifestResourceStream("shared/" + name)
            ?? throw new StratumException($"Esta versión de Stratum no lleva dentro {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    [GeneratedRegex(@"<PackageReference\s+Include=""StratumKit\.(?<name>[\w.]+)""(?:\s+Version=""[^""]*"")?\s*/>")]
    private static partial Regex Package();

    [GeneratedRegex(@"<ProjectReference Include=""\.\.\\(?<name>[\w.]+)\\")]
    private static partial Regex Reference();

    [GeneratedRegex(@"<PackageReference Include=""(?<name>[\w.]+)""")]
    private static partial Regex ThirdParty();

    // What only makes sense in Stratum's repository.
    [GeneratedRegex(@"[ \t]*(?:<IsPackable>.*</IsPackable>|<Description>.*</Description>|<InternalsVisibleTo Include=""[\w.]+\.Tests"" />)[ \t]*\n")]
    private static partial Regex OnlyStratum();

    [GeneratedRegex(@"[ \t]*<PackageVersion Include=""StratumKit\.[^\n]*\n")]
    private static partial Regex StratumVersions();

    [GeneratedRegex(@"^// stratum-hash: \w+[ \t]*\r?\n?", RegexOptions.Multiline)]
    private static partial Regex Hash();

    [GeneratedRegex(@"^> Generada por Stratum a partir de[^\n]*\n(?:> [^\n]*\n)*", RegexOptions.Multiline)]
    private static partial Regex SpecNote();

    [GeneratedRegex(@"^// <auto-generated>[\s\S]*?// </auto-generated>[ \t]*\r?\n", RegexOptions.Multiline)]
    private static partial Regex Header();

    [GeneratedRegex(@"StratumKit\.Cli|stratum/stratum\b|dotnet tool \w+ .*[Ss]tratum")]
    private static partial Regex UsesTool();

    [GeneratedRegex(@"uses: actions/(?:checkout|setup-dotnet)@")]
    private static partial Regex PrepareStep();
}
