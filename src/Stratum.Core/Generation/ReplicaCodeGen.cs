using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>Tokens of the replica templates (the class, its table and the handler that keeps it up to date).</summary>
public static class ReplicaCodeGen
{
    public static Dictionary<string, string> Tokens(ServiceDefinition definition, ReplicaDefinition replica)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(replica);
        var props = replica.Properties;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Publisher"] = replica.Service,
            ["Entity"] = replica.Entity,
            ["Replica"] = replica.Name,
            ["ReplicaPlural"] = replica.Plural,
            ["ReplicaTable"] = Table(replica),
            ["ReplicaProperties"] = string.Join("\n\n", props.Select(p => $"    public {PropertyTypes.EntityCSharp(p)} {p.Name} {{ get; set; }}{PropertyTypes.EntityInitializer(p)}")),
            ["ReplicaConfiguration"] = string.Join("\n", props.Select(Configuration).Where(l => l.Length > 0)),
            ["ReplicaCopy"] = string.Join("\n", props.Select(p => $"            replica.{p.Name} = integrationEvent.{p.Name};")),
            ["ReplicaFields"] = props.Count == 0 ? "only its Id" : string.Join(", ", props.Select(p => p.Name)),
            ["publisher-kebab"] = ServiceName.ToKebab(replica.Service),
            ["ReplicaRoute"] = replica.RouteOrDefault,
            ["ReplicaLoadCopy"] = string.Join("\n", props.Select(p => $"            replica.{p.Name} = row.{p.Name};")),
            ["ReplicaFingerprint"] = Fingerprint(replica),
            ["ReplicaRowParameters"] = string.Join("\n", props.Select(p => $"        {PropertyTypes.EntityCSharp(p)} {p.Name},")),
        };
    }

    /// <summary>
    /// The fields a replica copies, as a short hash: the generated loader keeps the one it was loaded with
    /// (__StratumReplicas) and loads again when they differ (a field added, renamed or retyped).
    /// </summary>
    public static string Fingerprint(ReplicaDefinition replica)
    {
        ArgumentNullException.ThrowIfNull(replica);
        var shape = replica.Service + "." + replica.Entity + ":" + string.Join(",", replica.Properties.Select(p =>
            p.Name + ":" + PropertyTypes.EntityCSharp(p)));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(shape)))[..16];
    }

    /// <summary>The replica's table (replica_customers).</summary>
    public static string Table(ReplicaDefinition replica)
    {
        ArgumentNullException.ThrowIfNull(replica);
        return "replica_" + EntityCodeGen.Kebab(PropertyTypes.Pluralize(replica.Entity)).Replace('-', '_');
    }

    /// <summary>The loaders of the replicas (ReplicaLoading.AddReplicaLoading): hosted services, and IReplicaLoader for the endpoint.</summary>
    public static string LoaderRegistrations(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var root = definition.Architecture == Architectures.CleanDdd
            ? $"{definition.Service.Name}.Infrastructure.Persistence.Replicas"
            : $"{definition.Service.Name}.Api.Replicas";
        return string.Join("\n", (definition.Persistence is null ? [] : definition.Replicas ?? []).Select(r =>
        {
            var type = $"global::{root}.{r.Service}.{r.Name}Loader";
            return $"        services.AddSingleton<{type}>();\n" +
                   $"        services.AddSingleton<IReplicaLoader>(sp => sp.GetRequiredService<{type}>());\n" +
                   $"        services.AddHostedService(sp => sp.GetRequiredService<{type}>());";
        }));
    }

    /// <summary>The DbSet of every replica (for the DbContext of the service).</summary>
    public static IEnumerable<string> DbSets(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.Persistence is null ? [] : (definition.Replicas ?? []).Select(r =>
            $"    public DbSet<global::{ClassNamespace(definition, r)}.{r.Name}> {r.Plural} => Set<global::{ClassNamespace(definition, r)}.{r.Name}>();");
    }

    /// <summary>Tests: the id of the row the factory puts in each replica (TestReplicas.Customer), stable from one generation to the next.</summary>
    public static string TestIds(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return string.Join("\n", (definition.Replicas ?? []).Select(r =>
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{r.Service}.{r.Entity}"));
            return $"    public static readonly Guid {r.Entity} = new(\"{new Guid(hash.AsSpan(0, 16))}\");";
        }));
    }

    /// <summary>Tests: that row, in each replica (its other data with their defaults).</summary>
    public static string TestRows(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var replicas = definition.Persistence is null ? [] : definition.Replicas ?? [];

        // Sample values in its fields (0.81), as the publisher's API would have them: a text, true, 1.5... An id that
        // points to another replica of this service is its TestReplicas row. Change them in ApiFactory.SeedTestData.
        string Value(PropertyDefinition p) =>
            p.ReplicaOf is { } target && !p.IsList && replicas.Any(x => x.Entity == target) ? $"TestReplicas.{target}" : PropertyTypes.Sample(p);

        return string.Join("\n", replicas.Select(r =>
            $"        db.{r.Plural}.Add(new global::{ClassNamespace(definition, r)}.{r.Name} {{ Id = TestReplicas.{r.Entity}, " +
            string.Concat(r.Properties.Select(p => $"{p.Name} = {Value(p)}, ")) +
            "LastEventAt = DateTimeOffset.UnixEpoch });"));
    }

    /// <summary>clean-ddd: the reader of every replica for the use cases (ICustomerReplicas → CustomerReplicaStore).</summary>
    public static IEnumerable<string> Registrations(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var service = definition.Service.Name;
        return definition.Persistence is null || definition.Architecture != Architectures.CleanDdd ? [] : (definition.Replicas ?? []).Select(r =>
            $"        services.AddScoped<global::{service}.Application.Replicas.{r.Service}.I{r.Plural}, global::{service}.Infrastructure.Persistence.Replicas.{r.Service}.{r.Name}Store>();");
    }

    private static string ClassNamespace(ServiceDefinition definition, ReplicaDefinition replica) =>
        definition.Architecture == Architectures.CleanDdd
            ? $"{definition.Service.Name}.Application.Replicas.{replica.Service}"
            : $"{definition.Service.Name}.Api.Replicas.{replica.Service}";

    private static string Configuration(PropertyDefinition p) => p.Type switch
    {
        "string" => $"        builder.Property(e => e.{p.Name}).HasMaxLength({ValueRules.MaxLength(p)}){(p.Nullable ? string.Empty : ".IsRequired()")};",
        "decimal" => $"        builder.Property(e => e.{p.Name}).HasPrecision(18, 2);",
        _ => string.Empty,
    };
}
