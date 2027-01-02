using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Stratum.Core.Model;
using Stratum.Core.Templating;

namespace Stratum.Core.Generation;

/// <summary>Who sees the pages of an entity, as its permissions say.</summary>
public enum WebAudience
{
    /// <summary>Without signing in.</summary>
    Anyone,

    /// <summary>Each customer, only what's theirs.</summary>
    Own,

    /// <summary>Whoever signs in, all of it.</summary>
    SignedIn,

    /// <summary>Only the people of the business: they have the backoffice.</summary>
    Staff,
}

/// <summary>A name that the web shows: of the entity, one of its fields, a value of an enumeration or an operation.</summary>
/// <param name="Key">As in the labels of the backoffice: "Booking", "Bookings", "StartAt", "Status.Pending", "Cancel".</param>
/// <param name="Current">What the web would show now.</param>
/// <param name="Proposed">What it would be in Spanish; the same as now when somebody already chose it or it isn't known.</param>
public sealed record WebName(string Key, WebNameKind Kind, string Current, string Proposed)
{
    /// <summary>A field nobody can leave empty: a form can't do without it.</summary>
    public bool Required { get; init; }

    /// <summary>It starts hidden: it's hidden in the backoffice too, or it only matters to the business.</summary>
    public bool Hidden { get; init; }

    /// <summary>An amount that customers would write themselves when they create one.</summary>
    public bool CustomerAmount { get; init; }
}

public enum WebNameKind
{
    Singular,
    Plural,
    Field,
    Value,
    Operation,
}

/// <summary>An entity that can have its pages in the web.</summary>
/// <param name="Data">"Bookings.Booking", as Lienzo names it.</param>
/// <param name="Person">One per customer: their own record (Player). Their bookings are of it.</param>
public sealed record WebPageOption(string Data, string Service, string Entity, WebAudience Audience, bool CanCreate, bool CanChange, bool Person, IReadOnlyList<string> Roles, IReadOnlyList<WebName> Names)
{
    /// <summary>It's offered ticked: what its permissions open to customers.</summary>
    public bool Suggested { get; init; }

    /// <summary>It has no permissions yet: whoever signs in can change it.</summary>
    public bool Unprotected { get; init; }

    /// <summary>Its service doesn't ask anyone to sign in: whoever comes can do everything.</summary>
    public bool Open { get; init; }

    /// <summary>The record a customer needs before creating one of these ("Players.Player"), or null.</summary>
    public string? Before { get; init; }

    /// <summary>The fields of each one in the list, the first as its title; empty: as Lienzo decides.</summary>
    public IReadOnlyList<string> Card { get; init; } = [];

    public string Proposed(WebNameKind kind) => Names.First(n => n.Kind == kind).Proposed;
}

/// <summary>The titles of the pages of an entity.</summary>
/// <param name="Create">Null: without the page to create one.</param>
/// <param name="Change">Null: without the form to change one.</param>
public sealed record WebTitles(string List, string? Create, string? Change);

/// <summary>An entity chosen for the web, with what the person decided.</summary>
/// <param name="Names">By key: what each thing is called from now on. What isn't here stays as it is.</param>
/// <param name="Hidden">The fields that aren't shown or asked.</param>
public sealed record WebPageChoice(WebPageOption Option, WebTitles Titles, IReadOnlyDictionary<string, string> Names, IReadOnlyCollection<string> Hidden);

/// <param name="Title">What it offers, in a sentence; null: it stays as it is.</param>
public sealed record WebHome(string? Title, string? Text);

/// <param name="Pages">How many pages were made.</param>
/// <param name="Renamed">The services whose labels changed.</param>
public sealed record WebPagesResult(int Pages, IReadOnlyList<string> Renamed, IReadOnlyList<string> Notes);

/// <summary>
/// The pages a system's web needs ("stratum web pages", 1.9), worked out from the permissions of its services: what anyone sees, what
/// each customer does with theirs, and not what only the staff uses. Stratum says which and how they're called; Lienzo makes them.
/// </summary>
public static class WebPages
{
    /// <summary>The entities the web can show, the proposed ones first: what anyone sees, what customers do, and their own record.</summary>
    public static IReadOnlyList<WebPageOption> Options(string root, string appHostName, IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var customers = IdentityGenerator.CustomerRoles(root, services);
        var signIn = IdentityGenerator.Mode(root, appHostName) is not null;
        var shown = WebData.Shown(services);
        var options = shown.SelectMany(s => WebData.Entities(s).Select(e => Option(e, s, shown, customers, signIn))).ToList();
        return [.. options.Select((o, i) => (o, i)).OrderBy(x => x.o.Suggested ? 0 : 1).ThenBy(x => x.o.Person ? 2 : x.o.Audience == WebAudience.Anyone ? 0 : x.o.Audience == WebAudience.Staff ? 3 : 1).ThenBy(x => x.i).Select(x => x.o)];
    }

