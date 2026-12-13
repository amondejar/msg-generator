using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>The lifecycle of an aggregate as text (the CLI), as Mermaid (the specification) and as rows (the Studio).</summary>
public static class LifecycleDiagram
{
    /// <summary>One state and the operations that leave it.</summary>
    public sealed record StateRow(string State, bool Initial, bool Final, IReadOnlyList<(string Operation, string To)> Exits);

    /// <summary>The states in the enum's order (the first is where a new one starts), with what leaves each.</summary>
    public static IReadOnlyList<StateRow> Rows(ServiceDefinition definition, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Lifecycle is not { } lifecycle || Values(definition, entity) is not { Count: > 0 } values)
        {
            return [];
        }

        return [.. values.Select((state, i) =>
        {
            var exits = lifecycle.Transitions.Where(t => t.From.Contains(state)).Select(t => (t.Operation, t.To)).ToList();
            return new StateRow(state, i == 0, exits.Count == 0, exits);
        })];
    }

    /// <summary>For the console: «Order (Status) · starts in Draft» and a line per state.</summary>
    public static string Text(ServiceDefinition definition, EntityDefinition entity)
    {
        var rows = Rows(definition, entity);
        if (rows.Count == 0)
        {
            return $"{entity.Name} no tiene ciclo de vida.";
        }

        var lines = new List<string> { $"Ciclo de vida de {entity.Name} ({entity.Lifecycle!.Property}): empieza en {rows[0].State}" };
        foreach (var row in rows)
        {
            lines.Add(row.Exits.Count == 0
                ? $"  {row.State}{(row.Initial ? " (inicial)" : string.Empty)}: final"
                : $"  {row.State}{(row.Initial ? " (inicial)" : string.Empty)}: {string.Join(" · ", row.Exits.Select(e => $"{e.Operation} → {e.To}"))}");
        }

        var without = (entity.Operations ?? []).Select(o => o.Name).Where(o => entity.Lifecycle.Transitions.All(t => t.Operation != o)).ToList();
        if (without.Count > 0)
        {
            lines.Add($"  Sin transición (se pueden hacer en cualquier estado y no lo cambian): {string.Join(", ", without)}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>A Mermaid stateDiagram (the specification renders it on GitHub).</summary>
    public static string Mermaid(ServiceDefinition definition, EntityDefinition entity)
    {
        var rows = Rows(definition, entity);
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string> { "```mermaid", "stateDiagram-v2", $"    [*] --> {rows[0].State}" };
        lines.AddRange(entity.Lifecycle!.Transitions.SelectMany(t => t.From.Select(f => $"    {f} --> {t.To}: {t.Operation}")));
        lines.AddRange(rows.Where(r => r.Final && entity.Lifecycle.Transitions.Any(t => t.To == r.State)).Select(r => $"    {r.State} --> [*]"));
        lines.Add("```");
        return string.Join("\n", lines);
    }

    private static IReadOnlyList<string>? Values(ServiceDefinition definition, EntityDefinition entity) =>
        entity.Properties.FirstOrDefault(p => p.Name == entity.Lifecycle?.Property)?.Enum is { } enumName
            ? definition.Enums?.FirstOrDefault(e => e.Name == enumName)?.Values
            : null;
}
