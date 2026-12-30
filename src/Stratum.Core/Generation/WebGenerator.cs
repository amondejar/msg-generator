using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// The system's public web ("stratum web", 1.8): &lt;System&gt;.Web, a Blazor project designed with Lienzo and served by the gateway at /.
/// Each one has its part:
/// <list type="bullet">
/// <item>Stratum: diseno/datos.json (what the services have and who can do what), regenerated when a service changes, and its place in
/// the system (AppHost, gateway, identity, deployment).</item>
/// <item>Lienzo: the design (diseno/proyecto.json) and the code it becomes (Lienzo/, wwwroot/lienzo).</item>
/// <item>You: the rest (Program.cs, the .csproj, your own pages).</item>
/// </list>
/// </summary>
public static partial class WebGenerator
{
    /// <summary>In the container: the home of its user, the only folder of the image it can write in. The keys of the forms go there.</summary>
    internal const string KeysMount = "/home/app";

    [GeneratedRegex("<StratumWeb>(?<b>[^<]*)</StratumWeb>")]
    private static partial Regex Property();

    /// <summary>"Shop.Web": its folder, next to the AppHost.</summary>
    public static string ProjectName(string appHostName) => $"{appHostName}.Web";

    /// <summary>"Shop.Web/diseno/datos.json".</summary>
    public static string DataFile(string appHostName) => $"{ProjectName(appHostName)}/diseno/datos.json";

