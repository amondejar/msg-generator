using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Stratum.Core.Generation;
using Stratum.Core.Model;

namespace Stratum.Core.Adopt;

/// <summary>What came out of asking the original and the copy the same (1.5).</summary>
public sealed record CompareResult(DateTimeOffset At, IReadOnlyList<ComparedEndpoint> Endpoints);

[JsonConverter(typeof(JsonStringEnumConverter<ComparedState>))]
public enum ComparedState
{
    Same,
    Different,

    /// <summary>The copy doesn't have it yet.</summary>
    Pending,

    /// <summary>It couldn't be asked: the reason is said.</summary>
    NotAsked,
}

/// <param name="Rows">Rows (or answers) that were compared.</param>
/// <param name="Es">What happened, in words.</param>
public sealed record ComparedEndpoint(string Method, string Route, ComparedState State, int Rows, string Es, string En, IReadOnlyList<Difference> Differences);

/// <param name="Row">The id of the original.</param>
public sealed record Difference(string Row, string Field, string? Original, string? Copy);

/// <summary>What brought the data of the original to the copy.</summary>
public sealed record LoadedEntity(string Entity, int Brought, int Already, IReadOnlyList<string> Errors);

/// <summary>Where both are. The values of the headers aren't kept anywhere.</summary>
/// <param name="Query">What the original asks for in every call (api-version=1.0).</param>
public sealed record CompareSites(Uri Original, Uri Copy, string? Query = null, string? OriginalAuthorization = null, string? CopyAuthorization = null)
{
    /// <summary>What to put in the routes that ask for something: name → Shirt, for /items/by/{name}.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Asks the original and its copy the same and says what's different (1.5). The original is only read: every call to it is a
/// GET. The rows are matched by the id they had (<see cref="AdoptCopy.OriginalId"/>).
/// </summary>
public sealed partial class AdoptCompare(CopyPlan plan, ServiceDefinition definition, CompareSites sites, HttpClient http)
{
    private const int MostRows = 1000, MostDifferences = 30;

    private readonly Dictionary<string, List<JsonObject>> copies = new(StringComparer.Ordinal);

    public async Task<CompareResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<ComparedEndpoint>();
        var ids = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var endpoint in plan.Endpoints.Where(e => e.Method == "GET").OrderBy(e => e.Way).DistinctBy(e => (e.Method, e.Route)).OrderBy(e => e.Verb != "list"))
        {
            ComparedEndpoint result;
            try
            {
                result = endpoint switch
                {
                    { Way: CopyWay.Generated, Verb: "list" } => await ListAsync(endpoint, ids, cancellationToken).ConfigureAwait(false),
                    { Way: CopyWay.Generated } => await OneAsync(endpoint, ids, cancellationToken).ConfigureAwait(false),
                    _ => await OwnAsync(endpoint, cancellationToken).ConfigureAwait(false),
                };
            }
            catch (AskException ex)
            {
                result = new ComparedEndpoint(endpoint.Method, endpoint.Route, ComparedState.NotAsked, 0, ex.Message, ex.En, []);
            }

            results.Add(result);
        }