    private static WebPageOption Option(EntityDefinition entity, AspireService service, IReadOnlyList<AspireService> shown, IReadOnlyList<string> customers, bool signIn)
    {
        var d = service.Definition;
        bool Theirs(AccessRuleSettings rule) => (rule.Own ?? []).Any(r => r == AccessRuleSettings.SignedIn || customers.Contains(r, StringComparer.OrdinalIgnoreCase));
        bool Every(AccessRuleSettings rule) => (rule.All ?? []).Contains(AccessRuleSettings.SignedIn);
        bool Customer(string action) => !d.Features.Auth || Permissions.Effective(entity, action) is var rule && (Theirs(rule) || Every(rule));

        var read = Permissions.Effective(entity, AccessActions.Read);
        var audience = !d.Features.Auth || read.IsPublic ? WebAudience.Anyone : Theirs(read) ? WebAudience.Own : Every(read) ? WebAudience.SignedIn : WebAudience.Staff;
        var unprotected = d.Features.Auth && entity.Access is null;
        var person = audience == WebAudience.Own && IsPerson(entity, service, shown);
        var owner = entity.Access?.Owner;
        var names = Names(entity, service, person, Customer(AccessActions.Create) && audience != WebAudience.Anyone, Customer);
        return new WebPageOption($"{service.Name}.{entity.Name}", service.Name, entity.Name, audience, Customer(AccessActions.Create) && !unprotected, Customer(AccessActions.Update) && !unprotected, person,
            [.. (read.All ?? []).Concat(read.Own ?? []).Where(r => r != AccessRuleSettings.SignedIn).Distinct(StringComparer.OrdinalIgnoreCase)], names)
        {
            Unprotected = unprotected,
            Open = !d.Features.Auth,
            Suggested = audience == WebAudience.Anyone || audience != WebAudience.Staff && signIn && !unprotected,
            Before = audience == WebAudience.Own && owner?.Match is not null && entity.Properties.FirstOrDefault(p => p.Name == owner.Property) is { } reference
                     && WebData.Owner(reference.ReplicaOf ?? reference.References ?? string.Empty, reference.ReplicaOf is not null, service, shown) is { } before ? before : null,
            Card = audience == WebAudience.Own && !person ? Card(entity, owner?.Property) : [],
        };
    }

    /// <summary>Their own record: whose it is, it says itself, and what others say whose it is points to it (or there can only be one).</summary>
    private static bool IsPerson(EntityDefinition entity, AspireService service, IReadOnlyList<AspireService> shown) =>
        entity.Access?.Owner is { Match: null } owner
        && (entity.Properties.Any(p => p.Name == owner.Property && p.Unique == true)
            || shown.Any(s => s.Definition.Entities.Any(e => e.Access?.Owner is { Match: not null } other && e.Properties.FirstOrDefault(p => p.Name == other.Property) is { } reference
                && (reference.ReplicaOf ?? reference.References) is { } target && WebData.Owner(target, reference.ReplicaOf is not null, s, shown) == $"{service.Name}.{entity.Name}")));

    /// <summary>What a customer recognizes one of theirs by: what it's of, when, how much and how it's going. Not their own name.</summary>
    private static IReadOnlyList<string> Card(EntityDefinition entity, string? owner)
    {
        var simple = entity.Properties.Where(p => !p.IsList && p.Name != owner && !(entity.Backoffice?.Hidden ?? []).Contains(p.Name)).ToList();
        IEnumerable<PropertyDefinition> First(Func<PropertyDefinition, bool> what, int count = 1) => simple.Where(what).Take(count);
        var chosen = First(p => p.Name is "Number" or "Code" or "Reference" or "Title" or "Name")
            .Concat(First(p => p.ReplicaOf is not null || p.References is not null, 2))
            .Concat(First(p => p.Type is "datetime" or "date"))
            .Concat(First(p => p.Name == entity.Lifecycle?.Property))
            .Concat(First(p => p.Type == "decimal")).Distinct().Take(4).ToList();
        return chosen.Count < 2 ? [] : [.. chosen.Select(p => p.Name)];
    }

