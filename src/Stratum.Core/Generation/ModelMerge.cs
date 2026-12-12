using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>The merged model of a service, or why there isn't one yet.</summary>
public sealed record ModelMergeResult(ServiceDefinition? Merged, string? MergedJson, IReadOnlyList<MergeConflict> Conflicts, string? Problem)
{
    public bool Ok => Merged is not null && Problem is null;
}

/// <summary>
/// stratum.json of two branches, merged by meaning (<see cref="JsonMerge"/>), with what the model knows besides:
/// a property one side renamed (pendingRenames) is the same property on the other side, and stratumVersion is the
/// newer one. The result has to be a valid model (an enum one side deleted and the other uses: a problem to decide).
/// </summary>
public static partial class ModelMerge
{
    public static ModelMergeResult Merge(string? common, string ours, string theirs, MergePreference prefer = MergePreference.None)
    {
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(theirs);
        JsonObject? commonNode;
        JsonObject oursNode;
        JsonObject theirsNode;
        try
        {
            commonNode = string.IsNullOrWhiteSpace(common) ? null : JsonNode.Parse(common) as JsonObject;
            oursNode = JsonNode.Parse(ours) as JsonObject ?? throw new StratumException("HEAD: no es un objeto JSON");
            theirsNode = JsonNode.Parse(theirs) as JsonObject ?? throw new StratumException("lo que entra: no es un objeto JSON");
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or StratumException)
        {
            return new ModelMergeResult(null, null, [], $"{ServiceGenerator.DefinitionFileName} no se puede leer: {ex.Message}");
        }

        // A rename on one side applies to the other side's (and the common) version of the property: then the merge
        // sees one property renamed, not one deleted and another added.
        foreach (var rename in NewRenames(commonNode, theirsNode))
        {
            Rename(oursNode, rename);
            Rename(commonNode, rename);
        }

        foreach (var rename in NewRenames(commonNode, oursNode))
        {
            Rename(theirsNode, rename);
            Rename(commonNode, rename);
        }

        // Both upgraded Stratum: the newer one (its packages are what Directory.Packages.props keeps).
        if (oursNode["stratumVersion"]?.GetValue<string>() is { } oursVersion && theirsNode["stratumVersion"]?.GetValue<string>() is { } theirsVersion
            && oursVersion != theirsVersion)
        {
            var newer = Newer(oursVersion, theirsVersion);
            oursNode["stratumVersion"] = newer;
            theirsNode["stratumVersion"] = newer;
        }

        var result = JsonMerge.Merge(commonNode, oursNode, theirsNode, prefer);
        if (result.Conflicts.Count > 0 && prefer == MergePreference.None)
        {
            return new ModelMergeResult(null, null, result.Conflicts, null);
        }

        var json = result.Merged?.ToJsonString() ?? "{}";
        try
        {
            var merged = ServiceGenerator.Deserialize(json);
            ModelRules.Validate(merged);
            return new ModelMergeResult(merged, ServiceGenerator.Serialize(merged), result.Conflicts, null);
        }
        catch (Exception ex) when (ex is StratumException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            return new ModelMergeResult(null, null, result.Conflicts, "El modelo fusionado no es válido: " + ex.Message);
        }
    }

    private sealed record Renamed(string Entity, string From, string To);

    private static IEnumerable<Renamed> NewRenames(JsonObject? common, JsonObject side)
    {
        var before = Renames(common).ToHashSet();
        return Renames(side).Where(r => !before.Contains(r)).ToList();
    }

    private static IEnumerable<Renamed> Renames(JsonObject? definition) =>
        (definition?["pendingRenames"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(r => (Entity: Value(r, "entity"), From: Value(r, "from"), To: Value(r, "to")))
            .Where(r => r.Entity is not null && r.From is not null && r.To is not null)
            .Select(r => new Renamed(r.Entity!, r.From!, r.To!));

    /// <summary>The property of that entity (or item type) gets its new name, if it still has the old one.</summary>
    private static void Rename(JsonObject? definition, Renamed rename)
    {
        foreach (var owner in new[] { "entities", "types" }.SelectMany(list => definition?[list] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Value(owner, "name") != rename.Entity || owner["properties"] is not JsonArray properties)
            {
                continue;
            }

            var names = properties.OfType<JsonObject>().Select(p => Value(p, "name")).ToList();
            if (properties.OfType<JsonObject>().FirstOrDefault(p => Value(p, "name") == rename.From) is { } property && !names.Contains(rename.To))
            {
                property["name"] = rename.To;
            }
        }
    }

    private static string? Value(JsonObject node, string field) =>
        node[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Newer(string a, string b) =>
        Version.TryParse(Numeric(a), out var va) && Version.TryParse(Numeric(b), out var vb) ? (va >= vb ? a : b) : string.CompareOrdinal(a, b) >= 0 ? a : b;

    private static string Numeric(string version) => version.Split('-', '+')[0];

    // --- MSBuild files (a service's .csproj and Directory.Packages.props, the AppHost's .csproj) ----------------------

    [GeneratedRegex(@"<(?<name>Stratum\w+)>(?<value>[^<]*)</\k<name>>")]
    private static partial Regex StratumProperty();

    /// <summary>
    /// An MSBuild file both branches changed: HEAD's text, plus the items (packages, references) only the other side
    /// added, plus the &lt;Stratum…&gt; settings only the other side changed (the gateway mode, deploy targets...).
    /// </summary>
    public static string MergeProjectFile(string? common, string ours, string theirs)
    {
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(theirs);
        var text = ProjectFileMerger.MergeItems(ours, theirs) ?? ours;
        var before = Properties(common);
        var mine = Properties(ours);
        foreach (var (name, value) in Properties(theirs))
        {
            before.TryGetValue(name, out var was);
            mine.TryGetValue(name, out var have);
            if (value == was || value == have)
            {
                continue;
            }

            if (have is null)
            {
                // Only the other side has it: before </PropertyGroup> of the first group.
                var close = text.IndexOf("</PropertyGroup>", StringComparison.Ordinal);
                if (close > 0)
                {
                    var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                    text = text.Insert(text.LastIndexOf('\n', close) + 1, $"    <{name}>{value}</{name}>{nl}");
                }
            }
            else if (have == was)
            {
                text = text.Replace($"<{name}>{have}</{name}>", $"<{name}>{value}</{name}>", StringComparison.Ordinal);
            }
        }

        return text;
    }

    private static Dictionary<string, string> Properties(string? text) =>
        text is null ? [] : StratumProperty().Matches(text).GroupBy(m => m.Groups["name"].Value).ToDictionary(g => g.Key, g => g.First().Groups["value"].Value);

    /// <summary>Git's conflict markers left in a text.</summary>
    public static bool HasConflictMarkers(string text) =>
        text.Contains("\n<<<<<<< ", StringComparison.Ordinal) || text.StartsWith("<<<<<<< ", StringComparison.Ordinal)
        || text.Contains("\n>>>>>>> ", StringComparison.Ordinal);
}
