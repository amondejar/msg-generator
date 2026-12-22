using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>Something odd in a change's design that isn't an error of its commands (0.92): the step it's about, and why.</summary>
/// <param name="Index">The step (as <see cref="ChangeDesign.Steps"/> counts them), or null: the whole design.</param>
public sealed record DesignWarning(int? Index, string Text);

/// <summary>
/// Changing the design's steps (0.92): editing one in its place (and what uses its name), one single step for the states
/// of an entity, what else goes when one is removed, and what looks wrong before the plan runs.
/// </summary>
public static partial class ChangeDesign
{
    /// <summary>
    /// Puts <paramref name="command"/> where the step number <paramref name="index"/> is. If it renames what the step makes
    /// (an entity, an action, a value list, a property, a new service…), the other steps that use the old name follow.
    /// </summary>
    /// <returns>How many other steps changed with it.</returns>
    public static int Replace(SpecChange change, int index, string command)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(command);
        var steps = Steps(change);
        if (index < 0 || index >= steps.Count)
        {
            throw new StratumException("Ese paso ya no está en el diseño: recarga la página.");
        }

        var step = steps[index];
        var before = Tokens(step.Command).ToList();
        var after = Tokens(command).ToList();
        var states = step.Kind == "values" && before.Count > 3
            ? Services(change).Where(s => Same(s.Name, step.Service)).SelectMany(s => s.Entities)
                .Where(e => e.Lifecycle is { } l && e.Properties.FirstOrDefault(p => p.Name == l.Property)?.Enum == before[3]).Select(e => e.Name).ToList()
            : [];
        var renames = Renames(step, before, after).Select(r => r with { States = states }).ToList();
        var others = 0;
        Rewrite(change, s =>
        {
            if (s.Index == index)
            {
                return command.Trim();
            }

            var words = Tokens(s.Command).ToList();
            var service = s.Service;
            foreach (var rename in renames)
            {
                Follow(words, service, step.Service, rename);
            }

            var text = Join(words);
            if (text == Join(Tokens(s.Command)))
            {
                return s.Command;
            }

            others++;
            return text;
        }, heading => renames.FirstOrDefault(r => r.What == "service" && Same(r.Old, heading))?.New ?? heading);
        return others;
    }

    /// <summary>The other steps of the design that use what a step makes (they'd fail without it), for removing it.</summary>
    public static IReadOnlyList<DesignStep> UsedBy(SpecChange change, int index)
    {
        ArgumentNullException.ThrowIfNull(change);
        var users = new SortedDictionary<int, DesignStep>();
        var pending = new Queue<int>([index]);
        while (pending.TryDequeue(out var next))   // a list → its entity → the entity's actions and states
        {
            foreach (var user in DirectlyUsedBy(change, next))
            {
                if (user.Index != index && users.TryAdd(user.Index, user))
                {
                    pending.Enqueue(user.Index);
                }
            }
        }

        return [.. users.Values];
    }

    private static IReadOnlyList<DesignStep> DirectlyUsedBy(SpecChange change, int index)
    {
        var steps = Steps(change);
        if (index < 0 || index >= steps.Count)
        {
            return [];
        }

        var step = steps[index];
        var w = Tokens(step.Command);
        var made = Made(step.Kind, w);
        if (made is not { } what || step.Kind == "values" && w[2] == "update" || steps.Any(s => s.Index < index && Same(s.Service, step.Service) && Made(s.Kind, Tokens(s.Command)) == what))
        {
            return [];
        }

        // Another name nobody has: the steps that would change with it are the ones that use it.
        const string Probe = "StratumUsedBy";
        var rename = new Rename(what.What, what.Entity, what.Name, Probe);
        return [.. steps.Where(s =>
        {
            if (s.Index == index || step.Kind == "action" && s.Kind == "states")
            {
                return false;   // the states of the entity lose the action's transition by themselves (RemoveStep)
            }

            if (what.What == "service" && Same(s.Service, what.Name))
            {
                return true;
            }

            var words = Tokens(s.Command).ToList();
            Follow(words, s.Service, step.Service, rename);
            return words.Any(x => x.Contains(Probe, StringComparison.Ordinal));
        })];
    }

    /// <summary>
    /// Removes a step, and with <paramref name="users"/> the ones that use it. An action's transition leaves the states of
    /// its entity too (they'd name an action that isn't there).
    /// </summary>
    public static void RemoveStep(SpecChange change, int index, bool users)
    {
        ArgumentNullException.ThrowIfNull(change);
        var steps = Steps(change);
        if (index < 0 || index >= steps.Count)
        {
            return;
        }

        var step = steps[index];
        var gone = users ? UsedBy(change, index).Select(s => s.Index).ToHashSet() : [];
        gone.Add(index);
        var w = Tokens(step.Command);
        Rewrite(change, s =>
        {
            if (gone.Contains(s.Index))
            {
                return null;
            }

            if (step.Kind == "action" && s.Kind == "states" && Same(s.Service, step.Service) && Tokens(s.Command) is var states && states.Count > 3 && states[3] == w[4])
            {
                return WithoutTransition(states, w[5]);
            }

            return s.Command;
        });
    }

    /// <summary>
    /// The transition of an action (from some states to one; <paramref name="to"/> null: it doesn't change the state), in
    /// the single step that has the states of its entity: the previous ones go, so the plan doesn't undo and redo them.
    /// </summary>
    public static void SetTransition(SpecChange change, string service, string entity, string state, string action, IReadOnlyList<string> from, string? to)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(from);
        var lifecycle = Services(change).FirstOrDefault(s => Same(s.Name, service))?.Entities.FirstOrDefault(e => e.Name == entity)?.Lifecycle;
        var transitions = (lifecycle?.Transitions ?? []).ToList();
        var known = transitions.FindIndex(t => t.Operation == action);
        if (known >= 0)
        {
            transitions.RemoveAt(known);
        }

        if (to is { Length: > 0 } && from.Count > 0)
        {
            transitions.Insert(known >= 0 ? known : transitions.Count, new LifecycleTransition { Operation = action, From = from, To = to });
        }

        var steps = Steps(change);
        var old = steps.Where(s => s.Kind == "states" && Same(s.Service, service) && Tokens(s.Command) is var w && w.Count > 3 && w[3] == entity).ToList();
        if (transitions.Count == 0 && old.Count == 0)
        {
            return;
        }

        var command = transitions.Count == 0 ? null
            : Join(["stratum", "entity", "lifecycle", entity, "--state", lifecycle?.Property ?? state,
                .. transitions.SelectMany(t => new[] { "--transition", $"{t.Operation}: {string.Join(", ", t.From)} -> {t.To}" })]);

        // In the place of the last one, if every action it names is made before it; else, at the end.
        var last = old.LastOrDefault()?.Index ?? -1;
        var made = steps.Where(s => s.Kind == "action" && Same(s.Service, service) && Tokens(s.Command) is var w && w.Count > 5 && w[4] == entity).Select(s => s.Index).DefaultIfEmpty(-1).Max();
        var inPlace = last > made;
        Rewrite(change, s => old.All(o => o.Index != s.Index) ? s.Command : inPlace && s.Index == last ? command : null);
        if (command is not null && !inPlace)
        {
            Add(SpecChanges.Find(change.Root, change.Id), service, [command]);
        }
    }

    /// <summary>
    /// Whether what a step makes is already in the system (the design was applied): changing or removing the step then
    /// doesn't undo it there.
    /// </summary>
    public static bool Applied(SpecChange change, DesignStep step)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(step);
        var w = Tokens(step.Command);
        if (Made(step.Kind, w) is not { } made
            || SpecChanges.Services(change.Root).FirstOrDefault(s => Same(SpecChanges.ServiceName(s), made.What == "service" ? made.Name : step.Service))?.Definition is not { } service)
        {
            return false;
        }

        return made.What switch
        {
            "service" => true,
            "entity" => service.Entities.Any(e => e.Name == made.Name),
            "action" => service.Entities.Any(e => e.Name == made.Entity && (e.Operations ?? []).Any(o => o.Name == made.Name)),
            "values" => (service.Enums ?? []).Any(e => e.Name == made.Name),
            _ => service.ValueObjects.Any(v => v.Name == made.Name),
        };
    }

    /// <summary>
    /// How many steps of the design aren't in the system yet, without simulating it: by what each one makes or listens to.
    /// The steps that can't be told that way (states, rules, settings) go with the others.
    /// </summary>
    public static int ToApply(SpecChange change, IReadOnlyList<DesignStep> steps)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(steps);
        var services = SpecChanges.Services(change.Root);
        bool? InSystem(DesignStep step)
        {
            var w = Tokens(step.Command);
            if (step.Kind == "listen" && w.Count > 3)
            {
                return SpecChanges.ResolveService(services, step.Service ?? string.Empty)?.Definition.Subscriptions?.Any(s => $"{s.Entity}.{s.Event}" == w[3]) == true;
            }

            return Made(step.Kind, w) is null ? null : Applied(change, step);
        }

        var known = steps.Select(InSystem).Where(s => s is not null).ToList();
        var missing = known.Count(s => s == false);
        return missing > 0 ? missing
            : known.Count > 0 || change.Status != ChangeStatus.Draft || change.Tasks.Any(t => t.FromPlan) ? 0
            : steps.Count;
    }

    /// <summary>Commands written outside ## Modelo (or with that heading missing): Stratum doesn't see them.</summary>
    public static int Outside(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var file = Path.Combine(change.Folder, "diseno.md");
        return File.Exists(file) ? OutsideLines(Lines(file)).Count : 0;
    }

    /// <summary>Moves to ## Modelo, in order and under their ### service, the commands written outside it.</summary>
    public static int BringInside(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var file = Path.Combine(change.Folder, "diseno.md");
        if (!File.Exists(file))
        {
            return 0;
        }

        var lines = Lines(file);
        var outside = OutsideLines(lines);
        if (outside.Count == 0)
        {
            return 0;
        }

        // Out with them, with their headings and the fences they leave empty.
        var remove = outside.Select(o => o.Line).Concat(outside.Where(o => o.Heading >= 0).Select(o => o.Heading)).ToHashSet();
        var kept = lines.Where((_, i) => !remove.Contains(i)).ToList();
        for (var i = 0; i < kept.Count; i++)
        {
            if (!kept[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            var close = i + 1;
            while (close < kept.Count && kept[close].Trim().Length == 0)
            {
                close++;
            }

            if (close < kept.Count && kept[close].Trim() == "```")
            {
                kept.RemoveRange(i, close - i + 1);
                i--;
            }
            else
            {
                while (++i < kept.Count && kept[i].Trim() != "```")
                {
                    // the inside of a block that stays
                }
            }
        }

        Write(file, kept);
        foreach (var command in outside)
        {
            Add(change, command.Service, [command.Command]);
        }

        return outside.Count;
    }

    /// <summary>What looks wrong in the design although its commands are valid, to say it before applying it.</summary>
    public static IReadOnlyList<DesignWarning> Warnings(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var warnings = new List<DesignWarning>();
        if (Outside(change) is > 0 and var outside)
        {
            warnings.Add(new(null, outside == 1
                ? "Hay 1 comando fuera de «## Modelo»: Stratum no lo ve."
                : $"Hay {outside} comandos fuera de «## Modelo»: Stratum no los ve."));
        }

        var steps = Steps(change);
        var services = Services(change);
        int? Step(string service, Func<IReadOnlyList<string>, bool> which) => steps.LastOrDefault(s => Same(s.Service, service) && which(Tokens(s.Command)))?.Index;

        foreach (var service in services)
        {
            foreach (var entity in service.Entities.Where(e => e.Lifecycle is not null))
            {
                // Only the states this change touches.
                if (Step(service.Name, w => w.Count > 3 && w[2] == "lifecycle" && w[3] == entity.Name) is not { } at)
                {
                    continue;
                }

                var transitions = entity.Lifecycle!.Transitions;
                foreach (var still in transitions.Where(t => t.From.Contains(t.To)))
                {
                    warnings.Add(new(at, $"{still.Operation} sale de {still.To} y vuelve a {still.To}: no cambia el estado. ¿A qué estado debería ir?"));
                }

                if (entity.Properties.FirstOrDefault(p => p.Name == entity.Lifecycle.Property)?.Enum is { } name && service.Enums.TryGetValue(name, out var values))
                {
                    foreach (var value in values.Skip(1).Where(v => transitions.All(t => t.To != v || t.From.All(f => f == v))))
                    {
                        var leaves = transitions.Where(t => t.From.Contains(value) && t.To != value).Select(t => t.Operation).ToList();
                        warnings.Add(new(at, $"Ninguna acción lleva a {value}{(leaves.Count > 0 ? $", así que {string.Join(", ", leaves)} no se podrá hacer nunca" : string.Empty)}."));
                    }
                }
            }
        }

        // Names as C# writes them, and names that look like another one with a slip.
        var known = Known(change, services);
        foreach (var step in steps)
        {
            var w = Tokens(step.Command);
            foreach (var name in Names(step.Kind, w))
            {
                if (char.IsLower(name[0]))
                {
                    warnings.Add(new(step.Index, $"«{name}» empieza en minúscula: en el código quedaría así. ¿{char.ToUpperInvariant(name[0])}{name[1..]}?"));
                }
                else if (!known.Contains(name) && known.FirstOrDefault(k => Slip(k, name)) is { } meant)
                {
                    warnings.Add(new(step.Index, $"«{name}»: ¿querías decir {meant}?"));
                }
            }

            if (step.Kind == "service" && Option(w, "-o") is { Length: > 0 } folder && folder.Any(char.IsUpper)
                && services.Where(s => !s.IsNew).ToList() is { Count: > 0 } others && others.All(s => !s.Name.Any(char.IsUpper)))
            {
#pragma warning disable CA1308 // a folder name, in lower case
                warnings.Add(new(step.Index, $"Las carpetas de los demás servicios van en minúsculas: ¿{folder.ToLowerInvariant()}?"));
#pragma warning restore CA1308
            }
        }

        return warnings;
    }

    // ---------- Names

    /// <param name="What">service, entity, action, values, valueobject, property, value.</param>
    /// <param name="Entity">The entity a property or an action is of; the value list a value is of.</param>
    private sealed record Rename(string What, string? Entity, string Old, string New)
    {
        /// <summary>For a value: the entities whose state is of its list (another list may have the same value).</summary>
        public IReadOnlyCollection<string> States { get; init; } = [];
    }

    private static (string What, string? Entity, string Name)? Made(string kind, IReadOnlyList<string> w) => kind switch
    {
        "service" when Option(w, "-o") is { } folder => ("service", null, folder),
        "entity" when w.Count > 3 => ("entity", null, w[3]),
        "action" when w.Count > 5 => ("action", w[4], w[5]),
        "values" when w.Count > 3 => ("values", null, w[3]),
        "valueobject" when w.Count > 3 => ("valueobject", null, w[3]),
        _ => null,
    };

    private static IEnumerable<Rename> Renames(DesignStep step, List<string> before, List<string> after)
    {
        var kind = step.Kind;
        if (Made(kind, before) is { } old && Made(kind, after) is { } now && old.Name != now.Name && old.Entity == now.Entity)
        {
            yield return new Rename(old.What, old.Entity, old.Name, now.Name);
        }

        // One of its properties (or one of a list's values) has another name in the same place: that's a rename.
        if (kind is "entity" or "properties" && before.Count > 3 && after.Count > 3
            && OneChanged(PropertyNames(Option(before, "--props")), PropertyNames(Option(after, "--props"))) is { } property)
        {
            yield return new Rename("property", before[3], property.Old, property.New);
        }

        if (kind == "values" && before.Count > 3 && OneChanged(List(Option(before, "--values")), List(Option(after, "--values"))) is { } value)
        {
            yield return new Rename("value", after[3], value.Old, value.New);
        }
    }

    private static (string Old, string New)? OneChanged(List<string> before, List<string> after)
    {
        if (before.Count != after.Count)
        {
            return null;
        }

        var changed = before.Zip(after).Where(p => p.First != p.Second).ToList();
        return changed.Count == 1 && !before.Contains(changed[0].Second) && !after.Contains(changed[0].First) ? changed[0] : null;
    }

    // Puts the new name in another step's words, if it uses the old one. "made" is the service of the renamed thing.
    private static void Follow(List<string> w, string? service, string? made, Rename rename)
    {
        if (w.Count < 3)
        {
            return;
        }

        var here = Same(service, made);
        void At(int i, bool when)
        {
            if (when && i < w.Count && w[i] == rename.Old)
            {
                w[i] = rename.New;
            }
        }

        void Prefix(int i, bool when, string old, string value)
        {
            if (when && i < w.Count && w[i].StartsWith(old + ".", StringComparison.Ordinal))
            {
                w[i] = value + w[i][old.Length..];
            }
        }

        void Types(string option)
        {
            if (w.IndexOf(option) is >= 0 and var i && i + 1 < w.Count)
            {
                w[i + 1] = string.Join(", ", List(w[i + 1]).Select(p => p.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon
                    ? p[..(colon + 1)] + Regex.Replace(p[(colon + 1)..], $@"\b{Regex.Escape(rename.Old)}\b", rename.New) : p));
            }
        }

        var publisher = made is not null && (w[1] == "subscribe" && Folder(w[2], made) || w[1] == "replica" && w.Count > 3 && Folder(w[3], made));
        switch (rename.What)
        {
            case "service":
                if (w[1] == "subscribe" && Folder(w[2], rename.Old))
                {
                    w[2] = rename.New;
                }
                else if (w[1] == "replica" && w.Count > 3 && Folder(w[3], rename.Old))
                {
                    w[3] = rename.New;
                }

                break;
            case "values" or "valueobject":
                At(3, here && w[1] is "enum" or "valueobject");
                if (here)
                {
                    Types("--props");
                    Types("--params");
                }

                break;
            case "entity":
                At(3, here && (w[1], w[2]) is ("add", "entity") or ("entity", "update") or ("entity", "lifecycle"));
                At(4, here && (w[1], w[2]) == ("entity", "operation"));
                Prefix(3, here && (w[1], w[2]) == ("rule", "set"), rename.Old, rename.New);
                for (var i = 3; here && (w[1], w[2]) == ("events", "on") && i < w.Count; i++)
                {
                    At(i, true);
                }

                if (here)
                {
                    Types("--props");
                }

                Prefix(3, publisher && w[1] == "subscribe", rename.Old, rename.New);
                At(4, publisher && w[1] == "replica");
                break;
            case "action":
                for (var i = 0; here && (w[1], w[2]) == ("entity", "lifecycle") && w.ElementAtOrDefault(3) == rename.Entity && i < w.Count - 1; i++)
                {
                    if (w[i] == "--transition" && w[i + 1].StartsWith(rename.Old + ":", StringComparison.Ordinal))
                    {
                        w[i + 1] = rename.New + w[i + 1][rename.Old.Length..];
                    }
                }

                if (publisher && w[1] == "subscribe" && w.ElementAtOrDefault(3) == $"{rename.Entity}.{EventOf(rename.Entity!, rename.Old)}")
                {
                    w[3] = $"{rename.Entity}.{EventOf(rename.Entity!, rename.New)}";
                }

                break;
            case "property":
                if (here && (w[1], w[2]) == ("rule", "set") && w.ElementAtOrDefault(3) == $"{rename.Entity}.{rename.Old}")
                {
                    w[3] = $"{rename.Entity}.{rename.New}";
                }

                if (here && (w[1], w[2]) == ("entity", "lifecycle") && w.ElementAtOrDefault(3) == rename.Entity && w.IndexOf("--state") is >= 0 and var state && w.ElementAtOrDefault(state + 1) == rename.Old)
                {
                    w[state + 1] = rename.New;
                }

                if (here && (w[1], w[2]) == ("entity", "update") && w.ElementAtOrDefault(3) == rename.Entity && w.IndexOf("--props") is >= 0 and var props && props + 1 < w.Count)
                {
                    w[props + 1] = string.Join(", ", List(w[props + 1]).Select(p => p.StartsWith(rename.Old + ":", StringComparison.Ordinal) ? rename.New + p[rename.Old.Length..] : p));
                }

                if (publisher && w[1] == "replica" && w.ElementAtOrDefault(4) == rename.Entity && w.IndexOf("--fields") is >= 0 and var fields && fields + 1 < w.Count)
                {
                    w[fields + 1] = string.Join(", ", List(w[fields + 1]).Select(f => f == rename.Old ? rename.New : f));
                }

                break;
            case "value":
                // The states: "Op: From, From -> To".
                for (var i = 0; here && (w[1], w[2]) == ("entity", "lifecycle") && rename.States.Contains(w.ElementAtOrDefault(3)) && i < w.Count - 1; i++)
                {
                    if (w[i] == "--transition" && w[i + 1].Split(':', 2) is [var op, var path])
                    {
                        w[i + 1] = op + ":" + Regex.Replace(path, $@"\b{Regex.Escape(rename.Old)}\b", rename.New);
                    }
                }

                if (here && w[1] == "enum" && w.ElementAtOrDefault(3) == rename.Entity && w.IndexOf("--values") is >= 0 and var values && values + 1 < w.Count)
                {
                    w[values + 1] = string.Join(", ", List(w[values + 1]).Select(v => v == rename.Old ? rename.New : v));
                }

                break;
        }
    }

    private static string? WithoutTransition(IReadOnlyList<string> states, string action)
    {
        var kept = new List<string>();
        var left = 0;
        for (var i = 0; i < states.Count; i++)
        {
            if (states[i] == "--transition" && i + 1 < states.Count)
            {
                if (!states[i + 1].StartsWith(action + ":", StringComparison.Ordinal))
                {
                    kept.Add(states[i]);
                    kept.Add(states[i + 1]);
                    left++;
                }

                i++;
                continue;
            }

            kept.Add(states[i]);
        }

        return left == 0 ? null : Join(kept);
    }

    /// <summary>The event an action publishes, as other services name it ("Confirmed" for Confirm of Booking).</summary>
    internal static string EventOf(string entity, string action)
    {
        var name = ModelRules.DefaultEvent(entity, action);
        return name.StartsWith(entity, StringComparison.Ordinal) ? name[entity.Length..] : name;
    }

    // The names a step makes: its own, its properties, its values, its data.
    private static IEnumerable<string> Names(string kind, IReadOnlyList<string> w)
    {
        var names = kind switch
        {
            "entity" or "valueobject" => w.Skip(3).Take(1).Concat(PropertyNames(Option(w, "--props"))),
            "properties" => PropertyNames(Option(w, "--props")),
            "values" => w.Skip(3).Take(1).Concat(List(Option(w, "--values"))),
            "action" => w.Skip(5).Take(1).Concat(PropertyNames(Option(w, "--params"))),
            _ => [],
        };
        return names.Where(n => n.Length > 0);
    }

    // The names a slip can be compared with: the ones in the change's own text (`BookingCancelled`…) and the events there are.
    private static HashSet<string> Known(SpecChange change, IReadOnlyList<DesignService> services)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { "propuesta.md", "requisitos.md" }.Select(f => Path.Combine(change.Folder, f)).Where(File.Exists))
        {
            foreach (Match word in CamelWord().Matches(File.ReadAllText(file)))
            {
                known.Add(word.Value);
            }
        }

        foreach (var service in services.Where(s => !s.IsNew))
        {
            known.UnionWith(service.Published.Select(p => p.Entity + p.Event));
        }

        return known;
    }

    /// <summary>Two long names that differ in one letter (missing, extra, changed or two swapped): a slip, most likely.</summary>
    private static bool Slip(string a, string b)
    {
        if (a.Length < 7 || Math.Abs(a.Length - b.Length) > 1 || a == b)
        {
            return false;
        }

        var i = 0;
        while (i < Math.Min(a.Length, b.Length) && a[i] == b[i])
        {
            i++;
        }

        // A plural or another ending is another name, not a slip.
        return i < Math.Min(a.Length, b.Length) - 1 && (a.Length == b.Length
            ? a[(i + 1)..] == b[(i + 1)..] || i + 1 < a.Length && a[i] == b[i + 1] && a[i + 1] == b[i] && a[(i + 2)..] == b[(i + 2)..]
            : a.Length > b.Length ? a[(i + 1)..] == b[i..] : a[i..] == b[(i + 1)..]);
    }

    [GeneratedRegex(@"\b[A-Z][a-z]+(?:[A-Z][a-z]+)+\b")]
    private static partial Regex CamelWord();

    // ---------- The file

    // Goes through the design's commands in order: the same text, another one, or null to take the step out.
    private static void Rewrite(SpecChange change, Func<DesignStep, string?> text, Func<string, string>? heading = null)
    {
        var file = Path.Combine(change.Folder, "diseno.md");
        if (!File.Exists(file))
        {
            return;
        }

        var steps = Steps(change);
        var lines = Lines(file);
        var result = new List<string>(lines.Count);
        var inside = false;
        var count = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inside = string.Equals(line[3..].Trim(), "Modelo", StringComparison.OrdinalIgnoreCase);
            }
            else if (inside && heading is not null && line.StartsWith("### ", StringComparison.Ordinal))
            {
                var name = line[4..].Trim();
                result.Add(heading(name) is var other && other != name ? $"### {other}" : raw);
                continue;
            }
            else if (inside && CommandOf(line) is { } command)
            {
                var step = count < steps.Count ? steps[count] : null;
                count++;
                if (step is not null)
                {
                    var now = text(step);
                    if (now is null)
                    {
                        continue;
                    }

                    result.Add(now == command ? raw : raw.Replace(command, now, StringComparison.Ordinal));
                    continue;
                }
            }

            result.Add(raw);
        }

        // A ### service left with nothing (its last step was removed) goes too.
        Write(file, WithoutEmptyBlocks(result));
    }

    private static List<string> WithoutEmptyBlocks(List<string> lines)
    {
        var model = lines.FindIndex(l => string.Equals(l.Trim(), "## Modelo", StringComparison.OrdinalIgnoreCase));
        for (var i = model + 1; model >= 0 && i < lines.Count && !lines[i].TrimStart().StartsWith("## ", StringComparison.Ordinal); i++)
        {
            if (!lines[i].TrimStart().StartsWith("### ", StringComparison.Ordinal))
            {
                continue;
            }

            var end = i + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith("### ", StringComparison.Ordinal) && !lines[end].TrimStart().StartsWith("## ", StringComparison.Ordinal))
            {
                end++;
            }

            if (lines.Skip(i + 1).Take(end - i - 1).All(l => l.Trim().Length == 0 || l.TrimStart().StartsWith("```", StringComparison.Ordinal)))
            {
                lines.RemoveRange(i, end - i);
                i--;
            }
        }

        return lines;
    }

    private static List<(int Line, int Heading, string? Service, string Command)> OutsideLines(List<string> lines)
    {
        var found = new List<(int, int, string?, string)>();
        var inside = false;
        var heading = -1;
        string? service = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inside = string.Equals(line[3..].Trim(), "Modelo", StringComparison.OrdinalIgnoreCase);
                heading = -1;
                service = null;
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                heading = i;
                var name = line[4..].Trim();
                service = string.Equals(name, SpecChanges.SystemGroup, StringComparison.OrdinalIgnoreCase) ? null : name;
            }
            else if (!inside && heading >= 0 && CommandOf(line) is { } command)
            {
                found.Add((i, heading, service, command));   // under a ### service: a step, not a sentence that names a command
            }
        }

        return found;
    }

    private static string? CommandOf(string line) =>
        line.TrimStart('-', '*').Trim().Trim('`').Trim() is var command && command.StartsWith("stratum ", StringComparison.Ordinal) ? command : null;

    private static List<string> Lines(string file) => [.. File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')];

    /// <summary>Words as a command line, in quotes the ones that need them.</summary>
    public static string Join(IEnumerable<string> words) => string.Join(' ', words.Select(Quote));

    private static string? Option(IReadOnlyList<string> w, string name)
    {
        for (var i = 0; i < w.Count - 1; i++)
        {
            if (w[i] == name)
            {
                return w[i + 1];
            }
        }

        return null;
    }

    private static List<string> List(string? text) => [.. (text ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

    private static List<string> PropertyNames(string? props) => [.. List(props).Select(p => p.Split(':', 2)[0].Trim())];

    private static bool Same(string? a, string? b) => string.Equals(a ?? SpecChanges.SystemGroup, b ?? SpecChanges.SystemGroup, StringComparison.OrdinalIgnoreCase);

    private static bool Folder(string path, string service) => string.Equals(path.Replace('\\', '/').Trim('/').Split('/')[^1], service, StringComparison.OrdinalIgnoreCase);
}