    private static List<WebName> Names(EntityDefinition entity, AspireService service, bool person, bool customersCreate, Func<string, bool> customer)
    {
        var d = service.Definition;
        var settings = entity.Backoffice;
        WebName Name(string key, WebNameKind kind, string fallback, string? spanish)
        {
            var current = BackofficeGenerator.Label(settings, key, fallback);
            return new(key, kind, current, settings?.Labels?.ContainsKey(key) == true ? current : spanish ?? current);
        }

        var singular = Name(entity.Name, WebNameKind.Singular, BackofficeGenerator.Humanize(entity.Name), SpanishNames.Of(entity.Name));
        var plural = BackofficeGenerator.Humanize(entity.Plural);
        var names = new List<WebName>
        {
            singular,
            Name(entity.Plural, WebNameKind.Plural, plural, singular.Proposed != singular.Current || SpanishNames.Of(entity.Name) is not null ? SpanishNames.Plural(singular.Proposed) : null),
        };
        foreach (var p in entity.Properties.Where(p => !p.IsList && WebData.IsName(p.Name) && PropertyTypes.Flat(p, d.Types).Type != PropertyTypes.ObjectType))
        {
            var reference = p.ReplicaOf ?? p.References;
            if (reference is null && p.Type == "guid")
            {
                continue;
            }

            var fallback = WebData.FieldName(p);
            var said = reference is not null && p.Name.EndsWith("Id", StringComparison.Ordinal) && p.Name.Length > 2 ? p.Name[..^2] : p.Name;
            var initial = entity.Lifecycle?.Property == p.Name;
            var mine = entity.Access?.Owner is { Match: null } owner && owner.Property == p.Name;
            names.Add(Name(p.Name, WebNameKind.Field, BackofficeGenerator.Humanize(fallback), SpanishNames.Of(said)) with
            {
                Required = !p.Nullable && !initial && !mine || entity.Access?.Owner is { Match: not null } whose && whose.Property == p.Name,
                Hidden = (settings?.Hidden ?? []).Contains(p.Name) || person && initial || mine && !person,   // their own address says nothing to them
                CustomerAmount = customersCreate && !p.Nullable && PropertyTypes.Flat(p, d.Types).Type == "decimal",
            });
            foreach (var value in p.Enum is { } name ? d.Enums?.FirstOrDefault(e => e.Name == name)?.Values ?? [] : [])
            {
                names.Add(Name($"{p.Name}.{value}", WebNameKind.Value, BackofficeGenerator.Humanize(value), SpanishNames.State(value, singular.Proposed)));
            }
        }

        if (d.Architecture == Architectures.CleanDdd)
        {
            names.AddRange((entity.Operations ?? []).Where(o => WebData.IsName(o.Name) && d.Features.Auth && entity.Access is not null && customer(o.Name))
                .Select(o => Name(o.Name, WebNameKind.Operation, BackofficeGenerator.Humanize(o.Name), SpanishNames.Of(o.Name))));
        }

        return names;
    }

