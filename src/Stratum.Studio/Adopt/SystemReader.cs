using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>
/// Reads a .NET system Stratum didn't make: its services, their APIs, data, events and calls. It only reads files: nothing is
/// built, restored or run, and nothing is written in it.
/// </summary>
public static partial class SystemReader
{
    private sealed class Unit
    {
        public required string Name { get; set; }

        public required SourceProject Project { get; init; }

        public string? Host { get; init; }

        public List<SourceProject> Projects { get; } = [];

        /// <summary>The ones it uses and are of several.</summary>
        public List<SourceProject> Shared { get; } = [];

        public List<SyntaxTree> Trees { get; } = [];
    }

    public static ReadSystem Read(string root, CancellationToken cancellationToken = default)
    {
        root = Path.GetFullPath(root);
        var sources = SystemSources.Load(root, cancellationToken);
        var leftOut = sources.Projects.Where(p => p.LeftOut is not null).Select(p => new LeftOut(p.Path, p.LeftOut!.Value.Es, p.LeftOut.Value.En)).ToList();
        leftOut.AddRange(sources.Read.Where(p => p.AppHost).Select(p => new LeftOut(p.Path, "arranca los demás (Aspire)", "starts the others (Aspire)")));
        var units = Units(sources);
        var api = new ApiReader(sources);
        var data = new DataReader(sources);
        var messaging = new MessagingReader(sources);
        messaging.Prepare();
        var calls = new CallsReader(sources);
        var asked = new Dictionary<string, List<CallsReader.Asked>>(StringComparer.Ordinal);
        var services = new List<ReadService>();
        foreach (var unit in units)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var doubts = new List<Doubt>();
            var endpoints = api.Read(unit.Trees, doubts).Where(e => !Housekeeping().IsMatch(e.Route)).DistinctBy(e => (e.Method, e.Route, e.At)).ToList();
            var (entities, enums) = data.Read(unit.Trees, doubts);
            var (publishes, listens) = messaging.Read(unit.Trees);
            messaging.Raw(unit.Trees, publishes, listens, doubts);
            Unread(sources, unit, doubts);
            var wants = calls.Read(unit.Trees).DistinctBy(c => (c.Method, c.Route)).ToList();
            var gateway = unit.Project.Uses("Yarp", "Ocelot") && entities.Count == 0;
            var pages = unit.Host is null && unit.Project.Pages > 2 && entities.Count == 0;
            if (endpoints.Count + entities.Count + publishes.Count + listens.Count == 0 && !gateway && !pages)
            {
                if (unit.Host is null && !units.Any(u => u.Host == unit.Name))
                {
                    leftOut.Add(wants.Count > 0 ? new LeftOut(unit.Project.Path, "solo llama a otros: no tiene API, datos ni eventos", "it only calls others: no API, data or events")
                        : new LeftOut(unit.Project.Path, "no tiene API, datos ni eventos", "no API, data or events"));
                }

                continue;
            }

            asked[unit.Name] = wants;
            services.Add(new ReadService
            {
                Name = unit.Name,
                Kind = gateway ? ReadKind.Gateway : Identity(unit) ? ReadKind.Identity : pages ? ReadKind.Web : ReadKind.Service,
                Project = unit.Project.Path,
                Host = unit.Host,
                Projects = [.. unit.Projects.Select(p => p.Path)],
                Framework = unit.Project.Framework,
                Stores = Stores(unit, entities),
                Databases = Databases(sources, unit),
                Messaging = publishes.Count + listens.Count == 0 ? [] : Messaging(unit),
                Endpoints = [.. endpoints.OrderBy(e => e.Route, StringComparer.Ordinal).ThenBy(e => e.Method, StringComparer.Ordinal)],
                Entities = [.. entities.OrderBy(e => e.PartOf is not null).ThenBy(e => e.Name, StringComparer.Ordinal)],
                Enums = enums,
                Publishes = [.. publishes.OrderBy(p => p.Name, StringComparer.Ordinal)],
                Listens = [.. listens.OrderBy(p => p.Name, StringComparer.Ordinal)],
                Doubts = doubts.DistinctBy(d => (d.Es, d.At)).ToList(),
                Lines = unit.Trees.Sum(t => t.GetText(cancellationToken).Lines.Count),
            });
        }