        return new CompareResult(DateTimeOffset.UtcNow, results);
    }

    private async Task<ComparedEndpoint> ListAsync(CopyEndpoint endpoint, Dictionary<string, List<string>> ids, CancellationToken cancellationToken)
    {
        var entity = plan.Entities.First(e => e.Name == endpoint.Entity);
        var original = await RowsAsync(endpoint.Route, cancellationToken).ConfigureAwait(false);
        var copy = await CopiesAsync(entity.Name, cancellationToken).ConfigureAwait(false);
        ids[entity.Name] = [.. original.Select(r => IdOf(r, entity)).OfType<string>()];
        if (original.Count > 0 && ids[entity.Name].Count == 0)
        {
            throw new AskException("su lista no trae el identificador de cada fila: no se sabe cuál es cuál", "its list doesn't give the id of each row: there's no knowing which is which");
        }

        var differences = new List<Difference>();
        int missing = 0, compared = 0;
        foreach (var row in original)
        {
            var id = IdOf(row, entity);
            var same = id is null ? null : copy.FirstOrDefault(c => Text(Get(c, AdoptCopy.OriginalId)) == id);
            if (same is null)
            {
                missing++;
                continue;
            }

            compared = Math.Max(compared, await FieldsAsync(entity, id!, row, same, differences, cancellationToken).ConfigureAwait(false));
        }

        Something(compared, original.Count - missing, entity);

        var known = original.Select(r => IdOf(r, entity)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var extra = original.Count >= MostRows ? 0 : copy.Count(c => Text(Get(c, AdoptCopy.OriginalId)) is not { } id || !known.Contains(id));
        var es = missing == original.Count && missing > 0 ? $"la copia no tiene ninguna de sus {missing} filas: tráelas con stratum adopt load"
            : string.Join(", ", new[] { $"{original.Count - missing} filas comparadas, {compared} de sus {entity.Fields.Count} datos", missing > 0 ? $"faltan {missing} en la copia" : null, extra > 0 ? $"la copia tiene {extra} más" : null, differences.Count > 0 ? $"{differences.Count} datos distintos" : null }.OfType<string>());
        var en = missing == original.Count && missing > 0 ? $"the copy has none of its {missing} rows: bring them with stratum adopt load"
            : string.Join(", ", new[] { $"{original.Count - missing} rows compared, {compared} of their {entity.Fields.Count} fields", missing > 0 ? $"{missing} missing in the copy" : null, extra > 0 ? $"the copy has {extra} more" : null, differences.Count > 0 ? $"{differences.Count} different values" : null }.OfType<string>());
        return new ComparedEndpoint(endpoint.Method, endpoint.Route, missing + extra + differences.Count == 0 ? ComparedState.Same : ComparedState.Different, original.Count - missing, es, en, [.. differences.Take(MostDifferences)]);
    }

    private async Task<ComparedEndpoint> OneAsync(CopyEndpoint endpoint, Dictionary<string, List<string>> ids, CancellationToken cancellationToken)
    {
        var entity = plan.Entities.First(e => e.Name == endpoint.Entity);
        var copy = await CopiesAsync(entity.Name, cancellationToken).ConfigureAwait(false);
        // Without a list to take them from, the ones the copy knows.
        var some = (ids.GetValueOrDefault(entity.Name) ?? [.. copy.Select(c => Text(Get(c, AdoptCopy.OriginalId))).OfType<string>()]).Take(5).ToList();
        if (some.Count == 0)
        {
            throw new AskException("no hay ninguna fila con la que probar", "there's no row to try with");
        }

        var differences = new List<Difference>();
        int rows = 0, compared = 0;
        foreach (var id in some)
        {
            var original = Unwrapped(await AskAsync(sites.Original, With(endpoint.Route, id), true, cancellationToken).ConfigureAwait(false));
            var known = copy.FirstOrDefault(c => Text(Get(c, AdoptCopy.OriginalId)) == id);
            if (original is not JsonObject row || known is null)
            {
                differences.Add(new Difference(id, "(fila)", original is null ? null : "está", known is null ? null : "está"));
                continue;
            }

            var same = await AskAsync(sites.Copy, With(endpoint.CopyRoute, Text(Get(known, "Id"))!), false, cancellationToken).ConfigureAwait(false) as JsonObject;
            rows++;
            compared = Math.Max(compared, await FieldsAsync(entity, id, row, same ?? [], differences, cancellationToken).ConfigureAwait(false));
        }

        Something(compared, rows, entity);

        return new ComparedEndpoint(endpoint.Method, endpoint.Route, differences.Count == 0 ? ComparedState.Same : ComparedState.Different, rows,
            differences.Count == 0 ? $"{rows} filas iguales, en {compared} de sus {entity.Fields.Count} datos" : $"{rows} filas, {differences.Count} datos distintos", differences.Count == 0 ? $"{rows} equal rows, in {compared} of their {entity.Fields.Count} fields" : $"{rows} rows, {differences.Count} different values", [.. differences.Take(MostDifferences)]);
    }

    // Nothing in common isn't "the same".
    private static void Something(int compared, int rows, CopyEntity entity)
    {
        if (rows > 0 && compared == 0)
        {
            throw new AskException($"lo que devuelve el original no tiene ningún dato con el nombre de los de {entity.Original}: compáralo a mano", $"what the original answers has no field named like the ones of {entity.Original}: compare it by hand");
        }
    }

    // One written by hand: the same route in the copy. The whole answer is compared, but for the ids, that aren't the same.
    private async Task<ComparedEndpoint> OwnAsync(CopyEndpoint endpoint, CancellationToken cancellationToken)
    {
        var route = Filled(endpoint.CopyRoute);
        if (IdPiece().Match(route) is { Success: true } unknown)
        {
            var name = unknown.Value.Trim('{', '}').Split(':', '?', '=')[0];
            throw new AskException($"di qué poner en {{{name}}} (--value {name}=…)", $"say what to put in {{{name}}} (--value {name}=…)");
        }

        JsonNode? copy;
        try
        {
            copy = await AskAsync(sites.Copy, route, false, cancellationToken).ConfigureAwait(false);
        }
        catch (AskException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return new ComparedEndpoint(endpoint.Method, endpoint.Route, ComparedState.Pending, 0, "la copia todavía no lo tiene (escríbelo con la misma ruta)", "the copy doesn't have it yet (write it with the same route)", []);
        }

        var original = await AskAsync(sites.Original, Filled(endpoint.Route), true, cancellationToken).ConfigureAwait(false);
        var differences = new List<Difference>();
        Whole(string.Empty, original, copy, differences);
        return new ComparedEndpoint(endpoint.Method, endpoint.Route, differences.Count == 0 ? ComparedState.Same : ComparedState.Different, 1,
            differences.Count == 0 ? "responde igual (sin contar los identificadores)" : $"{differences.Count} diferencias", differences.Count == 0 ? "answers the same (ids aside)" : $"{differences.Count} differences", [.. differences.Take(MostDifferences)]);
    }

    private static void Whole(string at, JsonNode? original, JsonNode? copy, List<Difference> differences)
    {
        if (differences.Count > MostDifferences || at.Length > 0 && Identifier().IsMatch(at))
        {
            return;
        }

        switch (original, copy)
        {
            case (JsonObject a, JsonObject b):
                foreach (var name in a.Select(p => p.Key).Concat(b.Select(p => p.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    Whole(at.Length == 0 ? name : $"{at}.{name}", Get(a, name), Get(b, name), differences);
                }

                break;
            case (JsonArray a, JsonArray b):
                if (a.Count != b.Count)
                {
                    differences.Add(new Difference(string.Empty, at.Length == 0 ? "(lista)" : at, $"{a.Count} elementos", $"{b.Count} elementos"));
                    return;
                }

                for (var i = 0; i < a.Count; i++)
                {
                    Whole($"{at}[{i}]", a[i], b[i], differences);
                }

                break;
            default:
                if (!Alike(original, copy, null))
                {
                    differences.Add(new Difference(string.Empty, at, Text(original), Text(copy)));
                }

                break;
        }
    }

    private async Task<int> FieldsAsync(CopyEntity entity, string id, JsonObject original, JsonObject copy, List<Difference> differences, CancellationToken cancellationToken)
    {
        var made = definition.Entities.First(e => e.Name == entity.Name);
        var compared = 0;
        foreach (var (from, to) in entity.Fields)
        {
            if (!Has(original, from))
            {
                continue;   // it doesn't give it: nothing to compare
            }

            compared++;
            var (a, b) = (Get(original, from), Get(copy, to));
            var property = made.Properties.FirstOrDefault(p => p.Name == to);
            if (entity.References.TryGetValue(from, out var target))
            {
                var pointed = Text(b) is { } guid ? (await CopiesAsync(target, cancellationToken).ConfigureAwait(false)).FirstOrDefault(c => Text(Get(c, "Id")) == guid) : null;
                b = pointed is null ? null : Get(pointed, AdoptCopy.OriginalId)?.DeepClone();
                if (Text(a) is null or "0" && b is null)
                {
                    continue;
                }
            }

            if (!Alike(a, b, property))
            {
                differences.Add(new Difference(id, from, Text(a), Text(b)));
            }
        }

        return compared;
    }

    /// <summary>Whether two values say the same: 10 and 10.00, a date in two ways, an enum by its name or by its number.</summary>
    private bool Alike(JsonNode? a, JsonNode? b, PropertyDefinition? property) => Alike(a, b, property, definition);

    private static bool Alike(JsonNode? a, JsonNode? b, PropertyDefinition? property, ServiceDefinition? definition = null)
    {
        if (a is JsonArray x)
        {
            return b is JsonArray y && x.Count == y.Count && x.Zip(y).All(p => Alike(p.First, p.Second, property, definition));
        }

        if (a is JsonObject o)
        {
            // A piece of it: what both have. The copy has fewer (no ids inside).
            var type = definition?.Types?.FirstOrDefault(t => t.Name == property?.Of);
            return b is JsonObject c && c.All(p => !Has(o, p.Key) || Alike(Get(o, p.Key), p.Value, type?.Properties.FirstOrDefault(t => t.Name.Equals(p.Key, StringComparison.OrdinalIgnoreCase)), definition));
        }

        var (left, right) = (Text(a), Text(b));
        if (left == right || string.IsNullOrEmpty(left) && string.IsNullOrEmpty(right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (property?.Enum is { } name && definition?.Enums?.FirstOrDefault(e => e.Name == name) is { } values)
        {
            return left.Equals(right, StringComparison.OrdinalIgnoreCase) || int.TryParse(left, out var at) && values.Values.ElementAtOrDefault(at)?.Equals(right, StringComparison.OrdinalIgnoreCase) == true;
        }

        return decimal.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && decimal.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? m == n
            : left.Length > 9 && left[4] == '-' && DateTimeOffset.TryParse(left, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) && DateTimeOffset.TryParse(right, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e2)
                && Math.Abs((d - e2).TotalMilliseconds) < 1;
    }

    // ---- bringing the data ----

    /// <summary>
    /// Brings to the copy, through its API, the rows the original's lists give. Only the ones it doesn't have; first the ones
    /// others point to. For trying the copy, not for moving the system: what a list doesn't give, doesn't come.
    /// </summary>
    public async Task<IReadOnlyList<LoadedEntity>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!sites.Copy.IsLoopback)
        {
            throw new StratumException($"Solo se llevan datos a una copia que esté en este equipo (localhost), no a {sites.Copy}.");
        }

        if (sites.Copy.Authority == sites.Original.Authority)
        {
            throw new StratumException("El original y la copia son la misma dirección: en el original no se escribe nada.");
        }

        var loaded = new List<LoadedEntity>();
        var pending = plan.Endpoints.Where(e => e is { Way: CopyWay.Generated, Verb: "list" }).ToList();
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var next = pending.FirstOrDefault(p => definition.Entities.First(e => e.Name == p.Entity).References.All(r => r.References == p.Entity || done.Contains(r.References!) || pending.All(x => x.Entity != r.References))) ?? pending[0];
            pending.Remove(next);
            done.Add(next.Entity!);
            loaded.Add(await LoadAsync(next, cancellationToken).ConfigureAwait(false));
        }

        return loaded;
    }

    private async Task<LoadedEntity> LoadAsync(CopyEndpoint endpoint, CancellationToken cancellationToken)
    {
        var entity = plan.Entities.First(e => e.Name == endpoint.Entity);
        var made = definition.Entities.First(e => e.Name == endpoint.Entity);
        var errors = new List<string>();
        int brought = 0, already = 0;
        List<JsonObject> rows;
        try
        {
            rows = await RowsAsync(endpoint.Route, cancellationToken).ConfigureAwait(false);
            var known = (await CopiesAsync(entity.Name, cancellationToken).ConfigureAwait(false)).Select(c => Text(Get(c, AdoptCopy.OriginalId))).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (IdOf(row, entity) is not { } id)
                {
                    errors.Add("una fila no trae su Id");
                    continue;
                }

                if (known.Contains(id))
                {
                    already++;
                    continue;
                }

                var body = new JsonObject { [Camel(AdoptCopy.OriginalId)] = IdNode(row, entity)!.DeepClone() };
                foreach (var (from, to) in entity.Fields.Where(f => Has(row, f.Key)))
                {
                    var property = made.Properties.FirstOrDefault(p => p.Name == to);
                    var value = Get(row, from);
                    if (entity.References.TryGetValue(from, out var target))
                    {
                        var original = Text(value);
                        value = original is null ? null : Get((await CopiesAsync(target, cancellationToken).ConfigureAwait(false)).FirstOrDefault(c => Text(Get(c, AdoptCopy.OriginalId)) == original) ?? [], "Id");
                    }

                    body[Camel(to)] = Converted(value, property);
                }

                using var request = Request(HttpMethod.Post, sites.Copy, endpoint.CopyRoute, null, sites.CopyAuthorization);
                request.Content = JsonContent.Create(body);
                using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    brought++;
                }
                else
                {
                    var why = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    errors.Add($"{id}: {(int)response.StatusCode} {(why.Length > 300 ? why[..300] + "…" : why)}");
                }
            }
        }
        catch (AskException ex)
        {
            errors.Add(ex.Message);
        }

        copies.Remove(entity.Name);
        return new LoadedEntity(entity.Name, brought, already, errors);
    }

    private JsonNode? Converted(JsonNode? value, PropertyDefinition? property)
    {
        if (value is null || property is null)
        {
            return value?.DeepClone();
        }

        if (value is JsonArray list)
        {
            return new JsonArray([.. list.Select(v => Converted(v, property))]);
        }

        if (value is JsonObject inside && definition.Types?.FirstOrDefault(t => t.Name == property.Of) is { } type)
        {
            return new JsonObject(type.Properties.Where(p => Has(inside, p.Name)).Select(p => KeyValuePair.Create(Camel(p.Name), Converted(Get(inside, p.Name), p))));
        }

        // Many systems give an enum as its number; Stratum, as its name.
        return property.Enum is { } name && int.TryParse(Text(value), out var at) && definition.Enums?.FirstOrDefault(e => e.Name == name)?.Values.ElementAtOrDefault(at) is { } said ? JsonValue.Create(said)
            : property.Type == "datetime" && Text(value) is { Length: > 9 } date && DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? JsonValue.Create(when) : value.DeepClone();
    }

    // ---- asking ----
    private async Task<List<JsonObject>> CopiesAsync(string entity, CancellationToken cancellationToken)
    {
        if (copies.TryGetValue(entity, out var known))
        {
            return known;
        }

        var route = "/api/v1/" + EntityCodeGen.Kebab(definition.Entities.First(e => e.Name == entity).Plural);
        var rows = new List<JsonObject>();
        for (var page = 1; page <= 100; page++)
        {
            var answer = await AskAsync(sites.Copy, route, false, cancellationToken, $"page={page}&pageSize=100").ConfigureAwait(false);
            var some = Items(answer);
            rows.AddRange(some);
            if (some.Count < 100)
            {
                break;
            }
        }

        return copies[entity] = rows;
    }

    /// <summary>The rows of a list of the original, following its pages when it says how many there are.</summary>
    private async Task<List<JsonObject>> RowsAsync(string route, CancellationToken cancellationToken)
    {
        var first = await AskAsync(sites.Original, route, true, cancellationToken).ConfigureAwait(false);
        var rows = Items(first);
        if (first is not JsonObject whole || Pages(whole) is not var (total, index, size, at) || total <= rows.Count || rows.Count == 0)
        {
            return rows;
        }

        for (var page = at + 1; rows.Count < Math.Min(total, MostRows); page++)
        {
            var more = Items(await AskAsync(sites.Original, route, true, cancellationToken, $"{index}={page}&{size}={rows.Count / (page - at)}").ConfigureAwait(false));
            var ids = rows.Select(r => r.ToJsonString()).ToHashSet(StringComparer.Ordinal);
            var news = more.Where(m => !ids.Contains(m.ToJsonString())).ToList();
            if (news.Count == 0)
            {
                break;
            }

            rows.AddRange(news);
        }

        return rows;
    }

    private static (int Total, string Index, string Size, int At)? Pages(JsonObject whole)
    {
        string? Name(params string[] names) => whole.FirstOrDefault(p => names.Contains(p.Key, StringComparer.OrdinalIgnoreCase)).Key;
        var (total, index, size) = (Name("count", "totalCount", "total", "totalItems", "totalResults", "rowCount"), Name("pageIndex", "page", "pageNumber", "currentPage"), Name("pageSize", "size", "limit", "perPage"));
        return total is not null && index is not null && size is not null && int.TryParse(Text(whole[total]), out var n) && int.TryParse(Text(whole[index]), out var at) ? (n, index, size, at) : null;
    }

    // [ … ], { items: [ … ] }, { products: { data: [ … ] } }: the first list of objects.
    private static List<JsonObject> Items(JsonNode? answer) => answer switch
    {
        JsonArray list => [.. list.OfType<JsonObject>()],
        JsonObject whole => whole.Select(p => p.Value).OfType<JsonArray>().FirstOrDefault(l => l.Count == 0 || l[0] is JsonObject) is { } inside ? Items(inside) : whole.Select(p => p.Value).OfType<JsonObject>().Select(Items).FirstOrDefault(l => l.Count > 0) ?? [],
        _ => [],
    };

    // { product: { id: … } } → the product.
    private static JsonNode? Unwrapped(JsonNode? answer) => answer is JsonObject whole && !Has(whole, "Id") && whole.Count == 1 && whole.First().Value is JsonObject inside ? inside : answer;

    private async Task<JsonNode?> AskAsync(Uri site, string route, bool original, CancellationToken cancellationToken, string? query = null)
    {
        using var request = Request(HttpMethod.Get, site, route, string.Join('&', new[] { original ? sites.Query : null, query }.Where(q => !string.IsNullOrEmpty(q))), original ? sites.OriginalAuthorization : sites.CopyAuthorization);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var who = original ? "el original" : "la copia";
        if (!response.IsSuccessStatusCode)
        {
            var needs = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? $" (pide permiso: pon {(original ? OriginalVariable : CopyVariable)} con la cabecera Authorization)" : string.Empty;
            throw new AskException($"{who} responde {(int)response.StatusCode} a {request.RequestUri!.PathAndQuery}{needs}", $"{(original ? "the original" : "the copy")} answers {(int)response.StatusCode} to {request.RequestUri.PathAndQuery}") { Status = response.StatusCode };
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new AskException($"{who} no responde JSON a {request.RequestUri!.PathAndQuery}", $"{(original ? "the original" : "the copy")} doesn't answer JSON to {request.RequestUri.PathAndQuery}");
        }
    }

    public const string OriginalVariable = "STRATUM_ORIGINAL_AUTHORIZATION", CopyVariable = "STRATUM_COPY_AUTHORIZATION";

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new AskException($"no se llega a {request.RequestUri!.GetLeftPart(UriPartial.Authority)}: ¿está arrancado?", $"{request.RequestUri.GetLeftPart(UriPartial.Authority)} can't be reached: is it running?");
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri site, string route, string? query, string? authorization)
    {
        var request = new HttpRequestMessage(method, new Uri(site.ToString().TrimEnd('/') + Versioned(route) + (string.IsNullOrEmpty(query) ? string.Empty : "?" + query)));
        if (!string.IsNullOrWhiteSpace(authorization))
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return request;
    }

    // /api/v{version:apiVersion}/orders → /api/v1/orders
    private static string Versioned(string route) => VersionPiece().Replace(route, "1");

    private string Filled(string route) => IdPiece().Replace(Versioned(route), m => sites.Values.TryGetValue(m.Value.Trim('{', '}').Split(':', '?', '=')[0], out var value) ? Uri.EscapeDataString(value) : m.Value);

    private static string With(string route, string id) => IdPiece().Replace(Versioned(route), Uri.EscapeDataString(id), 1);

    // { id: 7 }, { orderId: 7 }, { ordernumber: 7 }
    private static string? IdOf(JsonObject row, CopyEntity entity) => Text(IdNode(row, entity));

    private static JsonNode? IdNode(JsonObject row, CopyEntity entity) => Get(row, "Id") ?? Get(row, entity.Original + "Id") ?? Get(row, entity.Original + "Number");

    private static bool Has(JsonObject row, string name) => row.Any(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static JsonNode? Get(JsonObject row, string name) => row.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string? Text(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        _ => value.ToJsonString(),
    };

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    [GeneratedRegex(@"\{[^}]*version[^}]*\}", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPiece();

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex IdPiece();

    [GeneratedRegex(@"(^|\.|\])(id|\w+Id|originalId|createdAt|updatedAt)$", RegexOptions.IgnoreCase)]
    private static partial Regex Identifier();

    private sealed class AskException(string message, string en) : Exception(message)
    {
        public string En { get; } = en;

        public HttpStatusCode? Status { get; init; }
    }
}
