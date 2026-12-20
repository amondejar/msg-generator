using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Core.Model;
using Stratum.Core.Templating;
using Stratum.Studio.State;
using static Stratum.Studio.Localization.I18n;

namespace Stratum.Studio;

/// <summary>
/// The events designer: a page of its own (plain HTML + JS, opened in a separate window) and the small JSON API it
/// uses. The rules are the Studio's (<see cref="EventDesigner"/>); the page only draws and collects changes.
/// </summary>
internal static class DesignerApi
{
    public sealed record EventDto(string Name, string EventClass, string Topic, bool Published, string? Operation);

    public sealed record EntityDto(string Name, IReadOnlyList<EventDto> Events);

    /// <summary>
    /// What a service listens to. <paramref name="Replica"/>: without a handler of yours, only to keep a replica up to date
    /// ("stratum replica"): it's drawn, but it's undone in Messaging (removing the replica), not here.
    /// </summary>
    public sealed record ListenDto(string Topic, string EventClass, string Publisher, string Entity, string Event, string? Problem, bool Replica = false);

    public sealed record ServiceDto(string Directory, string Name, string Architecture, string? Broker, IReadOnlyList<EntityDto> Entities, IReadOnlyList<ListenDto> Listens);

    public sealed record ModelDto(string System, IReadOnlyList<ServiceDto> Services, Dictionary<string, DesignerLayout.CardPosition>? Layout, DesignerViews.View? View);

    /// <summary>Positions and view, saved as they change (they don't wait for "Save": they aren't changes to the system).</summary>
    public sealed record LayoutDto(Dictionary<string, DesignerLayout.CardPosition>? Layout, DesignerViews.View? View);

    internal const string ViewKey = "events";

    public sealed record ChangesDto(IReadOnlyList<DesignerChange> Changes, Dictionary<string, DesignerLayout.CardPosition>? Layout);

    public sealed record FileDto(string Path, string Kind);

    public sealed record ServicePlanDto(string Service, IReadOnlyList<string> Notes, IReadOnlyList<string> Warnings, IReadOnlyList<FileDto> Files);

    public sealed record PlanDto(IReadOnlyList<ServicePlanDto> Services, IReadOnlyList<string> Errors, bool Saved);

    public static void Map(WebApplication app, StudioOptions options)
    {
        app.MapGet("/designer", () => Results.Content(Page(), "text/html; charset=utf-8"));
        app.MapGet("/designer/api/model", (string? change) => Model(options, change));
        app.MapPost("/designer/api/preview", (ChangesDto body, string? change) => Plan(options, body, apply: false, change));
        app.MapPost("/designer/api/save", (ChangesDto body, string? change) => Plan(options, body, apply: true, change));
        app.MapPost("/designer/api/layout", (LayoutDto body) => SaveLayout(options.Workspace, body));
    }

    /// <summary>
    /// The planner's "your files of removed entities are kept" warning, when it only lists event handlers: the
    /// designer already says so in its own words ("Se conserva …Handler.cs"), with the right advice.
    /// </summary>
    private static bool OnlyKeptHandlers(string warning)
    {
        var colon = warning.LastIndexOf(": ", StringComparison.Ordinal);
        return colon > 0 && warning.Contains("tuyos", StringComparison.Ordinal)
            && warning[(colon + 2)..].Split(", ").All(f => f.Trim().EndsWith("Handler.cs", StringComparison.Ordinal));
    }

    private static string Page() => Render("Stratum.Studio.Designer.designer.html");

    /// <summary>An embedded designer page, with its version and its texts in the Studio's language.</summary>
    internal static string Render(string resource)
    {
        using var stream = typeof(DesignerApi).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} is not embedded.");
        using var reader = new StreamReader(stream);
        var english = Localization.I18n.IsEnglish;
        var page = reader.ReadToEnd()
            .Replace("{{version}}", StratumInfo.Version, StringComparison.Ordinal)
            .Replace("{{lang}}", Localization.I18n.Current, StringComparison.Ordinal);

