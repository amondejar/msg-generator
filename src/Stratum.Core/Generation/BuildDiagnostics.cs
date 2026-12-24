namespace Stratum.Core.Generation;

/// <summary>
/// Why a service didn't build, in words: "dotnet ef" only says "Build failed. Use dotnet build to see the errors.", so
/// the Studio builds it itself and explains the output: its compiler errors, or that its files are locked because the
/// service (or the whole system) is running, the usual case on Windows.
/// </summary>
public static class BuildDiagnostics
{
    /// <summary>The line "dotnet ef" prints when it couldn't build the project.</summary>
    public static bool IsEfBuildFailure(string? efOutput) =>
        efOutput is not null && efOutput.Contains("Build failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// MSBuild couldn't copy the output (MSB3021/MSB3027, retrying with MSB3026) because a running process holds the
    /// files: the codes don't depend on the language of the machine; the messages are matched too.
    /// </summary>
    public static bool IsLocked(string? buildOutput) =>
        buildOutput is not null
        && (buildOutput.Contains("MSB3027", StringComparison.Ordinal)
            || buildOutput.Contains("MSB3021", StringComparison.Ordinal)
            || buildOutput.Contains("MSB3026", StringComparison.Ordinal)
            || buildOutput.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || buildOutput.Contains("siendo utilizado por otro proceso", StringComparison.OrdinalIgnoreCase)
            || buildOutput.Contains("is locked by", StringComparison.OrdinalIgnoreCase)
            || buildOutput.Contains("bloqueado por", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The packages of the project (obj/project.assets.json) were restored by a newer .NET SDK than the one building it:
    /// it stops with a NullReferenceException that says nothing (MSB4018 in ResolvePackageAssets).
    /// </summary>
    public static bool IsMixedSdk(string? buildOutput) =>
        buildOutput is not null
        && buildOutput.Contains("NullReferenceException", StringComparison.Ordinal)
        && (buildOutput.Contains("NuGet.ProjectModel.LockFile", StringComparison.Ordinal) || buildOutput.Contains("ResolvePackageAssets", StringComparison.Ordinal));

    public const string MixedSdkEs = "sus paquetes se restauraron con otra versión de .NET. Límpialo (Ejecutar › Compilar y tests › Limpiar bin y obj, o stratum clean en la carpeta del sistema) y vuelve a intentarlo.";

    public const string MixedSdkEn = "its packages were restored with another version of .NET. Clean it (Run › Build and tests › Clean bin and obj, or stratum clean in the system's folder) and try again.";

    /// <summary>The distinct compiler and MSBuild errors of a build output ("file(line,col): error CS1061: ..."), first first.</summary>
    public static IReadOnlyList<string> Errors(string? buildOutput, int max = 10)
    {
        if (string.IsNullOrEmpty(buildOutput))
        {
            return [];
        }

        var errors = new List<string>();
        foreach (var raw in buildOutput.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.Contains(": error ", StringComparison.Ordinal) && !line.StartsWith("error ", StringComparison.Ordinal))
            {
                continue;
            }

            // MSBuild repeats each error with the project at the end: " [C:\...\Orders.Api.csproj]".
            var project = line.LastIndexOf(" [", StringComparison.Ordinal);
            if (project > 0 && line.EndsWith(']'))
            {
                line = line[..project];
            }

            if (!errors.Contains(line, StringComparer.Ordinal))
            {
                errors.Add(line);
            }

            if (errors.Count == max)
            {
                break;
            }
        }

        return errors;
    }

    /// <summary>
    /// What to tell the user after building <paramref name="service"/> to explain a failure: locked files (stop the
    /// system), its errors, or that it builds now (it was locked a moment ago). Spanish and English, like the Studio.
    /// </summary>
    public static (string Es, string En) Explain(string service, int exitCode, string buildOutput)
    {
        if (IsMixedSdk(buildOutput))
        {
            return ($"{service}: {MixedSdkEs}", $"{service}: {MixedSdkEn}");
        }

        if (IsLocked(buildOutput))
        {
            return (
                $"No se pudo compilar {service}: sus archivos están bloqueados porque el servicio está en marcha (el sistema arrancado, o un dotnet run). "
                + "Detén el sistema (Ejecutar → ■ Detener sistema) y vuelve a intentarlo: la migración se aplicará al arrancarlo otra vez.",
                $"{service} couldn't be built: its files are locked because the service is running (the system started, or a dotnet run). "
                + "Stop the system (Run → ■ Stop system) and try again: the migration will be applied when it starts again.");
        }

        if (exitCode == 0)
        {
            return (
                $"{service} compila ahora: la compilación anterior falló, seguramente porque el servicio estaba en marcha. Vuelve a intentarlo.",
                $"{service} builds now: the previous build failed, most likely because the service was running. Try again.");
        }

        var errors = Errors(buildOutput);
        if (errors.Count == 0)
        {
            var tail = string.Join('\n', buildOutput.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).TakeLast(15));
            return ($"{service} no compila (dotnet build):\n{tail}", $"{service} doesn't build (dotnet build):\n{tail}");
        }

        var list = string.Join('\n', errors.Select(e => "• " + e));
        return (
            $"{service} no compila. Corrige estos errores (en Tu código, o en Compilar y probar para verlos todos) y vuelve a intentarlo:\n{list}",
            $"{service} doesn't build. Fix these errors (in Your code, or in Build and test to see them all) and try again:\n{list}");
    }
}
