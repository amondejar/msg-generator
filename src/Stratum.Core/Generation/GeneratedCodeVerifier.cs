using Stratum.Core.Templating;

namespace Stratum.Core.Generation;

/// <summary>A generated file that isn't what the model generates (or a model that can't generate).</summary>
public sealed record VerifyIssue(string Path, string Problem);

/// <summary>What "stratum verify" found in a service, or in the system's own generated code (AppHost, gateway, backoffice).</summary>
public sealed record Verification(string Name, string Directory, IReadOnlyList<VerifyIssue> Issues, string? VersionNote = null)
{
    public bool Ok => Issues.Count == 0;
}

/// <summary>
/// "stratum verify": the generated code in the repository is exactly what the models (stratum.json) generate. It
/// fails when someone edited a *.g.cs by hand (it would be lost on the next change), changed a stratum.json without
/// regenerating, or left generated files of something the model no longer has. Nothing is written: it's for the pull
/// requests' CI (with the Stratum version of the service, stratumVersion) and before a commit.
/// </summary>
public static class GeneratedCodeVerifier
{
    private static readonly string[] SystemSuffixes = [".AppHost", ".Gateway", ".Backoffice"];

    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git", ".vs", "wwwroot", "dist" };

    /// <summary>A service (its folder has stratum.json) or a system (every service under it, and its AppHost).</summary>
    public static IReadOnlyList<Verification> Verify(string path)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(Path.Combine(full, ServiceGenerator.DefinitionFileName)))
        {
            return [VerifyService(full, Path.GetFileName(full))];
        }

        var skipped = new List<string>();
        var services = AspireGenerator.Discover(full, skipped: skipped);
        if (services.Count == 0)
        {
            throw new StratumException($"No hay servicios de Stratum en '{full}' (ni {ServiceGenerator.DefinitionFileName} ni servicios debajo).");
        }

        var results = services.Select(s => VerifyService(Path.Combine(full, s.RelativeDirectory), s.RelativeDirectory.TrimEnd('/', '\\'))).ToList();
        results.AddRange(skipped.Select(s => new Verification(s, Path.Combine(full, s), [new VerifyIssue(ServiceGenerator.DefinitionFileName, "no se puede leer")])));
        if (Directory.EnumerateDirectories(full, "*.AppHost").Any())
        {
            results.Add(VerifySystem(full));
        }

        return results;
    }

    public static Verification VerifyService(string directory, string name)
    {
        Model.ServiceDefinition definition;
        try
        {
            definition = ServicePlanner.Load(directory);
            ModelRules.Validate(definition);
        }
        catch (Exception ex) when (ex is StratumException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            return new Verification(name, directory, [new VerifyIssue(ServiceGenerator.DefinitionFileName, "el modelo no es válido: " + ex.Message)]);
        }

        if (definition.StratumVersion != StratumInfo.Version)
        {
            // Another version generates other code: comparing would only show the differences of the templates.
            return new Verification(name, directory,
                [new VerifyIssue(ServiceGenerator.DefinitionFileName,
                    $"generado con Stratum {definition.StratumVersion} y este es {StratumInfo.Version}: verifica con esa versión " +
                    $"(dotnet tool update --global StratumKit.Cli --version {definition.StratumVersion}) o actualiza el servicio (stratum upgrade)")],
                $"Stratum {definition.StratumVersion}");
        }

        var files = ServiceGenerator.Generate(definition, new GenerationOptions { Team = TeamTemplates.Find(directory) })
            .Where(f => f.Path.EndsWith(".g.cs", StringComparison.Ordinal))
            .ToDictionary(f => f.Path, f => f.Content, StringComparer.Ordinal);
        var issues = new List<VerifyIssue>();
        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var file = Path.Combine(directory, path);
            if (!File.Exists(file))
            {
                issues.Add(new VerifyIssue(path, "falta: el modelo lo genera"));
            }
            else if (File.ReadAllText(file) is var disk && !ServicePlanner.Same(disk, content))
            {
                issues.Add(new VerifyIssue(path, GeneratedFileHash.IsHandEdited(disk)
                    ? "editado a mano: el próximo cambio lo pisa; lleva ese código a la clase partial (o al modelo)"
                    : "no corresponde al modelo: alguien cambió stratum.json sin regenerar"));
            }
        }

        foreach (var path in GeneratedFiles(directory, ".g.cs").Where(p => !files.ContainsKey(p)))
        {
            if (File.ReadAllText(Path.Combine(directory, path)).Contains("// stratum-hash: ", StringComparison.Ordinal))
            {
                issues.Add(new VerifyIssue(path, "sobra: el modelo ya no lo genera"));
            }
        }

        return new Verification(name, directory, issues);
    }

    /// <summary>
    /// The system's generated code (StratumServices.g.cs, the gateway's and the backoffice's *.g.*): "stratum aspire"
    /// over a copy of the system, compared with the real one.
    /// </summary>
    public static Verification VerifySystem(string root)
    {
        var appHost = Directory.EnumerateDirectories(root, "*.AppHost").Select(Path.GetFileName).OfType<string>().First();
        var name = appHost[..^".AppHost".Length];
        var copy = Path.Combine(Path.GetTempPath(), "stratum-verify-" + Guid.NewGuid().ToString("N"));
        try
        {
            Copy(root, copy);
            AspireGenerator.Generate(copy, name, AspireGenerator.Discover(copy), runLienzo: false);
            var issues = new List<VerifyIssue>();
            var expected = SystemSuffixes.SelectMany(s => Directory.EnumerateDirectories(copy, "*" + s))
                .SelectMany(d => GeneratedFiles(copy, d, ".g.")).ToHashSet(StringComparer.Ordinal);
            if (WebGenerator.Enabled(copy, name))
            {
                expected.Add(WebGenerator.DataFile(name));   // what the web's pages are designed with; their code is Lienzo's
            }

            foreach (var path in expected.Order(StringComparer.Ordinal))
            {
                var real = Path.Combine(root, path);
                var content = File.ReadAllText(Path.Combine(copy, path));
                if (!File.Exists(real))
                {
                    issues.Add(new VerifyIssue(path, "falta: stratum aspire lo genera"));
                }
                else if (!ServicePlanner.Same(File.ReadAllText(real), content))
                {
                    issues.Add(new VerifyIssue(path, GeneratedFileHash.IsHandEdited(File.ReadAllText(real))
                        ? "editado a mano: stratum aspire lo pisa"
                        : "no corresponde a los servicios: falta ejecutar stratum aspire"));
                }
            }

            foreach (var path in SystemSuffixes.SelectMany(s => Directory.EnumerateDirectories(root, "*" + s))
                         .SelectMany(d => GeneratedFiles(root, d, ".g.")).Where(p => !expected.Contains(p)))
            {
                issues.Add(new VerifyIssue(path, "sobra: stratum aspire ya no lo genera"));
            }

            return new Verification($"{name} (AppHost, gateway, backoffice, web)", root, issues);
        }
        catch (StratumException ex)
        {
            return new Verification($"{name} (AppHost, gateway, backoffice, web)", root, [new VerifyIssue(appHost, "stratum aspire falla: " + ex.Message)]);
        }
        finally
        {
            try
            {
                Directory.Delete(copy, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>"stratum verify --fix": regenerates what doesn't match (the services, then the system). Hand edits are lost.</summary>
    public static IReadOnlyList<string> Fix(IReadOnlyList<Verification> verifications)
    {
        ArgumentNullException.ThrowIfNull(verifications);
        var done = new List<string>();
        foreach (var verification in verifications.Where(v => !v.Ok && v.VersionNote is null && File.Exists(Path.Combine(v.Directory, ServiceGenerator.DefinitionFileName))))
        {
            var definition = ServicePlanner.Load(verification.Directory);
            var plan = ServicePlanner.Plan(verification.Directory, definition, definition, new GenerationOptions { Team = TeamTemplates.Find(verification.Directory) });
            plan.Apply();
            foreach (var issue in verification.Issues.Where(i => i.Problem.StartsWith("sobra", StringComparison.Ordinal)))
            {
                File.Delete(Path.Combine(verification.Directory, issue.Path));
            }

            done.Add($"{verification.Name}: {plan.Changes.Count} archivo(s) regenerados");
        }

        foreach (var verification in verifications.Where(v => !v.Ok && !File.Exists(Path.Combine(v.Directory, ServiceGenerator.DefinitionFileName))))
        {
            var root = verification.Directory;
            var appHost = Directory.EnumerateDirectories(root, "*.AppHost").Select(Path.GetFileName).OfType<string>().FirstOrDefault();
            if (appHost is null)
            {
                continue;
            }

            AspireGenerator.Generate(root, appHost[..^".AppHost".Length], AspireGenerator.Discover(root));
            foreach (var issue in verification.Issues.Where(i => i.Problem.StartsWith("sobra", StringComparison.Ordinal)))
            {
                File.Delete(Path.Combine(root, issue.Path));
            }

            done.Add($"{verification.Name}: regenerado (stratum aspire)");
        }

        return done;
    }

    /// <summary>Generated files (name contains <paramref name="marker"/>) under a service, without nested services.</summary>
    private static IEnumerable<string> GeneratedFiles(string directory, string marker) => GeneratedFiles(directory, directory, marker);

    private static IEnumerable<string> GeneratedFiles(string root, string directory, string marker)
    {
        foreach (var file in Directory.EnumerateFiles(directory).Where(f => Path.GetFileName(f).Contains(marker, StringComparison.Ordinal)))
        {
            yield return Path.GetRelativePath(root, file).Replace('\\', '/');
        }

        foreach (var sub in Directory.EnumerateDirectories(directory))
        {
            if (Skipped.Contains(Path.GetFileName(sub)) || File.Exists(Path.Combine(sub, ServiceGenerator.DefinitionFileName)))
            {
                continue;
            }

            foreach (var file in GeneratedFiles(root, sub, marker))
            {
                yield return file;
            }
        }
    }

    /// <summary>The system without builds, packages or git: what "stratum aspire" reads and writes.</summary>
    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var sub in Directory.EnumerateDirectories(from).Where(d => !Skipped.Contains(Path.GetFileName(d))))
        {
            Copy(sub, Path.Combine(to, Path.GetFileName(sub)));
        }
    }
}