        var hosts = Aspire(sources, units);
        return new ReadSystem
        {
            Name = Name(root),
            Root = root,
            ReadAt = DateTimeOffset.UtcNow,
            Commit = Commit(root),
            Services = [.. Settled([.. services.Select(s => Answered(s, asked[s.Name], services, hosts))]).OrderBy(s => s.Kind).ThenBy(s => s.Name, StringComparer.Ordinal)],
            LeftOut = [.. leftOut.OrderBy(l => l.Project, StringComparer.Ordinal)],
            Missing = sources.Missing,
            FromStratum = SystemSources.Files(root, "stratum.json").Count(),
            Files = sources.Read.Sum(p => p.Trees.Count),
            Lines = sources.Read.Sum(p => p.Lines),
        };
    }

    // ---- what each service is made of ----
    private static List<Unit> Units(SystemSources sources)
    {
        var runs = sources.Read.Where(p => p is { Runs: true, AppHost: false }).ToList();
        var prefix = Prefix([.. runs.Select(p => p.Name)]);
        var units = runs.Select(p => new Unit { Name = Short(p.Name, prefix), Project = p }).ToList();
        foreach (var repeated in units.GroupBy(u => u.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            // Two called the same (Ordering.API and Ordering.Grpc): the first, the shortest; the others, with their whole name.
            foreach (var unit in repeated.OrderByDescending(u => u.Project.Uses("Microsoft.EntityFrameworkCore")).ThenBy(u => u.Project.Name.Length).Skip(1))
            {
                unit.Name = Without(unit.Project.Name, prefix);
            }

            foreach (var same in repeated.GroupBy(u => u.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                foreach (var unit in same)
                {
                    unit.Name = Path.GetDirectoryName(unit.Project.Path)!.Replace('\\', '/').Split('/')[0] + "." + unit.Name;
                }
            }
        }

        var closures = units.ToDictionary(u => u, u => sources.Closure(u.Project).Where(p => p.LeftOut is null).ToList());
        foreach (var project in sources.Read.Where(p => !p.AppHost))
        {
            var users = units.Where(u => closures[u].Contains(project)).ToList();
            var owner = units.FirstOrDefault(u => u.Project == project) ?? (users.Count == 1 ? users[0] : users.Count == 0 ? null : Alike(project, users, prefix));
            owner?.Projects.Add(project);
            foreach (var user in users.Where(u => u != owner))
            {
                user.Shared.Add(project);
            }
        }

        var all = new List<Unit>();
        foreach (var unit in units)
        {
            var trees = unit.Projects.SelectMany(p => p.Trees).ToList();
            var modules = trees.Select(t => (Tree: t, Module: Module(sources.Root, t.FilePath))).Where(t => t.Module is not null).GroupBy(t => t.Module!, StringComparer.OrdinalIgnoreCase).ToList();
            // A module has code of its own in more than a folder called so.
            if (modules.Count >= 2 && modules.Sum(m => m.Count()) > trees.Count / 2)
            {
                var taken = modules.SelectMany(m => m.Select(t => t.Tree)).ToHashSet();
                foreach (var module in modules)
                {
                    var part = new Unit { Name = module.Key, Project = unit.Project, Host = unit.Name };
                    part.Trees.AddRange(module.Select(t => t.Tree));
                    part.Projects.AddRange(module.Select(t => sources.Owner(t.Tree.GetRoot())).Distinct().Where(p => p != unit.Project));
                    part.Shared.AddRange(unit.Shared.Concat(unit.Projects.Except(part.Projects)));
                    all.Add(part);
                }

                trees = [.. trees.Where(t => !taken.Contains(t))];
            }

            unit.Trees.AddRange(trees);
            all.Add(unit);
        }

        return all;
    }

    // src/Modules/Meetings/Domain/… → Meetings
    private static string? Module(string root, string file)
    {
        var folders = Path.GetRelativePath(root, file).Split('/', '\\');
        var at = Array.FindIndex(folders, f => f.Equals("Modules", StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at < folders.Length - 2 ? folders[at + 1] : null;
    }

    // Ordering.Domain, used by Ordering.API and by a worker: of Ordering.API, not of both.
    private static Unit? Alike(SourceProject project, List<Unit> users, string prefix)
    {
        var first = Without(project.Name, prefix).Split('.')[0];
        var same = users.Where(u => Without(u.Project.Name, prefix).Split('.')[0].Equals(first, StringComparison.OrdinalIgnoreCase)).ToList();
        return same.FirstOrDefault(u => Suffix().IsMatch(u.Project.Name)) ?? same.FirstOrDefault();
    }

    private static string Prefix(IReadOnlyList<string> names)
    {
        // The company, the product: said by most of them, not by every one.
        var first = names.Where(n => n.Contains('.', StringComparison.Ordinal)).GroupBy(n => n.Split('.')[0], StringComparer.Ordinal).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (first is null || first.Count() < 3 || first.Count() * 2 <= names.Count || first.Select(n => n.Split('.')[1]).Distinct(StringComparer.Ordinal).Count() < 3)
        {
            return string.Empty;
        }

        var rest = first.Select(n => n[(first.Key.Length + 1)..]).ToList();
        return first.Key + "." + Prefix(rest);
    }

    private static string Without(string name, string prefix) => prefix.Length > 0 && name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length ? name[prefix.Length..] : name;

    private static string Short(string name, string prefix)
    {
        var clean = Suffix().Replace(Without(name, prefix), string.Empty);
        return clean.Length > 0 ? clean : name;
    }

    // ---- with what it keeps and talks ----
    private static List<string> Stores(Unit unit, IReadOnlyList<ReadEntity> entities)
    {
        var used = unit.Trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()).Select(i => (i.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool Has(string call, params string[] packages) => used.Any(u => u.StartsWith(call, StringComparison.Ordinal)) || unit.Projects.Any(p => p.Uses(packages));
        var stores = new List<string>();
        if (Has("UseNpgsql", "Npgsql", "Aspire.Npgsql", "Marten"))
        {
            stores.Add("PostgreSQL");
        }

        if (Has("UseSqlServer", "Microsoft.EntityFrameworkCore.SqlServer", "System.Data.SqlClient", "Microsoft.Data.SqlClient", "Aspire.Microsoft.EntityFrameworkCore.SqlServer"))
        {
            stores.Add("SQL Server");
        }

        if (Has("UseMySql", "Pomelo.EntityFrameworkCore.MySql", "MySql"))
        {
            stores.Add("MySQL");
        }

        if (Has("UseSqlite", "Microsoft.EntityFrameworkCore.Sqlite"))
        {
            stores.Add("SQLite");
        }

        if (Has("UseOracle", "Oracle."))
        {
            stores.Add("Oracle");
        }

        if (Has("UseCosmos", "Microsoft.Azure.Cosmos", "Microsoft.EntityFrameworkCore.Cosmos"))
        {
            stores.Add("Cosmos DB");
        }

        if (Has("AddMongo", "MongoDB.Driver", "Aspire.MongoDB") || entities.Any(e => e.Store == "MongoDB"))
        {
            stores.Add("MongoDB");
        }

        if (Has("AddStackExchangeRedis", "StackExchange.Redis", "Aspire.StackExchange.Redis", "Microsoft.Extensions.Caching.StackExchangeRedis", "Microsoft.Extensions.Caching.Redis"))
        {
            stores.Add("Redis");
        }

        if (Has("AddElasticsearch", "NEST", "Elastic.Clients"))
        {
            stores.Add("Elasticsearch");
        }

        // It has data, and the database is chosen in what the services share.
        if (stores.Count(s => s != "Redis") == 0 && entities.Any(e => e.Store == "Entity Framework"))
        {
            foreach (var (store, packages) in new[] { ("PostgreSQL", new[] { "Npgsql" }), ("SQL Server", ["Microsoft.EntityFrameworkCore.SqlServer"]), ("MySQL", ["Pomelo.EntityFrameworkCore.MySql"]) })
            {
                if (unit.Shared.Any(p => p.Uses(packages)))
                {
                    stores.Insert(0, store);
                }
            }
        }

        return stores;
    }

    private static List<string> Messaging(Unit unit)
    {
        var projects = unit.Projects.Concat(unit.Shared).ToList();
        bool Has(params string[] packages) => projects.Any(p => p.Uses(packages) || packages.Any(x => p.Around.Any(a => a.StartsWith(x, StringComparison.OrdinalIgnoreCase))));
        var by = new List<string>();
        foreach (var (name, packages) in new[]
                 {
                     ("MassTransit", new[] { "MassTransit" }), ("NServiceBus", ["NServiceBus"]), ("CAP", ["DotNetCore.CAP"]), ("Rebus", ["Rebus"]), ("Wolverine", ["WolverineFx", "Wolverine"]), ("EasyNetQ", ["EasyNetQ"]), ("Dapr", ["Dapr."]),
                     ("RabbitMQ", ["RabbitMQ.Client", "Aspire.RabbitMQ", "MassTransit.RabbitMQ", "DotNetCore.CAP.RabbitMQ", "NServiceBus.RabbitMQ", "Rebus.RabbitMq", "WolverineFx.RabbitMQ", "EasyNetQ"]),
                     ("Azure Service Bus", ["Azure.Messaging.ServiceBus", "Microsoft.Azure.ServiceBus", "MassTransit.Azure.ServiceBus", "Rebus.AzureServiceBus", "Aspire.Azure.Messaging.ServiceBus"]),
                     ("Kafka", ["Confluent.Kafka", "MassTransit.Kafka", "DotNetCore.CAP.Kafka", "Aspire.Confluent.Kafka"]),
                 })
        {
            if (Has(packages))
            {
                by.Add(name);
            }
        }

        return by.Count > 0 ? by : ["en memoria o propio"];
    }

    // ---- who answers each call ----
    private static ReadService Answered(ReadService service, List<CallsReader.Asked> asked, List<ReadService> services, Dictionary<string, string> hosts)
    {
        var calls = new List<ReadCall>();
        var doubts = service.Doubts.ToList();
        foreach (var ask in asked)
        {
            if (ask.Protocol == "gRPC")
            {
                var server = services.FirstOrDefault(s => s.Name != service.Name && s.Endpoints.Any(e => e.Method == "gRPC" && e.Route.StartsWith(ask.Route + "/", StringComparison.Ordinal)));
                if (calls.All(c => c.What != ask.Route))
                {
                    calls.Add(new ReadCall("gRPC", ask.Route, server?.Name, ask.At, Certainty.Sure));
                }

                continue;
            }

            if (ask.Route.Replace(CodeText.Unknown, string.Empty, StringComparison.Ordinal).Trim('/').Length == 0)
            {
                doubts.Add(new Doubt("calls", "Llama a una dirección que no está escrita en el código", "It calls an address that isn't written in the code", ask.Code, ask.At));
                continue;
            }

            var named = hosts.GetValueOrDefault(ask.Host);
            var others = services.Where(s => s.Name != service.Name && (named is null || s.Name == named)).ToList();
            IReadOnlyList<string> several = [];
            var fits = Best(ask.Method, ask.Route, others, ask.Host, ref several);
            // Through a gateway: /catalog-service/products reaches /products; /api/v1/b/basket, /api/v1/basket.
            var parts = ask.Route.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; fits is null && i < parts.Length - 1 && i < 4; i++)
            {
                if (parts[i].StartsWith('{'))
                {
                    continue;
                }

                fits = Best(ask.Method, "/" + string.Join('/', parts.Where((_, at) => at != i)), others, ask.Host + " " + parts[i], ref several);
            }

            calls.Add(new ReadCall("HTTP", $"{ask.Method} {ask.Route}", fits ?? named, ask.At, named is not null ? Certainty.Sure : Certainty.Deduced) { OneOf = fits is null && named is null && several.Count > 1 ? several : null });
        }

        // It keeps nothing and tells nothing: it puts together what others answer.
        var door = service is { Kind: ReadKind.Service, Host: null, Entities.Count: 0, Endpoints.Count: > 0, Publishes.Count: 0, Listens.Count: 0, Stores.Count: 0 } && calls.Select(c => c.Target).OfType<string>().Distinct(StringComparer.Ordinal).Count() > 1;
        return service with { Calls = calls, Doubts = doubts, Kind = door ? ReadKind.Gateway : service.Kind };
    }

    // An answer nobody waits for: the event is only an event.
    private static IEnumerable<ReadService> Settled(List<ReadService> services)
    {
        var asked = services.SelectMany(s => s.Publishes).Where(p => p.Question).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var told = services.SelectMany(s => s.Publishes).Where(p => !p.Question).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        return services.Select(s => s with { Listens = [.. s.Listens.Select(l => l with { Question = asked.Contains(l.Name) || l.Question && !told.Contains(l.Name) })] });
    }

    // Ways of keeping data that aren't read: said, so nobody believes there's nothing more.
    private static void Unread(SystemSources sources, Unit unit, List<Doubt> doubts)
    {
        var names = unit.Trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>());
        if (names.FirstOrDefault(u => u.Name?.ToString() is { } name && FactStore().IsMatch(name)) is { } facts)
        {
            doubts.Add(new Doubt("data", "Guarda hechos (event sourcing), no datos: sus agregados no se leen, y Stratum no genera esa forma de guardar", "It keeps facts (event sourcing), not data: its aggregates aren't read, and Stratum doesn't generate that way of keeping them", CodeText.Line(facts), sources.Place(facts)));
        }

        var written = unit.Trees.Where(t => !t.FilePath.Replace('\\', '/').Contains("/Migrations/", StringComparison.OrdinalIgnoreCase)).SelectMany(t => t.GetRoot().DescendantNodes()).Where(n => n is LiteralExpressionSyntax { Token.Value: string text } && Sql().IsMatch(text) || n is InterpolatedStringExpressionSyntax made && Sql().IsMatch(string.Concat(made.Contents.OfType<InterpolatedStringTextSyntax>().Select(t => t.TextToken.ValueText)))).ToList();
        if (written.Count > 0)
        {
            doubts.Add(new Doubt("data", written.Count == 1 ? "Tiene una consulta SQL escrita a mano: no se lee qué tablas toca" : $"Tiene {written.Count} consultas SQL escritas a mano: no se lee qué tablas tocan",
                written.Count == 1 ? "It has one SQL query written by hand: which tables it touches isn't read" : $"It has {written.Count} SQL queries written by hand: which tables they touch isn't read", CodeText.Line(written[0]), sources.Place(written[0])));
        }
    }

    [GeneratedRegex(@"^(EventStore\.Client|KurrentDB|SqlStreamStore|Eventuous|Marten\.Events)")]
    private static partial Regex FactStore();

    [GeneratedRegex(@"^\s*(SELECT\s[\s\S]+\sFROM\s|INSERT\s+INTO\s|UPDATE\s[\s\S]+\sSET\s|DELETE\s+FROM\s|EXEC(UTE)?\s)", RegexOptions.IgnoreCase)]
    private static partial Regex Sql();

    private static bool Identity(Unit unit) =>
        unit.Projects.Any(p => p.Uses("Duende.IdentityServer", "IdentityServer4", "OpenIddict")) && !unit.Projects.All(p => p.Uses("IdentityServer4.AccessTokenValidation"))
        || unit.Trees.Any(t => t.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Any(n => n.Identifier.ValueText is "AddIdentityServer" or "AddOpenIddict" or "UserManager" or "SignInManager"));

    // The names of its databases: AddNpgsqlDbContext<OrderingContext>("orderingdb"), or "Database=OrderingDb" in its settings.
    // Only the name: what goes with it (users, passwords) isn't kept anywhere.
    private static List<string> Databases(SystemSources sources, Unit unit)
    {
        var names = new List<string>();
        foreach (var call in unit.Trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()))
        {
            if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && AspireData().IsMatch(name) && call.ArgumentList.Arguments is [var first, ..] && CodeText.Text(first.Expression, sources) is var database && database.Length > 0 && database != CodeText.Unknown)
            {
                names.Add(database);
            }
        }

        foreach (var file in unit.Host is not null ? [] : new[] { "appsettings.json", "appsettings.Development.json" }.Select(f => Path.Combine(Path.GetDirectoryName(unit.Project.File)!, f)).Where(File.Exists))
        {
            try
            {
                names.AddRange(DatabaseName().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value.Trim()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Without it.
            }
        }

        return [.. names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    [GeneratedRegex("^Add(Azure)?(Npgsql|SqlServer|MySql|MongoDB|Oracle|Cosmos)\\w*$")]
    private static partial Regex AspireData();

    [GeneratedRegex("(?:Database|Initial Catalog)\\s*=\\s*([^;\"]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseName();

    // The one whose route is most alike; between two that are the same, the one called like who asks (CatalogService → Catalog).
    private static string? Best(string method, string route, IEnumerable<ReadService> services, string clue, ref IReadOnlyList<string> several)
    {
        var fits = services.Select(s => (s.Name, Points: s.Endpoints.Where(e => e.Method == method).Select(e => CallsReader.Fits(route, e.Route)).DefaultIfEmpty(0).Max(), Clue: Clue(s, clue))).Where(f => f.Points > 1)
            .OrderByDescending(f => f.Clue).ThenByDescending(f => f.Points).ToList();
        several = several.Count > 0 ? several : [.. fits.Select(f => f.Name)];
        return fits.Count == 0 ? null : fits.Count == 1 || fits[0].Clue || fits[0].Points > fits[1].Points ? fits[0].Name : null;
    }

    private static bool Clue(ReadService service, string clue)
    {
        var name = service.Name.Split('.')[0];
        return name.Length > 2 && clue.Contains(name.EndsWith('s') || name.EndsWith("ing", StringComparison.Ordinal) ? name[..^(name.EndsWith('s') ? 1 : 3)] : name, StringComparison.OrdinalIgnoreCase);
    }

    // builder.AddProject<Projects.Catalog_API>("catalog-api") in the AppHost: who is http://catalog-api.
    private static Dictionary<string, string> Aspire(SystemSources sources, List<Unit> units)
    {
        var hosts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var call in sources.Projects.Where(p => p.AppHost).SelectMany(p => p.Trees).SelectMany(t => t.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()))
        {
            if (call.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "AddProject", TypeArgumentList.Arguments: [var project] } } && call.ArgumentList.Arguments is [var name, ..]
                && units.FirstOrDefault(u => u.Host is null && u.Project.Name.Replace('.', '_').Replace('-', '_') == CodeText.NameOf(project)) is { } unit)
            {
                hosts.TryAdd(CodeText.Text(name.Expression, sources), unit.Name);
            }
        }

        // docker-compose and the like: http://catalog.api, http://catalog-api
        foreach (var unit in units.Where(u => u.Host is null))
        {
            hosts.TryAdd(unit.Project.Name.Replace('.', '-'), unit.Name);
            hosts.TryAdd(unit.Project.Name, unit.Name);
        }

        return hosts;
    }

    private static string Name(string root)
    {
        var solution = Directory.EnumerateFiles(root, "*.sln*").Concat(Directory.Exists(Path.Combine(root, "src")) ? Directory.EnumerateFiles(Path.Combine(root, "src"), "*.sln*") : [])
            .Where(f => Path.GetExtension(f) is ".sln" or ".slnx").OrderBy(f => f.Length).FirstOrDefault();
        return Path.GetFileNameWithoutExtension(solution) is { Length: > 0 } name ? name : new DirectoryInfo(root).Name;
    }

    // Read from its files, without calling git.
    private static string? Commit(string root)
    {
        try
        {
            for (var at = new DirectoryInfo(root); at is not null; at = at.Parent)
            {
                var git = Path.Combine(at.FullName, ".git");
                if (!Directory.Exists(git))
                {
                    continue;
                }

                var head = File.ReadAllText(Path.Combine(git, "HEAD")).Trim();
                if (!head.StartsWith("ref: ", StringComparison.Ordinal))
                {
                    return head;
                }

                var file = Path.Combine(git, head[5..]);
                return File.Exists(file) ? File.ReadAllText(file).Trim()
                    : File.Exists(Path.Combine(git, "packed-refs")) ? File.ReadLines(Path.Combine(git, "packed-refs")).FirstOrDefault(l => l.EndsWith(" " + head[5..], StringComparison.Ordinal))?.Split(' ')[0] : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without it.
        }

        return null;
    }

    [GeneratedRegex(@"[.\-](API|WebAPI|Web\.API|Grpc|Service|Host|Server|HttpApi\.Host)$", RegexOptions.IgnoreCase)]
    private static partial Regex Suffix();

    [GeneratedRegex(@"^/$|^/(health\w*|hc|alive|liveness|readiness|ready|error|metrics|openapi|swagger)(/|$)|^/_", RegexOptions.IgnoreCase)]
    private static partial Regex Housekeeping();
}
