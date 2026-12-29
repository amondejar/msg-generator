using System.Globalization;
using System.Text;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>The generated code of a process: its definition, the handlers of its events, and which ones were already waiting.</summary>
internal static class ProcessCodeGen
{
    public static Dictionary<string, string> Tokens(ServiceDefinition definition, ProcessDefinition process)
    {
        var service = definition.Service.Name;
        var entity = definition.Entities.First(e => e.Name == process.Entity);
        var type = $"global::{service}.Domain.{entity.Plural}.{entity.Name}";
        var waiting = Waiting(definition, entity, process);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Process"] = process.Name,
            ["Entity"] = entity.Name,
            ["Entities"] = entity.Plural,
            ["ProcessSummary"] = Summary(process),
            ["ProcessSteps"] = string.Join("\n", process.Steps.Select(s => s.Limit is null
                ? $"        new(\"{s.Name}\", null),"
                : $"        new(\"{s.Name}\", TimeSpan.FromSeconds({Jobs.ParseInterval(s.Limit).TotalSeconds.ToString(CultureInfo.InvariantCulture)})),   // {s.Limit}")),
            ["ProcessSignals"] = Signals(entity, process, type),
            ["ProcessGoes"] = Goes(entity, process),
            ["ProcessOnLimit"] = string.Concat(process.Steps.Where(s => s.OnLimit is not null).Select(s => $"        \"{s.Name}\" => \"{s.OnLimit!.Operation}\",\n")),
            ["ProcessRunLimit"] = string.Concat(process.Steps.Where(s => s.OnLimit is not null).Select(s =>
                $"        \"{s.Name}\" => {Run(definition, entity, null, s.OnLimit!)},\n")),
            ["TestClient"] = definition.Features.Auth ? "factory.CreateAuthenticatedClient()" : "factory.CreateClient()",
            ["FirstStep"] = process.Steps[0].Name,
            ["ProcessLateAssert"] = process.Steps[0].OnLimit is not { } late ? "Equal(ProcessStatus.Stuck, late.Status)"
                : late.Goes is ProcessMove.Completed or ProcessMove.Cancelled ? $"Equal(\"{late.Goes}\", late.Status)" : $"Equal(\"{late.Goes}\", late.Step)",
            ["ProcessHandlers"] = Handlers(definition, entity, process),
            ["ProcessUsings"] = Usings(definition, entity, process),
            ["ProcessWaiting"] = waiting is { } w ? $"e.{entity.Lifecycle!.Property} == global::{service}.Domain.{w.Enum}.{w.Value}" : "false",
        };
    }

    /// <summary>What it does, in the comments of the generated code (in English, as the rest of them).</summary>
    private static string Summary(ProcessDefinition process)
    {
        List<string> lines = [$"It starts {(process.Starts is null ? $"when a {process.Entity} is created" : $"with {process.Entity}.{process.Starts}")}. Its steps:"];
        lines.AddRange(process.Steps.Select(s => $"{s.Name}: " + string.Join("; ", s.Moves.Select(m => $"{string.Join(" / ", new[] { m.When, m.Operation }.OfType<string>())} takes it to {m.Goes}")
            .Append(s.Limit is null ? "no time limit" : $"after {s.Limit}, {(s.OnLimit is { } on ? $"{on.Operation} and it goes to {on.Goes}" : "it's marked as stuck")}")) + "."));
        return string.Join("\n", lines.Select(l => $"/// {System.Security.SecurityElement.Escape(l)}<br/>"));
    }

    /// <summary>The state of the entity while the process is in its first step (null: its entity has no lifecycle, there's no telling).</summary>
    private static (string Enum, string Value)? Waiting(ServiceDefinition definition, EntityDefinition entity, ProcessDefinition process) =>
        EntityCodeGen.LifecycleState(definition, entity) is not { } state ? null
        : process.Starts is null ? (state.Enum, state.Initial)
        : entity.Lifecycle!.Transitions.FirstOrDefault(t => t.Operation == process.Starts)?.To is { } to ? (state.Enum, to)
        : null;

    public static bool KnowsWaiting(ServiceDefinition definition, ProcessDefinition process) =>
        definition.Entities.FirstOrDefault(e => e.Name == process.Entity) is { } entity && Waiting(definition, entity, process) is not null;

    /// <summary>Whether its test can be written: it starts when the entity is created, and its first step has a time limit.</summary>
    public static bool HasTest(ProcessDefinition process) => process.Starts is null && process.Steps.FirstOrDefault()?.Limit is not null;

    private static string Signals(EntityDefinition entity, ProcessDefinition process, string type)
    {
        var space = type[..type.LastIndexOf('.')];
        var lines = new List<string>
        {
            $"        {space}.{entity.Name}Created e => new ProcessSignal(e.{entity.Name}Id, null, Starts: true),",
            $"        {space}.{entity.Name}Deleted e => new ProcessSignal(e.{entity.Name}Id, null, Gone: true),",
        };
        if (process.Starts is not null)
        {
            lines.RemoveAt(0);
        }

        lines.AddRange((entity.Operations ?? []).Select(o =>
            $"        {space}.{o.Event} e => new ProcessSignal(e.{entity.Name}Id, \"{o.Name}\"{(o.Name == process.Starts ? ", Starts: true" : string.Empty)}),"));
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Where each operation takes each step. An operation the process doesn't mention that takes the entity to another state ends it: what it was
    /// waiting for no longer makes sense, and its time running out must not touch it.
    /// </summary>
    private static string Goes(EntityDefinition entity, ProcessDefinition process)
    {
        var lines = new List<string>();
        foreach (var step in process.Steps)
        {
            var said = step.Moves.Append(step.OnLimit).OfType<ProcessMove>().Where(m => m.Operation is not null).GroupBy(m => m.Operation!).Select(g => g.First()).ToList();
            lines.AddRange(said.Select(m => $"        (\"{step.Name}\", \"{m.Operation}\") => \"{m.Goes}\","));
            lines.AddRange((entity.Lifecycle?.Transitions ?? []).Where(t => t.Operation != process.Starts && !t.From.Contains(t.To) && said.All(m => m.Operation != t.Operation))
                .Select(t => $"        (\"{step.Name}\", \"{t.Operation}\") => ProcessStatus.Ended,   // it's no longer what it was waiting for"));
        }

        return string.Concat(lines.Select(l => l + "\n"));
    }

    private static string Run(ServiceDefinition definition, EntityDefinition entity, Subscription? subscription, ProcessMove move)
    {
        var operation = entity.Operations!.First(o => o.Name == move.Operation);
        string Value(CodeField field)
        {
            var code = Flows.ValueCode(definition, subscription, entity, move, field).Code;
            // A text with data of the event can be as long as that data: cut, or the event would fail forever.
            return field.Property.Type == "string" && code.Contains("integrationEvent.", StringComparison.Ordinal) && (code.StartsWith('$') || code.StartsWith("string.Create", StringComparison.Ordinal))
                ? $"Cut({code}, {ValueRules.MaxLength(field.Property)})" : code;
        }

        var arguments = operation.Parameters.Select(p =>
            !p.IsObject ? p.IsList ? "null" : Value(new CodeField(p.Name, p))
            : p.Nullable ? "null"
            : $"new {p.Of}({string.Join(", ", CodeWriter.Flatten([p], definition.Types).Select(Value))})");
        var transition = EntityCodeGen.Transition(entity, operation) is not null;
        return $"await DoAsync(services, {(subscription is null ? "entityId" : $"integrationEvent.{move.By}")}, " +
               $"{(transition ? $"e => e.Can{operation.Name}" : "_ => true")}, e => e.{(transition ? "Perform" : string.Empty)}{operation.Name}({string.Join(", ", arguments)}), cancellationToken)";
    }

    private static string Handlers(ServiceDefinition definition, EntityDefinition entity, ProcessDefinition process)
    {
        var s = new StringBuilder();
        foreach (var group in process.Steps.SelectMany(step => step.Moves.Where(m => m.When is not null).Select(m => (Step: step, Move: m))).GroupBy(x => x.Move.When!))
        {
            var subscription = Flows.SubscriptionOf(definition, group.Key)!;
            var name = subscription.EventClass;
            var own = $"global::{definition.Service.Name}.IntegrationEvents.{subscription.Service}.{name}";
            var runs = group.Any(x => x.Move.Operation is not null);
            s.Append($"\n/// <summary>{name} of {subscription.Service}, for {process.Name}: {string.Join("; ", group.Select(x => $"in {x.Step.Name}, {(x.Move.Operation is null ? "goes" : x.Move.Operation + " and goes")} to {x.Move.Goes}"))}.</summary>\n")
             .Append($"public sealed class {process.Name}On{name}(ProcessEvents process{(runs ? ", IServiceProvider services" : string.Empty)}) : IIntegrationEventHandler<{own}>\n{{\n")
             .Append($"    public async Task HandleAsync({own} integrationEvent, MessageContext context, CancellationToken cancellationToken)\n    {{\n")
             .Append("        ArgumentNullException.ThrowIfNull(integrationEvent);\n\n")
             .Append($"        await process.ArrivedAsync({process.Name}Process.ProcessName, integrationEvent.{group.First().Move.By}, \"{name}\",\n        [\n");
            foreach (var (step, move) in group)
            {
                s.Append($"            new(\"{step.Name}\", \"{move.Goes}\"{(move.Operation is null ? string.Empty : $", \"{move.Operation}\",\n                async () => {Run(definition, entity, subscription, move).Replace("await DoAsync", $"await {process.Name}Process.DoAsync", StringComparison.Ordinal).Replace("Cut(", $"{process.Name}Process.Cut(", StringComparison.Ordinal)}")}),\n");
            }

            s.Append("        ], cancellationToken);\n    }\n}\n");
        }

        return s.ToString();
    }

    private static string Usings(ServiceDefinition definition, EntityDefinition entity, ProcessDefinition process)
    {
        var needed = process.Steps.SelectMany(s => s.Moves.Append(s.OnLimit)).OfType<ProcessMove>().Where(m => m.Operation is not null && m.With is not null)
            .SelectMany(m => CodeWriter.Flatten(entity.Operations!.First(o => o.Name == m.Operation).Parameters, definition.Types)
                .Where(p => m.With!.ContainsKey(p.Name))
                .SelectMany(p => Flows.ValueCode(definition, m.When is null ? null : Flows.SubscriptionOf(definition, m.When), entity, m, p).Usings));
        return string.Concat(needed.Distinct().Order(StringComparer.Ordinal).Select(u => $"using {u};\n"));
    }
}
