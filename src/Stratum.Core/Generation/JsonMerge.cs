using System.Text.Json.Nodes;

namespace Stratum.Core.Generation;

/// <summary>Which side wins where both branches changed the same thing differently ("stratum merge --prefer").</summary>
public enum MergePreference
{
    /// <summary>Stop and say what to decide.</summary>
    None,

    /// <summary>What HEAD has (the branch you are on).</summary>
    Ours,

    /// <summary>What comes in (the branch you merge, or the commit a rebase replays).</summary>
    Theirs,
}

/// <summary>Both branches changed <see cref="Path"/> differently. Null: that side deleted it.</summary>
public sealed record MergeConflict(string Path, string? Ours, string? Theirs)
{
    public string Describe() => $"{Path}: HEAD {Show(Ours)} · lo que entra {Show(Theirs)}";

    private static string Show(string? value) =>
        value is null ? "(lo borra)" : value.Length > 80 ? value[..77] + "..." : value;
}

/// <summary>The merged document and what both sides changed differently (taken from the preferred side, if any).</summary>
public sealed record JsonMergeResult(JsonNode? Merged, IReadOnlyList<MergeConflict> Conflicts);

/// <summary>
/// Three-way merge of JSON documents by meaning, not by lines: what only one side changed is taken from it, so two
/// branches that add different entities, properties or enum values merge without a conflict even when git's line merge
/// collides (both append at the end of the same list). Lists of objects are matched by their identity (name, clientId,
/// username...; a subscription by service, entity and event), lists of values as sets keeping their order.
/// </summary>
public static class JsonMerge
{
    /// <summary>Fields that identify an object in a list, first match wins.</summary>
    private static readonly string[] IdentityFields = ["name", "clientId", "username", "alias", "title"];

    public static JsonMergeResult Merge(JsonNode? common, JsonNode? ours, JsonNode? theirs, MergePreference prefer = MergePreference.None)
    {
        var conflicts = new List<MergeConflict>();
        var merged = Merge3(common, ours, theirs, string.Empty, prefer, conflicts);
        return new JsonMergeResult(merged, conflicts);
    }

    private static JsonNode? Merge3(JsonNode? common, JsonNode? ours, JsonNode? theirs, string path, MergePreference prefer, List<MergeConflict> conflicts)
    {
        if (Same(ours, theirs))
        {
            return ours?.DeepClone();
        }

        if (Same(common, ours))
        {
            return theirs?.DeepClone();
        }

        if (Same(common, theirs))
        {
            return ours?.DeepClone();
        }

        if (ours is JsonObject oursObject && theirs is JsonObject theirsObject)
        {
            return MergeObjects(common as JsonObject, oursObject, theirsObject, path, prefer, conflicts);
        }

        if (ours is JsonArray oursArray && theirs is JsonArray theirsArray)
        {
            if (Items(oursArray, theirsArray, common as JsonArray).All(i => i is JsonObject))
            {
                return MergeObjectLists(common as JsonArray, oursArray, theirsArray, path, prefer, conflicts);
            }

            if (Items(oursArray, theirsArray, common as JsonArray).All(i => i is JsonValue or null))
            {
                return MergeValueLists(common as JsonArray, oursArray, theirsArray);
            }
        }

        return Conflict(path, ours, theirs, prefer, conflicts);
    }

    private static JsonObject MergeObjects(JsonObject? common, JsonObject ours, JsonObject theirs, string path, MergePreference prefer, List<MergeConflict> conflicts)
    {
        var result = new JsonObject();
        var keys = ours.Select(p => p.Key).Concat(theirs.Select(p => p.Key).Where(k => !ours.ContainsKey(k))).ToList();
        foreach (var key in keys)
        {
            var merged = Merge3(common?[key], ours[key], theirs[key], Join(path, key), prefer, conflicts);
            if (merged is not null)
            {
                result[key] = merged;
            }
        }

        return result;
    }

