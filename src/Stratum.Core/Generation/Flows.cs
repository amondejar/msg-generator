using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Processes between services (1.6): what they can say ("stratum process set BookingPayment ..."), how they are written, and what
/// has to be true. The code is in <see cref="ProcessCodeGen"/>; what runs it, in Stratum.Messaging.
/// </summary>
public static partial class Flows
{
    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,59}$")]
    private static partial Regex Pascal();

    [GeneratedRegex(@"^(?<operation>[A-Za-z]\w*)\s*(?:\((?<with>.*)\))?$", RegexOptions.Singleline)]
    private static partial Regex Call();

    [GeneratedRegex(@"^(?<service>[A-Za-z]\w*)\.(?<event>[A-Za-z]\w*)(?:@(?<by>[A-Za-z][\w.]*))?$")]
    private static partial Regex Event();

    [GeneratedRegex(@"^\{(?<name>[A-Za-z_][\w.]*)\}$")]
    private static partial Regex OnlyData();

    [GeneratedRegex(@"\{[A-Za-z_][\w.]*(?::[^{}]+)?\}")]
    private static partial Regex Data();

    // ---- As people write them -------------------------------------------------------------------------------------

    /// <summary>"Payment", "Payment: 15m" (only marked as stuck) or "Payment: 15m -> Cancel(Reason=No se ha pagado) -> cancelled".</summary>
    public static ProcessStepDefinition ParseStep(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        const string shape = "un paso se escribe «Paso: tiempo -> Operación(Dato=valor)» (Payment: 15m -> Cancel(Reason=No se ha pagado)), o solo su nombre";
        var (name, rest) = Colon(text);
        if (rest is null)
        {
            return new ProcessStepDefinition { Name = Name(text) };
        }

        var parts = Arrows(rest);
        if (parts.Count > 3 || parts.Any(string.IsNullOrWhiteSpace))
        {
            throw new StratumException($"'{text}': {shape}.");
        }

        ProcessMove? onLimit = null;
        if (parts.Count > 1)
        {
            var (operation, with) = Operation(parts[1], text);
            onLimit = new ProcessMove { Operation = operation, With = with, Goes = parts.Count > 2 ? Goal(parts[2]) : ProcessMove.Cancelled };
        }

        return new ProcessStepDefinition { Name = Name(name), Limit = Jobs.Format(Jobs.ParseInterval(parts[0])), OnLimit = onLimit };
    }

    /// <summary>
    /// "Payment: Confirm -> completed", "Payment: Payments.PaymentFailed / Cancel(Reason=Pago fallido: {Reason}) -> cancelled" or
    /// "Payment: Payments.PaymentCaptured@BookingId -> Delivery" (the event only moves it).
    /// </summary>
    public static (string Step, ProcessMove Move) ParseMove(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        const string shape = "se escribe «Paso: Operación -> destino» (Payment: Confirm -> completed), y con un evento que la hace «Paso: Servicio.Evento / Operación(Dato={DatoDelEvento}) -> destino»";
        var (step, rest) = Colon(text);
        var parts = Arrows(rest ?? string.Empty);
        if (rest is null || parts.Count != 2 || parts.Any(string.IsNullOrWhiteSpace))
        {
            throw new StratumException($"'{text}': {shape}.");
        }

        var what = parts[0].Trim();
        string? when = null, by = null;
        var slash = what.IndexOf('/', StringComparison.Ordinal);
        var first = (slash < 0 ? what : what[..slash]).Trim();
        if (Event().Match(first) is { Success: true } e)
        {
            when = $"{e.Groups["service"].Value}.{e.Groups["event"].Value}";
            by = e.Groups["by"].Success ? e.Groups["by"].Value : null;
            what = slash < 0 ? string.Empty : what[(slash + 1)..].Trim();
        }

        var (operation, with) = what.Length == 0 ? (null, null) : Operation(what, text);
        return (Name(step), new ProcessMove { Operation = operation, When = when, By = by, With = with, Goes = Goal(parts[1]) });
    }

    /// <summary>The two of them, back: what "stratum process set" would take.</summary>
    public static string Format(ProcessStepDefinition step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.Limit is null ? step.Name
            : step.OnLimit is { } move ? $"{step.Name}: {step.Limit} -> {Call(move)}{(move.Goes == ProcessMove.Cancelled ? string.Empty : $" -> {move.Goes}")}"
            : $"{step.Name}: {step.Limit}";
    }

    public static string Format(string step, ProcessMove move)
    {
        ArgumentNullException.ThrowIfNull(move);
        var what = string.Join(" / ", new[] { move.When is null ? null : move.When + (move.By is null ? string.Empty : "@" + move.By), move.Operation is null ? null : Call(move) }.OfType<string>());
        return $"{step}: {what} -> {move.Goes}";
    }

    /// <summary>The arguments of "stratum process set" that give this process.</summary>
    public static IReadOnlyList<string> Arguments(ProcessDefinition process)
    {
        ArgumentNullException.ThrowIfNull(process);
        List<string> words = ["process", "set", process.Name, "--entity", process.Entity];
        if (process.Starts is { } starts)
        {
            words.AddRange(["--starts", starts]);
        }

        foreach (var step in process.Steps)
        {
            words.AddRange(["--step", Format(step)]);
            foreach (var move in step.Moves)
            {
                words.AddRange(["--on", Format(step.Name, move)]);
            }
        }

        return words;
    }

    /// <summary>A process from its written steps and moves (each move names its step).</summary>
    public static ProcessDefinition From(string name, string entity, string? starts, IEnumerable<string> steps, IEnumerable<string> moves)
    {
        var parsed = steps.Select(ParseStep).ToList();
        foreach (var (step, move) in moves.Select(ParseMove))
        {
            var at = parsed.FindIndex(s => s.Name.Equals(step, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                throw new StratumException($"El proceso no tiene el paso {step}. Pasos: {string.Join(", ", parsed.Select(s => s.Name).DefaultIfEmpty("ninguno (falta --step)"))}.");
            }

            parsed[at] = parsed[at] with { Moves = [.. parsed[at].Moves, move] };
        }

        return new ProcessDefinition
        {
            Name = Name(name), Entity = entity.Trim(), Steps = parsed,
            Starts = string.IsNullOrWhiteSpace(starts) || starts.Trim().Equals(ProcessDefinition.OnCreated, StringComparison.OrdinalIgnoreCase) ? null : starts.Trim(),
        };
    }

    private static string Call(ProcessMove move) =>
        move.With is { Count: > 0 } with ? $"{move.Operation}({string.Join("; ", with.Select(w => $"{w.Key}={Short(w.Value)}"))})" : move.Operation!;

    /// <summary>A value as it's written: "No se ha pagado", "{Reason}", "3".</summary>
    public static string Short(string source) =>
        source is null ? string.Empty : source.StartsWith("text:", StringComparison.Ordinal) ? source["text:".Length..]
        : source.StartsWith("event:", StringComparison.Ordinal) ? $"{{{source["event:".Length..]}}}"
        : source.StartsWith("value:", StringComparison.Ordinal) ? source["value:".Length..]
        : source;

    private static (string, string?) Colon(string text)
    {
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? (text.Trim(), null) : (text[..colon].Trim(), text[(colon + 1)..].Trim());
    }

    /// <summary>Split by "->" (or "→"), except inside the parentheses: a text may have one.</summary>
    private static List<string> Arrows(string text)
    {
        var parts = new List<string>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            depth += text[i] == '(' ? 1 : text[i] == ')' ? -1 : 0;
            var arrow = depth > 0 ? 0 : text[i] == '→' ? 1 : text[i] == '-' && i + 1 < text.Length && text[i + 1] == '>' ? 2 : 0;
            if (arrow > 0)
            {
                parts.Add(text[start..i].Trim());
                i += arrow - 1;
                start = i + 1;
            }
        }

        parts.Add(text[start..].Trim());
        return parts;
    }

    private static (string Operation, IReadOnlyDictionary<string, string>? With) Operation(string text, string whole)
    {
        if (Call().Match(text.Trim()) is not { Success: true } call)
        {
            throw new StratumException($"'{whole}': «{text.Trim()}» no es una operación (Cancel, o Cancel(Reason=No se ha pagado)).");
        }

        Dictionary<string, string>? with = null;
        if (call.Groups["with"] is { Success: true, Value: var values } && values.Trim().Length > 0)
        {
            with = new(StringComparer.Ordinal);
            string? last = null;
            foreach (var piece in values.Split(';'))
            {
                var equals = piece.IndexOf('=', StringComparison.Ordinal);
                var key = equals < 0 ? string.Empty : piece[..equals].Trim();
                if (Regex.IsMatch(key, @"^[A-Za-z]\w*(\.\w+)?$"))
                {
                    with[last = key] = piece[(equals + 1)..].Trim();
                }
                else if (last is not null)
                {
                    with[last] += ";" + piece;   // a text with a ";"
                }
                else
                {
                    throw new StratumException($"'{whole}': los datos de {call.Groups["operation"].Value} se escriben Dato=valor; Dato=valor.");
                }
            }
        }

        return (call.Groups["operation"].Value, with);
    }

    private static string Goal(string text)
    {
        var goal = text.Trim();
        return goal.Equals(ProcessMove.Completed, StringComparison.OrdinalIgnoreCase) || goal.ToLowerInvariant() is "fin" or "completado" ? ProcessMove.Completed
            : goal.Equals(ProcessMove.Cancelled, StringComparison.OrdinalIgnoreCase) || goal.ToLowerInvariant() is "canceled" or "cancelado" ? ProcessMove.Cancelled
            : Name(goal);
    }

    private static string Name(string text)
    {
        var name = (text ?? string.Empty).Trim();
        return name.Length > 0 && char.IsLower(name[0]) ? char.ToUpperInvariant(name[0]) + name[1..] : name;
    }

    // ---- In the model ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Adds the process, or changes the one with that name; the service starts listening to the events it needs (without a handler of
    /// yours). <paramref name="system"/>: the other services, to copy the events' data.
    /// </summary>
    public static ServiceDefinition Set(ServiceDefinition current, ProcessDefinition process, IEnumerable<ServiceDefinition> system)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(process);
        var others = system.ToList();
        if (Support(current) is { } unsupported)
        {
            throw new StratumException(unsupported);
        }

        var before = (current.Processes ?? []).FirstOrDefault(p => p.Name.Equals(process.Name, StringComparison.OrdinalIgnoreCase));
        var entity = ServicePlanner.FindEntity(current, process.Entity);
        var updated = Without(current, before);

        string? OperationName(string? name) => name is null ? null
            : entity.Operations?.FirstOrDefault(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Name
              ?? throw new StratumException($"{entity.Name} no tiene la operación «{name}». Operaciones: {string.Join(", ", (entity.Operations ?? []).Select(o => o.Name).DefaultIfEmpty("ninguna"))}. Añádela antes: stratum entity operation add {entity.Name} {name}.");
        string StepName(string goes) => goes is ProcessMove.Completed or ProcessMove.Cancelled ? goes : process.Steps.FirstOrDefault(s => s.Name.Equals(goes, StringComparison.OrdinalIgnoreCase))?.Name ?? goes;

        ProcessMove Settled(ProcessMove move)
        {
            var operation = OperationName(move.Operation);
            var by = move.By;
            var when = move.When;
            if (when is not null)
            {
                var subscription = Subscribed(when);
                when = $"{subscription.Service}.{subscription.EventClass}";
                var ids = CodeWriter.EventFields(subscription).Where(f => f.Property.Type == "guid").Select(f => f.Name).ToList();
                by = by is null ? ids.FirstOrDefault(i => i == entity.Name + "Id") ?? (ids is [_, var only] ? only : null) : ids.FirstOrDefault(i => i.Equals(by, StringComparison.OrdinalIgnoreCase)) ?? by;
                by = by ?? throw new StratumException($"{when} no dice a qué {entity.Name} se refiere: añade su dato con el identificador ({when}@{ids.LastOrDefault() ?? "Id"}). Identificadores que trae: {string.Join(", ", ids)}.");
            }

            var parameters = CodeWriter.Flatten(entity.Operations?.FirstOrDefault(o => o.Name == operation)?.Parameters ?? [], updated.Types);
            var with = move.With?.ToDictionary(
                w => parameters.FirstOrDefault(p => p.Name.Equals(w.Key, StringComparison.OrdinalIgnoreCase))?.Name ?? w.Key,
                w => Source(w.Value, parameters.FirstOrDefault(p => p.Name.Equals(w.Key, StringComparison.OrdinalIgnoreCase))?.Property),
                StringComparer.Ordinal);
            return move with { Operation = operation, When = when, By = by, With = with is { Count: > 0 } ? with : null, Goes = StepName(move.Goes) };
        }

        Subscription Subscribed(string when)
        {
            if (Event().Match(when) is not { Success: true } match)
            {
                throw new StratumException($"El evento «{when}» se escribe Servicio.Evento (Payments.PaymentCaptured).");
            }

            var (service, name) = (match.Groups["service"].Value, match.Groups["event"].Value);
            bool Same(Subscription s) => s.Service.Equals(service, StringComparison.OrdinalIgnoreCase) && s.EventClass.Equals(name, StringComparison.OrdinalIgnoreCase);
            if ((updated.Subscriptions ?? []).FirstOrDefault(Same) is { } already)
            {
                return already;
            }

            var publisher = others.FirstOrDefault(s => s.Service.Name.Equals(service, StringComparison.OrdinalIgnoreCase))
                ?? throw new StratumException($"No encuentro el servicio {service} en este sistema. Servicios: {string.Join(", ", others.Select(s => s.Service.Name).DefaultIfEmpty("ninguno"))}.");
            var published = IntegrationEvents.Of(publisher).FirstOrDefault(e => (e.Entity.Name + e.Name).Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new StratumException($"{publisher.Service.Name} no publica {name}. Publica: {string.Join(", ", IntegrationEvents.Of(publisher).Select(e => e.Entity.Name + e.Name).DefaultIfEmpty("nada (stratum events on, o --publish en una operación)"))}.");
            var added = ServicePlanner.SubscriptionTo(publisher, published.Entity.Name, published.Name) with { Handler = false };
            updated = updated with { Subscriptions = [.. updated.Subscriptions ?? [], added] };
            return added;
        }

        var settled = process with
        {
            Name = before?.Name ?? process.Name,
            Entity = entity.Name,
            Starts = OperationName(process.Starts),
            Steps = [.. process.Steps.Select(s => s with { OnLimit = s.OnLimit is null ? null : Settled(s.OnLimit), Moves = [.. s.Moves.Select(m => Settled(m.When is null ? m with { With = null } : m))] })],
        };
        var processes = (current.Processes ?? []).ToList();
        if (before is null)
        {
            processes.Add(settled);
        }
        else
        {
            processes[processes.IndexOf(before)] = settled;
        }

        updated = Clean(updated with { Processes = processes }, before);
        ModelRules.Validate(updated);
        return updated;
    }

    /// <summary>Removes it, and stops listening to the events only it used. Its rows stay in msg_processes until the last process goes.</summary>
    public static ServiceDefinition Remove(ServiceDefinition current, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        var process = Find(current, name);
        return Clean(Without(current, process), process);
    }

    public static ProcessDefinition Find(ServiceDefinition current, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        return (current.Processes ?? []).FirstOrDefault(p => p.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"{current.Service.Name} no tiene el proceso «{name}». Procesos: {string.Join(", ", (current.Processes ?? []).Select(p => p.Name).DefaultIfEmpty("ninguno"))}.");
    }

    /// <summary>
    /// After events stopped arriving (their service or their operation is gone): what they did stays as an operation anyone can do, and a move
    /// that was only the event goes. The step's time limit is what's left for it.
    /// </summary>
    internal static ServiceDefinition Follow(ServiceDefinition definition)
    {
        if (definition.Processes is not { Count: > 0 } processes || processes.All(p => Events(p).All(e => SubscriptionOf(definition, e) is not null)))
        {
            return definition;
        }

        ProcessMove? Kept(ProcessMove m) => m.When is null || SubscriptionOf(definition, m.When) is not null ? m
            : m.Operation is null ? null : m with { When = null, By = null, With = null };
        ProcessStepDefinition Step(ProcessStepDefinition s) => s with { Moves = [.. s.Moves.Select(Kept).OfType<ProcessMove>().DistinctBy(m => (m.Operation, m.When, m.Goes))] };
        return definition with { Processes = [.. processes.Select(p => p with { Steps = [.. p.Steps.Select(Step)] })] };
    }

    private static ServiceDefinition Without(ServiceDefinition current, ProcessDefinition? process)
    {
        var rest = (current.Processes ?? []).Where(p => p != process).ToList();
        return current with { Processes = rest.Count == 0 ? null : rest };
    }

    /// <summary>The subscriptions that only <paramref name="process"/> used go with it.</summary>
    private static ServiceDefinition Clean(ServiceDefinition definition, ProcessDefinition? process)
    {
        var events = process is null ? [] : Events(process).ToHashSet(StringComparer.Ordinal);
        var kept = (definition.Subscriptions ?? []).Where(s => s.HasHandler || !events.Contains($"{s.Service}.{s.EventClass}") || Uses(definition, s) || OfReplica(definition, s)).ToList();
        return kept.Count == (definition.Subscriptions ?? []).Count ? definition : definition with { Subscriptions = kept.Count == 0 ? null : kept };
    }

    private static bool OfReplica(ServiceDefinition definition, Subscription s) =>
        Subscription.Events.Contains(s.Event) && (definition.Replicas ?? []).Any(r => r.Service == s.Service && r.Entity == s.Entity);

    private static IEnumerable<string> Events(ProcessDefinition process) => process.Steps.SelectMany(s => s.Moves).Select(m => m.When).OfType<string>().Distinct(StringComparer.Ordinal);

    /// <summary>Whether some process waits for this event (then the service keeps listening to it).</summary>
    public static bool Uses(ServiceDefinition definition, Subscription subscription) =>
        (definition.Processes ?? []).Any(p => Events(p).Contains($"{subscription.Service}.{subscription.EventClass}", StringComparer.Ordinal));

    internal static IEnumerable<ProcessDefinition> UsingOperation(ServiceDefinition definition, string entity, string operation) =>
        (definition.Processes ?? []).Where(p => p.Entity == entity && (p.Starts == operation || p.Steps.Any(s => s.OnLimit?.Operation == operation || s.Moves.Any(m => m.Operation == operation))));

    /// <summary>The value of a parameter as it's kept: "event:X", "value:X" or "text:X" (what's written without saying which).</summary>
    public static string Source(string value, PropertyDefinition? target)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.StartsWith("event:", StringComparison.Ordinal) || value.StartsWith("value:", StringComparison.Ordinal) || value.StartsWith("text:", StringComparison.Ordinal))
        {
            return value;
        }

        return target?.Type == "string" && !OnlyData().IsMatch(value) ? "text:" + value
            : OnlyData().Match(value) is { Success: true } data ? "event:" + data.Groups["name"].Value
            : "value:" + value;
    }

    /// <summary>Why this service can't have processes, or null.</summary>
    public static string? Support(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.Architecture != Architectures.CleanDdd
                ? $"{definition.Service.Name} es de vertical slice: los procesos necesitan operaciones, que solo tienen los servicios clean-ddd."
            : definition.Entities.Count == 0 || definition.Persistence is null ? $"{definition.Service.Name} no tiene entidades: un proceso es de una entidad (la reserva, el pedido)."
            : definition.Messaging is null ? $"{definition.Service.Name} necesita mensajería para tener procesos: stratum messaging on --broker kafka"
            : null;
    }

    /// <summary>What's wrong with the processes of a service (for <see cref="ModelRules.Validate"/>).</summary>
    public static IEnumerable<string> Problems(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Processes is not { Count: > 0 } processes)
        {
            return [];
        }

        return Support(definition) is { } unsupported ? [unsupported + " Quita antes sus procesos (stratum process remove)."] : processes.SelectMany(p => Problems(definition, p));
    }

    private static IEnumerable<string> Problems(ServiceDefinition definition, ProcessDefinition process)
    {
        var at = $"Proceso {process.Name}";
        if (!Pascal().IsMatch(process.Name))
        {
            yield return $"Proceso '{process.Name}': el nombre va en PascalCase (BookingPayment).";
        }

        if (definition.Processes!.Count(p => p.Name.Equals(process.Name, StringComparison.OrdinalIgnoreCase)) > 1)
        {
            yield return $"{at} repetido.";
        }

        if (definition.Entities.FirstOrDefault(e => e.Name == process.Entity) is not { } entity)
        {
            yield return $"{at}: {definition.Service.Name} no tiene la entidad {process.Entity}.";
            yield break;
        }

        if (!entity.IsEditable)
        {
            yield return $"{at}: {entity.Name} es de una versión antigua de Stratum; conviértela antes (stratum entity convert {entity.Name}).";
        }

        if (process.Starts is { } starts && entity.Operations?.Any(o => o.Name == starts) != true)
        {
            yield return $"{at}: empieza con {starts}, que no es una operación de {entity.Name}.";
        }

        if (process.Steps.Count == 0)
        {
            yield return $"{at}: necesita al menos un paso (lo que espera: Payment).";
        }

        foreach (var step in process.Steps)
        {
            var here = $"{at}, paso {step.Name}";
            if (!Pascal().IsMatch(step.Name) || step.Name is "Completed" or "Cancelled" or "Ended" or "Stuck" or "IncludeExisting")
            {
                yield return $"{at}: el paso '{step.Name}' necesita un nombre en PascalCase que diga qué espera (Payment), y que no sea uno de sus finales.";
            }

            if (process.Steps.Count(s => s.Name.Equals(step.Name, StringComparison.OrdinalIgnoreCase)) > 1)
            {
                yield return $"{here}: repetido.";
            }

            if (Interval(step.Limit) is { } wrong)
            {
                yield return $"{here}: {wrong}";
            }

            if (step.OnLimit is { } onLimit)
            {
                if (step.Limit is null)
                {
                    yield return $"{here}: dice qué hacer al acabarse el tiempo, pero no cuánto tiempo.";
                }

                if (onLimit.When is not null || onLimit.Operation is null)
                {
                    yield return $"{here}: al acabarse el tiempo se hace una operación de {entity.Name}.";
                }

                foreach (var problem in MoveProblems(definition, process, entity, onLimit, onLimit: true))
                {
                    yield return $"{here}, al acabarse el tiempo: {problem}";
                }
            }

            foreach (var move in step.Moves)
            {
                foreach (var problem in MoveProblems(definition, process, entity, move, onLimit: false))
                {
                    yield return $"{here}: {problem}";
                }
            }

            foreach (var twice in step.Moves.Append(step.OnLimit).OfType<ProcessMove>().Where(m => m.Operation is not null).GroupBy(m => m.Operation).Where(g => g.Select(m => m.Goes).Distinct().Count() > 1))
            {
                yield return $"{here}: {twice.Key} lleva a dos sitios ({string.Join(", ", twice.Select(m => m.Goes).Distinct())}). Una operación lleva siempre al mismo; si son cosas distintas, son dos operaciones.";
            }

            foreach (var twice in step.Moves.Where(m => m.When is not null).GroupBy(m => m.When).Where(g => g.Count() > 1))
            {
                yield return $"{here}: {twice.Key} está dos veces.";
            }
        }
    }

    private static string? Interval(string? limit)
    {
        try
        {
            _ = limit is null ? default : Jobs.ParseInterval(limit);
            return null;
        }
        catch (StratumException ex)
        {
            return ex.Message;
        }
    }

    private static IEnumerable<string> MoveProblems(ServiceDefinition definition, ProcessDefinition process, EntityDefinition entity, ProcessMove move, bool onLimit)
    {
        if (move.Operation is null && move.When is null)
        {
            yield return "falta la operación o el evento.";
        }

        if (move.Goes is not (ProcessMove.Completed or ProcessMove.Cancelled) && !process.Steps.Any(s => s.Name == move.Goes))
        {
            yield return $"lleva a «{move.Goes}», que no es un paso del proceso (ni completed ni cancelled).";
        }

        Subscription? subscription = null;
        if (move.When is { } when)
        {
            subscription = SubscriptionOf(definition, when);
            if (subscription is null)
            {
                yield return $"espera {when}, que {definition.Service.Name} no escucha.";
                yield break;
            }

            if (CodeWriter.EventFields(subscription).FirstOrDefault(f => f.Name == move.By)?.Property.Type != "guid")
            {
                yield return $"{when} no trae «{move.By}» con el identificador de {entity.Name}.";
            }
        }

        if (move.Operation is null)
        {
            yield break;
        }

        if (entity.Operations?.FirstOrDefault(o => o.Name == move.Operation) is not { } operation)
        {
            yield return $"{entity.Name} no tiene la operación {move.Operation}.";
            yield break;
        }

        if (move.When is null && !onLimit)
        {
            yield break;   // somebody else does it, with their own data
        }

        foreach (var parameter in CodeWriter.Flatten(operation.Parameters, definition.Types))
        {
            string? problem = null;
            if (string.IsNullOrWhiteSpace(move.With?.GetValueOrDefault(parameter.Name)))
            {
                if (!parameter.Property.Nullable)
                {
                    problem = $"{operation.Name} necesita {parameter.Name}: {operation.Name}({parameter.Name}=…).";
                }
            }
            else
            {
                try
                {
                    ValueCode(definition, subscription, entity, move, parameter);
                }
                catch (StratumException ex)
                {
                    problem = ex.Message;
                }
            }

            if (problem is not null)
            {
                yield return problem;
            }
        }

        foreach (var parameter in operation.Parameters.Where(p => p.IsList && !p.Nullable))
        {
            yield return $"{operation.Name} necesita la lista {parameter.Name}, que un proceso no puede dar.";
        }

        foreach (var unknown in (move.With ?? new Dictionary<string, string>()).Keys.Where(k => !CodeWriter.Flatten(operation.Parameters, definition.Types).Any(p => p.Name == k)))
        {
            yield return $"{operation.Name} no tiene «{unknown}».";
        }
    }

    internal static Subscription? SubscriptionOf(ServiceDefinition definition, string when) =>
        (definition.Subscriptions ?? []).FirstOrDefault(s => $"{s.Service}.{s.EventClass}" == when);

    /// <summary>The C# of a parameter: with an event, its data; when the time runs out there's none.</summary>
    internal static (string Code, string[] Usings) ValueCode(ServiceDefinition definition, Subscription? subscription, EntityDefinition entity, ProcessMove move, CodeField parameter)
    {
        var source = move.With?.GetValueOrDefault(parameter.Name);
        if (string.IsNullOrWhiteSpace(source))
        {
            return ("null", []);
        }

        if (subscription is null)
        {
            if (source.StartsWith("event:", StringComparison.Ordinal) || source.StartsWith("text:", StringComparison.Ordinal) && Data().IsMatch(source))
            {
                throw new StratumException($"{parameter.Name}: al acabarse el tiempo no hay evento del que sacar datos; escribe un texto o un valor fijo.");
            }

            subscription = new Subscription { Service = "-", Entity = "-", Event = "-" };
        }

        return HandlerWriter.Expression(definition, subscription, new HandlerSpec { Action = HandlerSpec.Run, Entity = entity.Name, Operation = move.Operation, Values = move.With! }, parameter);
    }

    /// <summary>The services next to this one (it included), as its commands see them; none when there's no system.</summary>
    public static IReadOnlyList<ServiceDefinition> System(string serviceDirectory)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(serviceDirectory));
        try
        {
            return parent is null ? [] : [.. AspireGenerator.Discover(parent, maxDepth: 2).Select(s => s.Definition)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // ---- A first answer to the form ----------------------------------------------------------------------------------

    private static readonly string[] Undoing = ["cancel", "reject", "expire", "void", "abort", "anul", "rechaz", "caduc", "revert"];

    /// <summary>
    /// A process to start from, by the names and the lifecycle: what takes the entity out of its first state, with a time limit that undoes it.
    /// The step is called like what it waits for: the entity of another service that knows about this one (Payment, with its BookingId).
    /// </summary>
    public static ProcessDefinition Suggest(ServiceDefinition definition, EntityDefinition entity, IEnumerable<ServiceDefinition> system)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        var other = system.Where(s => s.Service.Name != definition.Service.Name)
            .SelectMany(s => s.Entities.Where(e => IntegrationEvents.Of(s, e).Any(x => x.Operation is not null) && e.Properties.Any(p => p.Name == entity.Name + "Id" && !p.IsList)))
            .FirstOrDefault()?.Name;
        var step = other ?? "Answer";
        var operations = entity.Operations ?? [];
        var initial = EntityCodeGen.LifecycleState(definition, entity)?.Initial;
        var ways = entity.Lifecycle is { } lifecycle && initial is not null
            ? operations.Where(o => lifecycle.Transitions.Any(t => t.Operation == o.Name && t.From.Contains(initial))).ToList()
            : [.. operations];
        bool Undoes(EntityOperation o) => Undoing.Any(u => o.Name.StartsWith(u, StringComparison.OrdinalIgnoreCase)) || o.Name.Contains("Fail", StringComparison.Ordinal);
        var undo = ways.FirstOrDefault(Undoes);
        return new ProcessDefinition
        {
            Name = entity.Name + (other ?? "Process"),
            Entity = entity.Name,
            Steps =
            [
                new ProcessStepDefinition
                {
                    Name = step, Limit = "15m",
                    OnLimit = undo is null ? null : new ProcessMove
                    {
                        Operation = undo.Name, Goes = ProcessMove.Cancelled,
                        With = undo.Parameters.Any(p => p.Type == "string") ? undo.Parameters.Where(p => p.Type == "string" && !p.IsList).ToDictionary(p => p.Name, _ => "text:Se ha acabado el tiempo") : null,
                    },
                    Moves = [.. ways.Select(o => new ProcessMove { Operation = o.Name, Goes = Undoes(o) ? ProcessMove.Cancelled : ProcessMove.Completed })],
                },
            ],
        };
    }

    /// <summary>The data an operation asks for, one by one.</summary>
    public static IReadOnlyList<CodeField> ParametersOf(ServiceDefinition definition, EntityDefinition entity, string operation)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        return CodeWriter.Flatten(entity.Operations?.FirstOrDefault(o => o.Name == operation)?.Parameters ?? [], definition.Types);
    }

    /// <summary>The events of other services that say which <paramref name="entity"/> they are about: (Payments.PaymentCaptured, BookingId, its data).</summary>
    public static IReadOnlyList<(string When, string By, IReadOnlyList<CodeField> Data)> EventsFor(ServiceDefinition definition, EntityDefinition entity, IEnumerable<ServiceDefinition> system)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(entity);
        var known = (definition.Subscriptions ?? []).Concat(system.Where(s => s.Service.Name != definition.Service.Name)
            .SelectMany(s => IntegrationEvents.Of(s).Select(e => ServicePlanner.SubscriptionTo(s, e.Entity.Name, e.Name))));
        var events = known.DistinctBy(s => s.Topic).Select(s => (Subscription: s, Data: CodeWriter.EventFields(s)))
            .Select(x => (x.Subscription, x.Data, Ids: x.Data.Where(f => f.Property.Type == "guid" && f.Name != "Id").Select(f => f.Name).ToList()))
            .Where(x => x.Ids.Count > 0)
            .Select(x => ($"{x.Subscription.Service}.{x.Subscription.EventClass}", x.Ids.FirstOrDefault(i => i == entity.Name + "Id") ?? x.Ids[0], x.Data))
            .OrderBy(x => x.Item1, StringComparer.Ordinal).ToList();
        // The ones that name it (BookingId); without any, all of them: it may be called another way there.
        return events.Any(x => x.Item2 == entity.Name + "Id") ? [.. events.Where(x => x.Item2 == entity.Name + "Id")] : events;
    }

    // ---- What's worth knowing ---------------------------------------------------------------------------------------

    /// <summary>What isn't wrong but can surprise: nobody listens to the undo, a step that waits forever, two handlers for an event...</summary>
    public static IReadOnlyList<string> Warnings(ServiceDefinition definition, ProcessDefinition process, IEnumerable<ServiceDefinition> system)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(process);
        var warnings = new List<string>();
        var entity = definition.Entities.FirstOrDefault(e => e.Name == process.Entity);
        var others = system.Where(s => s.Service.Name != definition.Service.Name).ToList();
        foreach (var step in process.Steps)
        {
            if (step.Limit is null)
            {
                warnings.Add($"{step.Name} no tiene tiempo límite: si lo que espera no llega nunca, se queda ahí para siempre y nadie se entera.");
            }

            if (step.Moves.Count == 0)
            {
                warnings.Add($"{step.Name} no espera nada: solo sale de ahí cuando se acaba el tiempo{(step.Limit is null ? ", y tampoco tiene" : string.Empty)}.");
            }

            foreach (var move in step.Moves.Where(m => m.When is not null))
            {
                if (SubscriptionOf(definition, move.When!) is { HasHandler: true } own)
                {
                    warnings.Add($"{definition.Service.Name} ya tiene un handler tuyo para {own.EventClass}: con el proceso, lo harán los dos. Si el tuyo ya hace {move.Operation ?? "lo que toca"}, " +
                                 (move.Operation is null ? "quita uno de los dos." : $"quita el evento del proceso y deja solo la operación (--on \"{step.Name}: {move.Operation} -> {move.Goes}\"): se mueve igual."));
                }
            }
        }

        if (process.Steps.Count > 0)
        {
            var reached = new HashSet<string>(StringComparer.Ordinal) { process.Steps[0].Name };
            for (var before = 0; before != reached.Count;)
            {
                before = reached.Count;
                reached.UnionWith(process.Steps.Where(s => reached.Contains(s.Name)).SelectMany(s => s.Moves.Append(s.OnLimit).OfType<ProcessMove>()).Select(m => m.Goes));
            }

            warnings.AddRange(process.Steps.Where(s => !reached.Contains(s.Name)).Select(s => $"Nada lleva a {s.Name}: el proceso empieza en {process.Steps[0].Name}."));
        }

        foreach (var undo in process.Steps.SelectMany(s => s.Moves.Append(s.OnLimit)).OfType<ProcessMove>().Where(m => m.Goes == ProcessMove.Cancelled).Select(m => m.Operation).OfType<string>().Distinct())
        {
            if (entity?.Operations?.FirstOrDefault(o => o.Name == undo) is not { } operation)
            {
                continue;
            }

            if (!operation.Publishes)
            {
                warnings.Add($"{undo} no se publica: los otros servicios no se enteran de que se ha cancelado y no pueden deshacer lo suyo. Publícala: stratum entity operation publish {process.Entity} {undo}.");
            }
            else if (others.Count > 0 && Listeners(definition, process.Entity, operation, others) is { Count: 0 })
            {
                warnings.Add($"Nadie escucha {operation.Event}: si otro servicio tiene algo que deshacer (devolver el dinero, soltar el hueco), que lo escuche.");
            }
        }

        return warnings;
    }

    /// <summary>The services that react to an operation (what "undoing" means in the others).</summary>
    public static IReadOnlyList<string> Listeners(ServiceDefinition definition, string entity, EntityOperation operation, IEnumerable<ServiceDefinition> others)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(operation);
        var topics = IntegrationEvents.Of(definition).Where(e => e.Entity.Name == entity && e.Operation?.Name == operation.Name).Select(e => (e.Entity.Name, e.Name)).ToHashSet();
        return [.. others.Where(o => (o.Subscriptions ?? []).Any(s => s.Service == definition.Service.Name && topics.Contains((s.Entity, s.Event)))).Select(o => o.Service.Name).Order(StringComparer.Ordinal)];
    }

    /// <summary>In words, for the console, the specification and the assistant.</summary>
    public static IReadOnlyList<string> Describe(ProcessDefinition process)
    {
        ArgumentNullException.ThrowIfNull(process);
        List<string> lines = [process.Starts is null ? $"Empieza al crear {process.Entity}." : $"Empieza con {process.Entity}.{process.Starts}."];
        foreach (var step in process.Steps)
        {
            lines.Add($"{step.Name}:");
            lines.AddRange(step.Moves.Select(m => $"  {Describe(m)} → {Goal(m)}"));
            lines.Add(step.Limit is null ? "  sin tiempo límite" : $"  si pasan {step.Limit}: {(step.OnLimit is { } on ? $"{Call(on)} → {Goal(on)}" : "se marca como atascado")}");
        }

        return lines;

        static string Goal(ProcessMove m) => m.Goes switch { ProcessMove.Completed => "terminado", ProcessMove.Cancelled => "cancelado", var step => step };
        static string Describe(ProcessMove m) => m.When is null ? Call(m) : m.Operation is null ? $"llega {m.When}" : $"llega {m.When}: {Call(m)}";
    }

    /// <summary>Its diagram (Mermaid), for the specification.</summary>
    public static string Mermaid(ProcessDefinition process)
    {
        ArgumentNullException.ThrowIfNull(process);
        var s = new StringBuilder("stateDiagram-v2\n    [*] --> ").Append(process.Steps.FirstOrDefault()?.Name).Append(" : ").Append(process.StartsWith).Append('\n');
        static string To(string goes) => goes switch { ProcessMove.Completed => "Terminado", ProcessMove.Cancelled => "Cancelado", _ => goes };
        foreach (var step in process.Steps)
        {
            foreach (var move in step.Moves)
            {
                s.Append($"    {step.Name} --> {To(move.Goes)} : {string.Join(" / ", new[] { move.When, move.Operation }.OfType<string>())}\n");
            }

            if (step.Limit is not null)
            {
                s.Append($"    {step.Name} --> {(step.OnLimit is { } on ? To(on.Goes) : "Atascado")} : pasan {step.Limit}{(step.OnLimit?.Operation is { } o ? " / " + o : string.Empty)}\n");
            }
        }

        foreach (var end in new[] { "Terminado", "Cancelado" }.Where(e => s.ToString().Contains($"--> {e} ", StringComparison.Ordinal)))
        {
            s.Append($"    {end} --> [*]\n");
        }

        return s.ToString().TrimEnd();
    }
}