    /// <summary>The web already has the list of that entity.</summary>
    public static bool Has(WebState state, WebPageOption option)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(option);
        return state.Pages.Any(p => p.Data.Any(d => d.Use == "lista" && d.Data == option.Data));
    }

    /// <summary>What its pages are called, from what the entity is called. They're a start: the person changes them.</summary>
    public static WebTitles Titles(WebPageOption option, string singular, string plural)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (option.Person)
        {
            return new("Mis datos", option.CanCreate ? "Rellenar mis datos" : null, option.CanChange ? "Cambiar mis datos" : null);
        }

        return new(option.Audience == WebAudience.Own ? $"Mis {SpanishNames.Lower(plural)}" : plural,
            !option.CanCreate ? null : singular == "Reserva" ? "Reservar" : $"{(SpanishNames.IsFeminine(singular) ? "Nueva" : "Nuevo")} {SpanishNames.Lower(singular)}",
            option.CanChange ? "Cambiar" : null);
    }

    /// <summary>An option as it's proposed, without changing anything.</summary>
    public static WebPageChoice Choose(WebPageOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        var titles = Titles(option, option.Proposed(WebNameKind.Singular), option.Proposed(WebNameKind.Plural));
        return new(option, option.Open ? titles with { Change = null } : titles,   // changing anybody's without signing in, only if they ask for it
            option.Names.Where(n => n.Proposed != n.Current).ToDictionary(n => n.Key, n => n.Proposed, StringComparer.Ordinal), [.. option.Names.Where(n => n.Hidden).Select(n => n.Key)]);
    }

    /// <summary>What Lienzo is asked for (docs/plan.md of lienzo-generator, version 1).</summary>
    public static string Plan(WebHome? home, IReadOnlyList<WebPageChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var main = choices.FirstOrDefault(c => !c.Option.Person && c.Titles.Create is not null && c.Option.Audience == WebAudience.Own) ?? choices.FirstOrDefault(c => !c.Option.Person);
        var json = new JsonObject
        {
            ["version"] = 1,
            ["inicio"] = new JsonObject { ["titulo"] = Text(home?.Title), ["texto"] = Text(home?.Text), ["boton"] = main?.Option.Data },
            ["grupos"] = new JsonArray([.. choices.Select(c => (JsonNode)Group(c))]),
        };
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static string? Text(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static JsonObject Group(WebPageChoice choice)
    {
        var option = choice.Option;
        string Called(WebNameKind kind) => option.Names.First(n => n.Kind == kind) is var name && choice.Names.GetValueOrDefault(name.Key) is { Length: > 0 } text ? text : option.Names.First(n => n.Kind == kind).Current;
        static JsonArray List(IEnumerable<string> names) => new([.. names.Select(n => (JsonNode)BackofficeGenerator.JsonName(n))]);
        var group = new JsonObject
        {
            ["datos"] = option.Data,
            ["titulo"] = Text(choice.Titles.List) ?? Called(WebNameKind.Plural),
            ["crear"] = option.CanCreate ? Text(choice.Titles.Create) : null,
            ["cambiar"] = option.CanChange ? Text(choice.Titles.Change) : null,
            ["ocultos"] = List(["CreatedAt", "UpdatedAt", .. choice.Hidden]),
            ["operaciones"] = new JsonArray([.. option.Names.Where(n => n.Kind == WebNameKind.Operation).Select(n => (JsonNode)n.Key)]),
            ["vacio"] = option.Person ? "Todavía no nos has dado tus datos." : option.Audience == WebAudience.Own ? "Todavía no tienes nada aquí." : "Todavía no hay nada.",
        };
        if (option.Audience == WebAudience.Own && !option.Person)
        {
            group["detalle"] = Called(WebNameKind.Singular);
        }

        if (option.Card.Where(c => !choice.Hidden.Contains(c)).ToList() is { Count: > 1 } card)
        {
            group["tarjeta"] = List(card);
        }

        if (option.Before is { } before && option.CanCreate)
        {
            group["antes"] = before;
            group["avisoAntes"] = "¿Es la primera vez? Antes necesitamos tus datos.";
        }

        return group;
    }

    /// <summary>
    /// Names what was chosen (the labels of each entity, in its stratum.json), brings the web's data up to date and asks Lienzo for the
    /// pages. What the web already has stays as it is.
    /// </summary>
    public static WebPagesResult Create(string root, string appHostName, WebHome? home, IReadOnlyList<WebPageChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        if (!WebGenerator.Enabled(root, appHostName))
        {
            throw new StratumException("El sistema no tiene web. Créala: stratum web on");
        }

        if (LienzoTool.Problem(LienzoTool.Check()) is { } problem)
        {
            throw new StratumException(problem.Es);
        }

        var services = AspireGenerator.Discover(root);
        var renamed = new List<string>();
        foreach (var group in choices.GroupBy(c => c.Option.Service))
        {
            var service = services.FirstOrDefault(s => s.Name == group.Key) ?? throw new StratumException($"No hay ningún servicio {group.Key}.");
            var directory = Path.Combine(Path.GetFullPath(root), service.RelativeDirectory);
            var definition = ServicePlanner.Load(directory);
            var updated = definition with { Entities = [.. definition.Entities.Select(e => group.FirstOrDefault(c => c.Option.Entity == e.Name) is { } choice ? Named(e, choice) : e)] };
            if (updated.Entities.Where((e, i) => !ReferenceEquals(e, definition.Entities[i])).Any())
            {
                ServicePlanner.Plan(directory, definition, updated, new GenerationOptions { Team = TeamTemplates.Find(directory) }).Apply();
                renamed.Add(service.Name);
            }
        }

        var notes = renamed.Count == 0 ? [] : AspireGenerator.Generate(root, appHostName, AspireGenerator.Discover(root)).Notes;
        var pages = LienzoTool.Create(Path.Combine(Path.GetFullPath(root), WebGenerator.ProjectName(appHostName)), Plan(home, choices));
        return new(pages, renamed, notes);
    }

    private static EntityDefinition Named(EntityDefinition entity, WebPageChoice choice)
    {
        var labels = new Dictionary<string, string>(entity.Backoffice?.Labels ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        var before = labels.Count;
        var changed = false;
        foreach (var name in choice.Option.Names)
        {
            if (choice.Names.TryGetValue(name.Key, out var text) && !string.IsNullOrWhiteSpace(text) && text.Trim() != name.Current)
            {
                labels[name.Key] = text.Trim();
                changed = true;
            }
        }

        return changed || labels.Count != before ? entity with { Backoffice = (entity.Backoffice ?? new BackofficeSettings()) with { Labels = labels } } : entity;
    }
}