    private static JsonArray MergeObjectLists(JsonArray? common, JsonArray ours, JsonArray theirs, string path, MergePreference prefer, List<MergeConflict> conflicts)
    {
        var commonItems = ById(common);
        var oursItems = ById(ours);
        var theirsItems = ById(theirs);
        var result = new JsonArray();

        // In HEAD's order; then what only the other side added, in its order.
        foreach (var (id, ourItem) in oursItems)
        {
            commonItems.TryGetValue(id, out var commonItem);
            var itemPath = $"{path}[{Label(ourItem, id)}]";
            if (!theirsItems.TryGetValue(id, out var theirItem))
            {
                if (commonItem is null)
                {
                    result.Add(ourItem.DeepClone());   // added in HEAD
                }
                else if (!Same(commonItem, ourItem) && Conflict(itemPath, ourItem, null, prefer, conflicts) is { } kept)
                {
                    result.Add(kept);                  // changed in HEAD, deleted by the other side
                }

                continue;                              // deleted by the other side, unchanged in HEAD
            }

            if (Merge3(commonItem, ourItem, theirItem, itemPath, prefer, conflicts) is { } merged)
            {
                result.Add(merged);
            }
        }

        foreach (var (id, theirItem) in theirsItems.Where(t => !oursItems.ContainsKey(t.Key)))
        {
            if (!commonItems.TryGetValue(id, out var commonItem))
            {
                result.Add(theirItem.DeepClone());     // added by the other side
            }
            else if (!Same(commonItem, theirItem) && Conflict($"{path}[{Label(theirItem, id)}]", null, theirItem, prefer, conflicts) is { } kept)
            {
                result.Add(kept);                      // deleted in HEAD, changed by the other side
            }
        }

        return result;
    }

    private static JsonArray MergeValueLists(JsonArray? common, JsonArray ours, JsonArray theirs)
    {
        var commonValues = (common ?? []).Select(Text).ToHashSet(StringComparer.Ordinal);
        var oursValues = ours.Select(Text).ToHashSet(StringComparer.Ordinal);
        var theirsValues = theirs.Select(Text).ToHashSet(StringComparer.Ordinal);
        var result = new JsonArray();
        foreach (var value in ours.Where(v => !commonValues.Contains(Text(v)) || theirsValues.Contains(Text(v))))
        {
            result.Add(value?.DeepClone());
        }

        foreach (var value in theirs.Where(v => !commonValues.Contains(Text(v)) && !oursValues.Contains(Text(v))))
        {
            result.Add(value?.DeepClone());
        }

        return result;
    }

    private static JsonNode? Conflict(string path, JsonNode? ours, JsonNode? theirs, MergePreference prefer, List<MergeConflict> conflicts)
    {
        conflicts.Add(new MergeConflict(path, ours?.ToJsonString(), theirs?.ToJsonString()));
        return (prefer == MergePreference.Theirs ? theirs : ours)?.DeepClone();
    }

    /// <summary>The objects of a list by identity (duplicates: the first one).</summary>
    private static List<KeyValuePair<string, JsonObject>> ByIdList(JsonArray? list)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<KeyValuePair<string, JsonObject>>();
        foreach (var item in (list ?? []).OfType<JsonObject>())
        {
            var id = Identity(item);
            if (seen.Add(id))
            {
                items.Add(new(id, item));
            }
        }

        return items;
    }

    private static OrderedById ById(JsonArray? list) => new(ByIdList(list));

    /// <summary>Its name (or clientId, username...); a subscription or replica by service, entity and event; else all of it.</summary>
    private static string Identity(JsonObject item)
    {
        foreach (var field in IdentityFields)
        {
            if (item[field] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                return $"{field}={text}";
            }
        }

        if (item["service"] is JsonValue service && item["entity"] is JsonValue entity)
        {
            return $"service={service}|entity={entity}|event={item["event"]}";
        }

        return "value=" + item.ToJsonString();
    }

    private static string Label(JsonObject item, string id)
    {
        foreach (var field in IdentityFields)
        {
            if (item[field] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                return text;
            }
        }

        if (item["service"] is JsonValue service && item["entity"] is JsonValue entity)
        {
            return item["event"] is JsonValue eventName ? $"{service}.{entity}.{eventName}" : $"{service}.{entity}";
        }

        return id.Length > 40 ? id[..37] + "..." : id;
    }

    private static IEnumerable<JsonNode?> Items(params JsonArray?[] lists) => lists.SelectMany(l => l ?? []);

    private static string Join(string path, string key) => path.Length == 0 ? key : $"{path}.{key}";

    private static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";

    private static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    /// <summary>A list's objects by identity, iterable in order.</summary>
    private sealed class OrderedById(List<KeyValuePair<string, JsonObject>> items) : IEnumerable<KeyValuePair<string, JsonObject>>
    {
        private readonly Dictionary<string, JsonObject> map = items.ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal);

        public bool ContainsKey(string id) => map.ContainsKey(id);

        public bool TryGetValue(string id, out JsonObject? item) => map.TryGetValue(id, out item);

        public IEnumerator<KeyValuePair<string, JsonObject>> GetEnumerator() => items.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