        // Texts in both languages, "{{español::English}}": the Studio's language picks one.
        return System.Text.RegularExpressions.Regex.Replace(page, @"\{\{(.*?)::(.*?)\}\}", m => m.Groups[english ? 2 : 1].Value, System.Text.RegularExpressions.RegexOptions.Singleline);
    }

    private static IReadOnlyList<DesignerService> Services(string workspace) =>
        [.. AspireGenerator.Discover(workspace).Select(s => new DesignerService(Path.GetFullPath(Path.Combine(workspace, s.RelativeDirectory)), s.Definition))];

    /// <summary>
    /// The services the designer works on: the system's, or (change mode, ?change=CAM-NN) as that change's design leaves
    /// them. Then saving keeps the connections in the change instead of writing the code.
    /// </summary>
    private static IReadOnlyList<(string Relative, ServiceDefinition Definition)> Discovered(StudioOptions options, string? change)
    {
        if (string.IsNullOrWhiteSpace(change))
        {
            return [.. AspireGenerator.Discover(options.Workspace).Select(s => (s.RelativeDirectory, s.Definition))];
        }

        var tools = options.Tools ?? throw new StratumException(L("El modo cambio necesita las herramientas de Stratum (abre el Studio con stratum studio).",
            "Change mode needs Stratum's tools (open the Studio with stratum studio)."));
        return [.. ChangeModel.Load(tools, change).Services.Select(s => (s.Directory, s.Definition))];
    }

    private static ModelDto Model(StudioOptions options, string? change)
    {
        var workspace = options.Workspace;
        var services = Discovered(options, change).Select(s => new { RelativeDirectory = s.Relative, s.Definition }).ToList();
        var problems = EventMap.Build(services.Select(s => s.Definition)).Where(r => r.Problem is not null).ToDictionary(r => r.Topic, r => r.Problem);
        var layout = DesignerLayout.Load(workspace);
        return new ModelDto(
            Path.GetFileName(Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar)),
            [.. services.Select(s =>
            {
                var d = s.Definition;
                var entities = d.Entities.Where(e => e.IsEditable).Select(e =>
                {
                    var published = IntegrationEvents.Of(d, e).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                    return new EntityDto(e.Name, [.. IntegrationEvents.Possible(d, e).Select(p =>
                        new EventDto(p.Name, p.EventClass, p.Topic, published.Contains(p.Name), p.Operation?.Name))]);
                }).ToList();
                // Every subscription, those that only keep a replica up to date too (they're connections all the same).
                var listens = (d.Subscriptions ?? []).Select(x => new ListenDto(x.Topic, x.EventClass, x.Service, x.Entity, x.Event, problems.GetValueOrDefault(x.Topic), !x.HasHandler)).ToList();
                return new ServiceDto(s.RelativeDirectory, d.Service.Name, d.Architecture, d.Messaging?.Broker, entities, listens);
            })],
            layout.Services,
            DesignerViews.Load(workspace, ViewKey));
    }

    private static IResult SaveLayout(string workspace, LayoutDto body)
    {
        if (body.Layout is not null)
        {
            DesignerLayout.Update(workspace, l => l.Services = body.Layout);   // keeps the other designers' positions
        }

        if (body.View is not null)
        {
            DesignerViews.Save(workspace, ViewKey, body.View);
        }

        return Results.NoContent();
    }

    private static IResult Plan(StudioOptions options, ChangesDto body, bool apply, string? change = null)
    {
        var workspace = options.Workspace;
        var services = string.IsNullOrWhiteSpace(change)
            ? Services(workspace)
            : [.. Discovered(options, change).Select(s => new DesignerService(Path.GetFullPath(Path.Combine(workspace, s.Relative)), s.Definition))];
        var plan = EventDesigner.Plan(services, body.Changes ?? [], new GenerationOptions { Team = TeamTemplates.Find(workspace) });
        var saved = false;
        if (apply && plan.Errors.Count == 0 && !string.IsNullOrWhiteSpace(change))
        {
            // Change mode: each service's definition goes to the change; the system isn't touched.
            var spec = SpecChanges.Find(workspace, change);
            foreach (var service in plan.Services.Where(s => s.Updated is not null))
            {
                var relative = Path.GetRelativePath(workspace, service.Directory);
                var isNew = !File.Exists(Path.Combine(service.Directory, "stratum.json"));
                ChangeDesign.Stage(spec, relative, service.Updated!, isNew);
                spec = SpecChanges.Find(workspace, change);
            }

            if (body.Layout is not null)
            {
                DesignerLayout.Update(workspace, l => l.Services = body.Layout);
            }

            saved = true;
        }
        else if (apply && plan.Errors.Count == 0)
        {
            foreach (var service in plan.Services)
            {
                service.Plan.Apply();
            }

            if (body.Layout is not null)
            {
                DesignerLayout.Update(workspace, l => l.Services = body.Layout);   // keeps the other designers' positions
            }

            saved = true;
        }

        return Results.Ok(new PlanDto(
            [.. plan.Services.Select(s => new ServicePlanDto(s.Service, s.Notes, [.. s.Plan.Warnings.Where(w => !OnlyKeptHandlers(w))],
                [.. s.Plan.Changes.Select(c => new FileDto(c.Path, c.Kind.ToString()))]))],
            plan.Errors,
            saved));
    }
}
