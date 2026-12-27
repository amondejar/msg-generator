using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>One integration event of the system: who publishes it and who reacts to it.</summary>
/// <param name="Publisher">Null when a service listens to an event no service of this system publishes.</param>
public sealed record EventRoute(string Topic, string EventClass, string? Publisher, IReadOnlyList<string> Consumers, string? Problem)
{
    /// <summary>
    /// Who listens with an old copy of the contract that can be updated without breaking anything (1.3): what arrives is
    /// the same, or brings data it doesn't take yet.
    /// </summary>
    public IReadOnlyList<string> Outdated { get; init; } = [];
}

/// <summary>Who publishes and who consumes each event, from the stratum.json files of a system.</summary>
public static class EventMap
{
    public static IReadOnlyList<EventRoute> Build(IEnumerable<ServiceDefinition> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var all = services.ToList();
        var outdated = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var routes = new Dictionary<string, (string EventClass, string? Publisher, List<string> Consumers, string? Problem)>(StringComparer.Ordinal);

        foreach (var service in all.Where(s => s.Messaging is not null))
        {
            foreach (var published in IntegrationEvents.Of(service))
            {
                routes[published.Topic] = (published.EventClass, service.Service.Name, [], null);
            }
        }

        // What each consumer expects against what is published now: says whether a changed contract breaks it or not.
        var impacts = ContractChanges.Check(all);
        foreach (var consumer in all)
        {
            var problems = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (subscription, current, text) in ServicePlanner.CheckSubscriptions(consumer, all))
            {
                var same = current is not null && ContractChanges.SameOnTheWire(current.Properties, subscription.Properties);
                if (!same)
                {
                    problems[subscription.Topic] = Described(consumer, subscription, text, impacts);
                }

                if (same || (current is not null && !impacts.Any(i => i.Breaking && i.Consumer == consumer.Service.Name && i.EventClass == subscription.EventClass)))
                {
                    (outdated.TryGetValue(subscription.Topic, out var names) ? names : outdated[subscription.Topic] = []).Add(consumer.Service.Name);
                }
            }

            foreach (var subscription in consumer.Subscriptions ?? [])
            {
                if (!routes.TryGetValue(subscription.Topic, out var route))
                {
                    route = (subscription.EventClass, null, [], $"Ningún servicio del sistema publica {subscription.Topic}");
                    routes[subscription.Topic] = route;
                }

                route.Consumers.Add(consumer.Service.Name);
                var publisher = all.FirstOrDefault(s => s.Service.Name == subscription.Service);
                if (publisher?.Messaging is { } published && consumer.Messaging is { } consuming && published.Broker != consuming.Broker)
                {
                    problems.TryAdd(subscription.Topic, $"{published.Broker} en {publisher.Service.Name} y {consuming.Broker} aquí: no le llegarán (mismo broker en los dos)");
                }
                if (problems.TryGetValue(subscription.Topic, out var problem))
                {
                    var text = $"{consumer.Service.Name}: {problem}";
                    routes[subscription.Topic] = route with { Problem = route.Problem is null ? text : $"{route.Problem}; {text}" };
                }
            }
        }

        return [.. routes
            .Select(r => new EventRoute(r.Key, r.Value.EventClass, r.Value.Publisher, r.Value.Consumers, r.Value.Problem) { Outdated = outdated.GetValueOrDefault(r.Key) ?? [] })
            .OrderBy(r => r.Topic, StringComparer.Ordinal)];
    }

    /// <summary>"Catalog ha cambiado los datos de ProductUpdated", with whether that breaks it and what.</summary>
    private static string Described(ServiceDefinition consumer, Subscription subscription, string problem, IReadOnlyList<ContractImpact> impacts)
    {
        var mine = impacts.Where(i => i.Consumer == consumer.Service.Name && i.EventClass == subscription.EventClass && !i.Gone).ToList();
        if (mine.Count == 0)
        {
            return problem;
        }

        var broken = mine.Where(i => i.Breaking && i.Field is not null).Select(i => i.Field!).Distinct().ToList();
        return broken.Count > 0
            ? $"{problem}: se rompe ({string.Join(", ", broken)}); stratum events check"
            : $"{problem}: compatible (datos nuevos que aún no recoge)";
    }
}