    /// <summary>Whether the system has its web (the AppHost's &lt;StratumWeb&gt;true&lt;/StratumWeb&gt;).</summary>
    public static bool Enabled(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        return File.Exists(csproj) && Property().Match(File.ReadAllText(csproj)) is { Success: true } match
               && match.Groups["b"].Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Its name in Aspire: "web", or "&lt;system&gt;-web" when a service is called Web.</summary>
    public static string ResourceName(string appHostName, IReadOnlyList<AspireService> services) =>
        services.Any(s => s.ResourceName == "web") ? $"{ServiceName.ToKebab(appHostName)}-web" : "web";

    /// <summary>
    /// Writes its data and, when they change, asks Lienzo for its code. The first time the project is created too, and without Lienzo
    /// nothing is left behind: the system wouldn't build.
    /// </summary>
    /// <param name="runLienzo">False: only what Stratum writes ("stratum verify" compares it over a copy).</param>
    /// <returns>What's left to do.</returns>
    internal static IReadOnlyList<string> Generate(string root, string appHostName, IReadOnlyList<AspireService> services, string gatewayMode, string? identity, bool runLienzo, List<string> created, List<string> updated)
    {
        var project = ProjectName(appHostName);
        var folder = Path.Combine(Path.GetFullPath(root), project);
        var first = !HasCode(folder);
        if (first && runLienzo && LienzoTool.Problem(LienzoTool.Check()) is { } problem)
        {
            throw new StratumException(problem.Es);
        }

        var existed = Directory.Exists(folder);
        var mine = new List<string>();
        var changed = new List<string>();
        void Once(string file, string content) => GatewayGenerator.Write(Path.Combine(folder, file), $"{project}/{file}", content, mine, changed, overwrite: false);

        GatewayGenerator.Write(Path.Combine(root, DataFile(appHostName)), DataFile(appHostName), WebData.Json(services, gatewayMode == GatewayGenerator.Bff), mine, changed, overwrite: true);
        var dataChanged = mine.Count + changed.Count > 0;
        if (!Directory.Exists(folder) || Directory.GetFiles(folder, "*.csproj").Length == 0)
        {
            Once($"{project}.csproj", Csproj(appHostName));
        }

        Once("Program.cs", Program(appHostName, ResourceName(appHostName, services)));
        Once("appsettings.json", Settings);
        Once("appsettings.Development.json", DevelopmentSettings(appHostName, services, gatewayMode, identity));
        Once("Properties/launchSettings.json", LaunchSettings(appHostName));
        BumpPackages(folder, project, changed);

        var notes = new List<string>();
        if (runLienzo && (first || dataChanged))
        {
            if (LienzoTool.Generate(folder) is { } failed)
            {
                if (first)
                {
                    if (!existed)
                    {
                        Directory.Delete(folder, recursive: true);
                    }

                    throw new StratumException(failed);
                }

                notes.Add($"Los datos de la web han cambiado, pero su código sigue como estaba. {failed.TrimEnd('.')}. Después: stratum web update");
            }
            else
            {
                (first ? mine : changed).Add($"{project}/Lienzo (código de Lienzo)");
            }
        }

        created.AddRange(mine);
        updated.AddRange(changed);
        return notes;
    }

    /// <summary>Lienzo has written its code there.</summary>
    public static bool HasCode(string folder) => File.Exists(Path.Combine(folder, "Lienzo", "archivos.txt"));

    /// <summary>The packages of Stratum in its .csproj go with the version of the tool, as in the gateway.</summary>
    private static void BumpPackages(string folder, string project, List<string> updated)
    {
        foreach (var file in Directory.GetFiles(folder, "*.csproj"))
        {
            var text = File.ReadAllText(file);
            var bumped = GatewayGenerator.StratumPackageVersions(text);
            if (bumped != text)
            {
                File.WriteAllText(file, bumped);
                updated.Add($"{project}/{Path.GetFileName(file)}");
            }
        }
    }

    /// <summary>
    /// Its lines in StratumServices.g.cs, after the gateway's: it reads the services straight (as modules of a monolith, through the
    /// gateway) with the token the gateway puts in each request, and the gateway sends it everything that isn't an API.
    /// </summary>
    internal static string AppHostLines(string appHostName, IReadOnlyList<AspireService> services, string gatewayVariable, Func<AspireService, string> variable, Func<AspireService, bool> isModule)
    {
        var sb = new StringBuilder();
        sb.Append("        // The public web (\"stratum web\"), designed with Lienzo: the gateway serves it at /. Not published on its own: it trusts\n")
          .Append("        // the token and the addresses the gateway gives it.\n")
          .Append(CultureInfo.InvariantCulture, $"        var systemWeb = builder.AddProject<Projects.{ProjectName(appHostName).Replace('.', '_')}>(\"{ResourceName(appHostName, services)}\")\n");
        foreach (var service in WebData.Shown(services))
        {
            sb.Append(isModule(service)
                ? string.Create(CultureInfo.InvariantCulture, $"            .WithEnvironment(\"Services__{service.Name}\", ReferenceExpression.Create($\"{{{gatewayVariable}.GetEndpoint(\"http\")}}/services/{service.ResourceName}\"))   // a module of the gateway\n")
                : string.Create(CultureInfo.InvariantCulture, $"            .WithEnvironment(\"Services__{service.Name}\", {variable(service)}.GetEndpoint(\"http\"))\n"));
        }

        sb.Append("            .WithHttpHealthCheck(\"/health/ready\");\n")
          .Append(CultureInfo.InvariantCulture, $"        {gatewayVariable}.WithEnvironment(\"Gateway__Frontend__Url\", systemWeb.GetEndpoint(\"http\"));\n\n");
        return sb.ToString();
    }

    /// <summary>"shop-web-keys": the volume of its keys in Docker.</summary>
    internal static string KeysVolume(string appHostName) => $"{ServiceName.ToKebab(appHostName)}-web-keys";

    // ---- The files that are yours ------------------------------------------------------------------------------------

    private static string Csproj(string appHostName) => $"""
        <Project Sdk="Microsoft.NET.Sdk.Web">

          <!-- The public web of {appHostName} ("stratum web"), designed with Lienzo. Your packages here. -->

          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <!-- Its packages carry their versions: a Directory.Packages.props in a parent folder doesn't apply. -->
            <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
          </PropertyGroup>

          <ItemGroup>
            <PackageReference Include="StratumKit.ServiceDefaults.OpenTelemetry" Version="{StratumInfo.Version}" />
          </ItemGroup>

          <!-- The packages of what Lienzo writes. -->
          <Import Project="Lienzo/Lienzo.props" />

        </Project>

        """;

    private static string Program(string appHostName, string resource) => $"""
        // The public web of {appHostName}. This file is yours: Stratum creates it once and never touches it again. The pages are
        // designed with Lienzo, that writes their code in the Lienzo folder.
        using {ProjectName(appHostName)}.Lienzo;
        using Stratum.ServiceDefaults;

        var builder = WebApplication.CreateBuilder(args);

        builder.AddStratumOpenTelemetry("{resource}");   // browser → gateway → web → service: one trace
        builder.Services.AddHealthChecks();
        builder.AddLienzo();

        // Your services here. To receive a contact form, write a class with IRecibeFormularios and register it:
        // builder.Services.AddScoped<IRecibeFormularios, MyForms>();

        var app = builder.Build();

        app.MapHealthChecks("/health/ready").AllowAnonymous();
        app.UseLienzo();

        app.Run();

        """;

    private const string Settings = """
        {
          "Logging": {
            "LogLevel": {
              "Default": "Information",
              "Microsoft.AspNetCore": "Warning"
            }
          },
          "AllowedHosts": "*",
          "Web": {
            "Idioma": "es-ES",
            "Zona": "Europe/Madrid"
          }
        }

        """;

    /// <summary>To start it alone, with the services on their ports: with the system, the AppHost gives it the real addresses.</summary>
    private static string DevelopmentSettings(string appHostName, IReadOnlyList<AspireService> services, string gatewayMode, string? identity)
    {
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["Services"] = new System.Text.Json.Nodes.JsonObject(WebData.Shown(services).Select(s =>
                KeyValuePair.Create(s.Name, (System.Text.Json.Nodes.JsonNode?)$"http://localhost:{ServiceName.DevPort(s.Name)}"))),
        };
        if (gatewayMode == GatewayGenerator.Bff)
        {
            json["Auth"] = new System.Text.Json.Nodes.JsonObject
            {
                ["Authority"] = identity is null ? string.Empty : IdentityGenerator.Authority(appHostName),
                ["RequireHttpsMetadata"] = false,
            };
        }

        return json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    private static string LaunchSettings(string appHostName) => $$"""
        {
          "$schema": "https://json.schemastore.org/launchsettings.json",
          "profiles": {
            "http": {
              "commandName": "Project",
              "dotnetRunMessages": true,
              "launchBrowser": false,
              "applicationUrl": "http://localhost:{{ServiceName.DevPort(appHostName + "Web")}}",
              "environmentVariables": {
                "ASPNETCORE_ENVIRONMENT": "Development"
              }
            }
          }
        }

        """;
}
