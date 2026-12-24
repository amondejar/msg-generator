namespace Stratum.Core.Generation;

/// <summary>
/// "stratum clean" (0.98.1): the bin and obj of the projects of a system (or a service). It's what fixes packages
/// restored with another version of .NET. Only the folders next to a project: they are made again when it's built.
/// </summary>
public static class SystemClean
{
    /// <summary>Deletes them. Returns the projects cleaned.</summary>
    public static int Run(string root)
    {
        var full = Path.GetFullPath(root);
        var count = 0;
        foreach (var folder in Projects(full, 0).ToList())
        {
            var found = new[] { "bin", "obj" }.Select(n => Path.Combine(folder, n)).Where(Directory.Exists).ToList();
            foreach (var output in found)
            {
                try
                {
                    Directory.Delete(output, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new StratumException($"No se puede borrar {Path.GetRelativePath(full, output)}: algo lo está usando. Detén el sistema y cierra Visual Studio, y repite.");
                }
            }

            count += found.Count > 0 ? 1 : 0;
        }

        return count;
    }

    private static IEnumerable<string> Projects(string folder, int depth)
    {
        if (depth > 6)
        {
            yield break;
        }

        if (Directory.EnumerateFiles(folder, "*.csproj").Any())
        {
            yield return folder;
        }

        foreach (var inner in new DirectoryInfo(folder).EnumerateDirectories()
            .Where(d => d.Name is not ("bin" or "obj" or "node_modules" or "docs") && !d.Name.StartsWith('.') && d.LinkTarget is null))
        {
            foreach (var project in Projects(inner.FullName, depth + 1))
            {
                yield return project;
            }
        }
    }
}
