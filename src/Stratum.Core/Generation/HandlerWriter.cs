using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// What a handler does with an event, as a form (0.95). Every value says where it comes from: "event:PlayerName" (the
/// event), "copy:PlayerName" (the local copy), "value:Pending" (fixed), or "text:Tu reserva del {StartAt:dd/MM/yyyy}"
/// (a text with data of the event, or of the copy as {copia.PlayerName}).
/// </summary>
public sealed record HandlerSpec
{
    public const string Create = "create";
    public const string Run = "run";

    /// <summary><see cref="Create"/> an entity, or <see cref="Run"/> one of its actions.</summary>
    public string Action { get; init; } = Create;

    public string Entity { get; init; } = string.Empty;

    /// <summary>Create: each piece of data of the entity → its source. Run: each parameter of the action.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

    /// <summary>Create: it does nothing if there is already one with the same value in these (a repeated event). Empty: always creates.</summary>
    public IReadOnlyList<string> Once { get; init; } = [];

    /// <summary>The local copy it reads ("Booking"), and the event's data with its id. Null: none.</summary>
    public string? Copy { get; init; }

    public string? CopyKey { get; init; }

    /// <summary>Run: the action, and how the entity is found: its property (Id, BookingId) equal to the event's data.</summary>
    public string? Operation { get; init; }

    public string? Find { get; init; }

    public string? FindKey { get; init; }

    /// <summary>When the entity (or the copy) isn't there: true, an error so that the event is retried; false, it's ignored.</summary>
    public bool RetryWhenMissing { get; init; } = true;
}

/// <summary>Writes a handler of yours (and the repository query it needs) from a <see cref="HandlerSpec"/>.</summary>
public static partial class HandlerWriter
{
    [GeneratedRegex(@"\{(?<copy>copia\.|copy\.)?(?<name>[A-Za-z_][\w.]*)(?<format>:[^{}]+)?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\b\w*DbContext\s+(?<name>\w+)\s*[,)]")]
    private static partial Regex Context();

    /// <summary>The handler's file, relative to the service.</summary>
    public static string PathOf(ServiceDefinition definition, Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(subscription);
        return SpecGenerator.HandlerPath(definition, subscription);
    }

    /// <summary>The copies this handler can read: the ones whose id the event carries, and in which data.</summary>
    public static IReadOnlyList<(ReplicaDefinition Copy, string Key)> Copies(ServiceDefinition definition, Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var fields = CodeWriter.EventFields(subscription);
        return [.. (definition.Replicas ?? []).Select(r => (r, r.Service == subscription.Service && r.Entity == subscription.Entity ? "Id"
            : fields.FirstOrDefault(f => f.Name == r.Entity + "Id" && f.Property.Type == "guid")?.Name)).Where(r => r.Item2 is not null).Select(r => (r.r, r.Item2!))];
    }

    /// <summary>A first answer to the form, from the names: what's still empty is for the person to say.</summary>
    public static HandlerSpec Suggest(ServiceDefinition definition, Subscription subscription, string? entityName = null, string? action = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(subscription);
        var entity = definition.Entities.FirstOrDefault(e => e.Name == entityName) ?? definition.Entities.FirstOrDefault();
        if (entity is null)
        {
            return new HandlerSpec();
        }

        var fields = CodeWriter.EventFields(subscription);
        var copy = Copies(definition, subscription).Where(c => !(c.Copy.Service == subscription.Service && c.Copy.Entity == subscription.Entity)).FirstOrDefault();
        var key = fields.FirstOrDefault(f => f.Name != "Id" && f.Property.Type == "guid" && f.Name == copy.Key)?.Name ?? "Id";
        var link = entity.Properties.FirstOrDefault(p => p.Type == "guid" && !p.IsList && p.Name == (key == "Id" ? subscription.Entity + "Id" : key));
        if (action == HandlerSpec.Run)
        {
            var operation = entity.Operations?.FirstOrDefault(o => o.Name.Length > 3 && subscription.Event.StartsWith(o.Name[..^1], StringComparison.OrdinalIgnoreCase)) ?? entity.Operations?.FirstOrDefault();
            return Fill(new HandlerSpec { Action = HandlerSpec.Run, Entity = entity.Name, Operation = operation?.Name, Find = link?.Name ?? "Id", FindKey = key });
        }

        var spec = new HandlerSpec { Entity = entity.Name };
        spec = Fill(spec);
        var once = entity.Properties.Where(p => p == link || p.Type == PropertyTypes.EnumType && spec.Values.GetValueOrDefault(p.Name) == "value:" + subscription.EventClass).Select(p => p.Name).ToList();
        return spec with { Once = link is null ? [] : once };

        HandlerSpec Fill(HandlerSpec s)
        {
            var values = new Dictionary<string, string>();
            foreach (var target in Targets(definition, s))
            {
                values[target.Name] = Guess(target);
            }

            var reads = values.Values.Any(v => v.StartsWith("copy:", StringComparison.Ordinal));
            return s with { Values = values, Copy = reads ? copy.Copy.Entity : null, CopyKey = reads ? copy.Key : null };
        }

        string Guess(CodeField target)
        {
            var p = target.Property;
            if (p.Type == PropertyTypes.EnumType)
            {
                var values = definition.Enums?.FirstOrDefault(e => e.Name == p.Enum)?.Values ?? [];
                return EntityCodeGen.LifecycleState(definition, entity) is { } state && p.Name == entity.Lifecycle!.Property ? "value:" + state.Initial
                    : values.Contains(subscription.EventClass) ? "value:" + subscription.EventClass
                    : string.Empty;
            }

            if (p == link)
            {
                return "event:" + key;
            }

            if (fields.FirstOrDefault(f => f.Name == target.Name && Fits(f.Property, p)) is { } same)
            {
                return "event:" + same.Name;
            }

            if (copy.Copy?.Properties.FirstOrDefault(x => x.Name == p.Name && Fits(x, p)) is { } copied)
            {
                return "copy:" + copied.Name;
            }

            return p.Nullable ? "value:null" : p.Type is "int" or "long" ? "value:0" : p.Type == "bool" ? "value:false" : p.Type == "string" ? "text:" : string.Empty;
        }
    }

    /// <summary>What needs a value: the data of the new entity, or the parameters of the action.</summary>
    public static IReadOnlyList<CodeField> Targets(ServiceDefinition definition, HandlerSpec spec)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(spec);
        var entity = definition.Entities.FirstOrDefault(e => e.Name == spec.Entity);
        return entity is null ? []
            : spec.Action == HandlerSpec.Run ? CodeWriter.Flatten(entity.Operations?.FirstOrDefault(o => o.Name == spec.Operation)?.Parameters ?? [], definition.Types)
            : CodeWriter.EntityFields(definition, entity);
    }

    /// <summary>Whether a piece of data can go in another as it is.</summary>
    public static bool Fits(PropertyDefinition source, PropertyDefinition target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        return !source.IsList && !source.IsObject && source.Type.Equals(target.Type, StringComparison.OrdinalIgnoreCase) && source.Enum == target.Enum && (!source.Nullable || target.Nullable);
    }

    /// <summary>What's still to say (or wrong), in words; empty when it can be written.</summary>
    public static IReadOnlyList<string> Problems(ServiceDefinition definition, Subscription subscription, HandlerSpec spec)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(spec);
        var problems = new List<string>();
        var entity = definition.Entities.FirstOrDefault(e => e.Name == spec.Entity);
        if (entity is null)
        {
            return ["Elige la entidad."];
        }

        if (spec.Action == HandlerSpec.Run)
        {
            if (definition.Architecture != Architectures.CleanDdd || entity.Operations is not { Count: > 0 } operations)
            {
                return [$"{entity.Name} no tiene acciones: añádelas en el diseño, o elige crear."];
            }

            if (!operations.Any(o => o.Name == spec.Operation))
            {
                problems.Add("Elige la acción.");
            }

            var key = CodeWriter.EventFields(subscription).FirstOrDefault(f => f.Name == spec.FindKey);
            if (key?.Property.Type != "guid" || spec.Find != "Id" && entity.Properties.FirstOrDefault(p => p.Name == spec.Find)?.Type != "guid")
            {
                problems.Add($"Di cómo se encuentra {entity.Name}.");
            }
        }

        foreach (var target in Targets(definition, spec))
        {
            try
            {
                if (string.IsNullOrWhiteSpace(spec.Values.GetValueOrDefault(target.Name)))
                {
                    problems.Add($"Falta de dónde sale {target.Name}.");
                }
                else
                {
                    Expression(definition, subscription, spec, target);
                }
            }
            catch (StratumException e)
            {
                problems.Add(e.Message);
            }
        }

        foreach (var name in spec.Action == HandlerSpec.Create ? spec.Once : [])
        {
            if (entity.Properties.FirstOrDefault(p => p.Name == name) is not { IsList: false, IsObject: false })
            {
                problems.Add($"«{name}» no sirve para saber si está repetido.");
            }
        }

        return problems;
    }

    /// <summary>The handler, and the repository with its query when it needs a new one.</summary>
    public static WrittenCode Write(string serviceDirectory, ServiceDefinition definition, Subscription subscription, HandlerSpec spec)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (Problems(definition, subscription, spec) is { Count: > 0 } problems)
        {
            throw new StratumException(string.Join(' ', problems));
        }

        var clean = definition.Architecture == Architectures.CleanDdd;
        var entity = CodeWriter.Entity(definition, spec.Entity);
        var types = CodeWriter.Types(serviceDirectory);
        var path = PathOf(definition, subscription);
        var space = UserCode.Namespace(serviceDirectory, path);
        var event_ = subscription.EventClass;
        string Of(string type, Func<string, bool>? where = null) =>
            types[type].Select(t => t.Namespace).FirstOrDefault(where ?? (_ => true)) ?? throw new StratumException($"No se encuentra {type} en el código de {definition.Service.Name}: regenera el servicio.");
        var eventSpace = Of(event_, n => n.Contains(".IntegrationEvents", StringComparison.Ordinal));
        var usings = new List<string> { eventSpace, "Microsoft.Extensions.Logging", "Stratum.Messaging", Of(entity.Name) };
        var files = new List<WrittenFile>();
        var variable = EntityCodeGen.Camel(entity.Name);
        var many = clean ? EntityCodeGen.Camel(entity.Plural) : "db";
        var dependencies = new List<string>();
        if (clean)
        {
            usings.Add(Of($"I{entity.Name}Repository"));
            dependencies.Add($"I{entity.Name}Repository {many}");
        }
        else
        {
            usings.Add(Of($"{definition.Service.Name}DbContext"));
            dependencies.Add($"{definition.Service.Name}DbContext db");
        }

        var copy = spec.Copy is null ? null : definition.Replicas?.FirstOrDefault(r => r.Entity == spec.Copy);
        var copyVariable = copy is null ? string.Empty : EntityCodeGen.Camel(copy.Entity) is var c && c == variable ? c + "Copy" : EntityCodeGen.Camel(copy.Entity);
        var body = new StringBuilder();
        var retry = $"            ?? throw new InvalidOperationException($\"";
        if (copy is not null)
        {
            var reader = $"I{copy.Plural}";
            usings.Add(Of(reader));
            var name = EntityCodeGen.Camel(PropertyTypes.Pluralize(copy.Entity)) is var n && n == many ? n + "Copy" : n;
            dependencies.Add($"{reader} {name}");
            var id = $"integrationEvent.{spec.CopyKey}";
            void Read()
            {
                body.Append(spec.RetryWhenMissing
                    ? $"        // If it hasn't reached the local copy yet, the error makes the event be retried.\n        var {copyVariable} = await {name}.FindAsync({id}, cancellationToken)\n{retry}{copy.Entity} {{{id}}} isn't in the local copy yet.\");\n\n"
                    : $"        var {copyVariable} = await {name}.FindAsync({id}, cancellationToken);\n        if ({copyVariable} is null)\n        {{\n            return;   // it isn't in the local copy\n        }}\n\n");
            }

            if (spec.Action == HandlerSpec.Create && spec.Once.Count > 0 && !spec.Once.Any(o => spec.Values.GetValueOrDefault(o)?.StartsWith("copy:", StringComparison.Ordinal) == true))
            {
                Once();
                Read();
            }
            else
            {
                Read();
                Once();
            }
        }
        else
        {
            Once();
        }

        string Value(CodeField target)
        {
            var (code, needs) = Expression(definition, subscription, spec, target, copyVariable);
            usings.AddRange(needs);
            if (target.Property.Type == PropertyTypes.EnumType && target.Property.Enum is { } enumeration && code.StartsWith(enumeration + ".", StringComparison.Ordinal))
            {
                usings.Add(Of(enumeration));
            }

            return code;
        }

        // A text with data can pass the length of its column: it's cut, or the event would fail forever.
        string Short(CodeField target)
        {
            var code = Value(target);
            if (target.Property.Type != "string" || !spec.Values[target.Name].StartsWith("text:", StringComparison.Ordinal) || !Placeholder().IsMatch(spec.Values[target.Name]))
            {
                return code;
            }

            var local = EntityCodeGen.Camel(target.Name.Replace(".", string.Empty, StringComparison.Ordinal));
            body.Append($"        var {local} = {code};\n\n");
            var max = ValueRules.MaxLength(target.Property);
            return $"{local}.Length > {max} ? {local}[..{max}] : {local}";
        }

        // An action, only if its state allows it (a repeated event: it's done already).
        var runs = spec.Action == HandlerSpec.Run ? entity.Operations!.First(o => o.Name == spec.Operation) : null;
        var transition = runs is not null && EntityCodeGen.Transition(entity, runs) is not null;
        if (transition)
        {
            body.Append($"        if (!{variable}.Can{runs!.Name})\n        {{\n            return;   // already done (the same event again), or its state doesn't allow it\n        }}\n\n");
        }

        var targets = Targets(definition, spec).ToDictionary(t => t.Name, Short);
        foreach (var valueObject in entity.Properties.Where(p => p.IsObject && spec.Action == HandlerSpec.Create && types[p.Of!].Any()))
        {
            usings.Add(Of(valueObject.Of!));
        }

        if (spec.Action == HandlerSpec.Create)
        {
            var created = CodeWriter.New(definition, entity, f => targets[f.Name], "        ");
            body.Append(clean ? $"        {many}.Add({created});\n" : $"        db.{entity.Plural}.Add({created});\n");
        }
        else
        {
            var operation = runs!;
            var id = $"integrationEvent.{spec.FindKey}";
            var found = spec.Find == "Id" ? $"{many}.GetAsync({id}, cancellationToken)" : $"{many}.{Query(entity.Properties.First(p => p.Name == spec.Find))}({id}, cancellationToken)";
            body.Insert(0, spec.RetryWhenMissing
                ? $"        // If it isn't there yet, the error makes the event be retried.\n        var {variable} = await {found}\n{retry}There is no {entity.Name} for {{{id}}}.\");\n\n"
                : $"        var {variable} = await {found};\n        if ({variable} is null)\n        {{\n            return;   // nothing to do\n        }}\n\n");
            var arguments = operation.Parameters.Select(p =>
                p.IsList ? "[]" : !p.IsObject ? targets[p.Name] : $"new {p.Of}({string.Join(", ", CodeWriter.Flatten([p], definition.Types).Select(f => targets[f.Name]))})");
            body.Append($"        {variable}.{(transition ? "Perform" : string.Empty)}{operation.Name}({string.Join(", ", arguments)});\n");
        }

        var handler = new StringBuilder();
        handler.AppendJoin('\n', CodeWriter.Usings(usings, types, space, (event_, eventSpace))).Append($"\n\nnamespace {space};\n\n");
        if (space.Split('.').Contains(entity.Name))
        {
            handler.Append($"using {entity.Name} = global::{Of(entity.Name)}.{entity.Name};\n\n");
        }

        var what = spec.Action == HandlerSpec.Create
            ? $"creates {entity.Name}{(spec.Once.Count > 0 ? ", only once even if the event arrives again" : string.Empty)}"
            : $"runs {spec.Operation} of {entity.Name}";
        handler.Append($"/// <summary>When {subscription.Service} publishes {event_}: {what}. Written from Stratum's form; it's yours now.</summary>\n")
            .Append($"public sealed partial class {event_}Handler(\n    {string.Join(", ", dependencies)}, ILogger<{event_}Handler> logger)\n    : IIntegrationEventHandler<{event_}>\n{{\n")
            .Append($"    public async Task HandleAsync({event_} integrationEvent, MessageContext context, CancellationToken cancellationToken)\n    {{\n")
            .Append("        ArgumentNullException.ThrowIfNull(integrationEvent);\n        ArgumentNullException.ThrowIfNull(context);\n\n")
            .Append("        LogReceived(logger, integrationEvent.Id, context.Source);\n\n")
            .Append(body)
            .Append("    }\n\n")
            .Append($"    [LoggerMessage(Level = LogLevel.Information, Message = \"{event_} {{Id}} received from {{Source}}\")]\n")
            .Append("    private static partial void LogReceived(ILogger logger, Guid id, string source);\n}\n");
        var text = handler.ToString();
        if (spec.Action == HandlerSpec.Create && spec.Once.Count == 0 && copy is null)
        {
            text = text.Replace("public async Task HandleAsync", "public Task HandleAsync", StringComparison.Ordinal).Replace(body.ToString() + "    }\n", body + "        return Task.CompletedTask;\n    }\n", StringComparison.Ordinal);
        }

        var full = Path.Combine(serviceDirectory, path);
        files.Insert(0, CodeWriter.Written(serviceDirectory, path, text));
        return new WrittenCode(files, File.Exists(full) && UserStories.Implemented(full, invariants: false));

        void Once()
        {
            if (spec.Action != HandlerSpec.Create || spec.Once.Count == 0)
            {
                return;
            }

            var by = spec.Once.Select(name => entity.Properties.First(p => p.Name == name)).ToList();
            var values = by.Select(p => Value(new CodeField(p.Name, p))).ToList();
            string condition;
            if (clean)
            {
                condition = $"await {many}.{Exists(by)}({string.Join(", ", values)}, cancellationToken)";
            }
            else
            {
                usings.Add("Microsoft.EntityFrameworkCore");
                condition = $"await db.{entity.Plural}.AnyAsync(e => {string.Join(" && ", by.Select((p, i) => $"e.{p.Name} == {values[i]}"))}, cancellationToken)";
            }

            body.Append($"        if ({condition})\n        {{\n            return;   // the same event again: already done\n        }}\n\n");
        }

        string Exists(List<PropertyDefinition> by) => Repository(
            "Task<bool>", by, taken => taken ? $"ExistsBy{string.Join("And", by.Select(p => p.Name))}Async" : "ExistsAsync",
            $"Whether there is already a {entity.Name} with {(by.Count == 1 ? "that value" : "those values")}.",
            (db, where) => $"async Task<bool> {{0}} =>\n        db.{entity.Plural}.Local.Any({where})   // added and not saved yet\n        || await db.{entity.Plural}.AnyAsync({where}, cancellationToken);".Replace("db.", db + ".", StringComparison.Ordinal));

        string Query(PropertyDefinition by) => Repository(
            $"Task<{entity.Name}?>", [by], _ => $"FindBy{by.Name}Async", $"The one with that {by.Name}, or null.",
            (db, where) => $"Task<{entity.Name}?> {{0}} =>\n        {db}.{entity.Plural}.FirstOrDefaultAsync({where}, cancellationToken);");

        // The query in the repository (both files are yours): the one there already is, or a new one.
        string Repository(string returns, List<PropertyDefinition> by, Func<bool, string> named, string summary, Func<string, string, string> code)
        {
            var contract = types[$"I{entity.Name}Repository"].First().File;
            var implementation = types[$"{entity.Name}Repository"].Select(t => t.File).FirstOrDefault()
                ?? throw new StratumException($"No se encuentra {entity.Name}Repository.");
            var parameters = string.Join(", ", by.Select(p => $"{PropertyTypes.ToCSharp(p)} {EntityCodeGen.Camel(p.Name)}")) + ", CancellationToken cancellationToken";
            var contractText = File.ReadAllText(contract);
            var implementationText = File.ReadAllText(implementation);
            var there = Regex.Match(contractText, $@"{Regex.Escape(returns)}\s+(?<name>\w+)\({Regex.Escape(parameters)}\)");
            if (there.Success && implementationText.Contains($" {there.Groups["name"].Value}({parameters})", StringComparison.Ordinal))
            {
                return there.Groups["name"].Value;
            }

            var shape = string.Join(", ", by.Select(p => PropertyTypes.ToCSharp(p)));
            var name = there.Success ? there.Groups["name"].Value : named(contractText.Contains(" ExistsAsync(", StringComparison.Ordinal) && shape.Length > 0);
            foreach (var needed in by.Where(p => p.Enum is not null).Select(p => Of(p.Enum!)))
            {
                contractText = WithUsing(contractText, needed);
                implementationText = WithUsing(implementationText, needed);
            }

            if (!there.Success)
            {
                contractText = CodeWriter.Insert(contractText, $"    /// <summary>{summary}</summary>\n    {returns} {name}({parameters});", "void Add(");
                files.Add(CodeWriter.Written(serviceDirectory, Path.GetRelativePath(serviceDirectory, contract).Replace('\\', '/'), contractText));
            }

            var context = Context().Match(implementationText) is { Success: true } m ? m.Groups["name"].Value : "db";
            var where = $"e => {string.Join(" && ", by.Select(p => $"e.{p.Name} == {EntityCodeGen.Camel(p.Name)}"))}";
            implementationText = CodeWriter.Insert(implementationText, "    public " + code(context, where).Replace("{0}", $"{name}({parameters})", StringComparison.Ordinal), "public void Add(");
            files.Add(CodeWriter.Written(serviceDirectory, Path.GetRelativePath(serviceDirectory, implementation).Replace('\\', '/'), implementationText));
            return name;
        }
    }

    /// <summary>The namespace, unless the file sees it already (its own using, or being inside it).</summary>
    private static string WithUsing(string text, string space)
    {
        var own = Regex.Match(text, @"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline).Groups[1].Value;
        return own == space || own.StartsWith(space + ".", StringComparison.Ordinal) || text.Contains($"using {space};", StringComparison.Ordinal) ? text : $"using {space};\n{text}";
    }

    /// <summary>The C# of a value, and the namespaces it needs.</summary>
    internal static (string Code, string[] Usings) Expression(ServiceDefinition definition, Subscription subscription, HandlerSpec spec, CodeField target, string copyVariable = "copy")
    {
        var source = spec.Values.GetValueOrDefault(target.Name) ?? string.Empty;
        var colon = source.IndexOf(':', StringComparison.Ordinal);
        var (kind, value) = colon < 0 ? (string.Empty, source) : (source[..colon], source[(colon + 1)..]);
        CodeField FromEvent(string name) => CodeWriter.EventFields(subscription).FirstOrDefault(f => f.Name == name)
            ?? throw new StratumException($"{subscription.EventClass} no trae «{name}». Trae: {string.Join(", ", CodeWriter.EventFields(subscription).Select(f => f.Name))}.");
        PropertyDefinition FromCopy(string name)
        {
            var replica = definition.Replicas?.FirstOrDefault(r => r.Entity == spec.Copy);
            if (replica is null || !Copies(definition, subscription).Any(c => c.Copy == replica && c.Key == spec.CopyKey))
            {
                throw new StratumException($"Di de qué copia local sale {target.Name}, y con qué dato del evento se busca.");
            }

            return replica.Properties.FirstOrDefault(p => p.Name == name)
                ?? throw new StratumException($"La copia local de {replica.Entity} no tiene «{name}». Tiene: {string.Join(", ", replica.Properties.Select(p => p.Name))}.");
        }

        switch (kind)
        {
            case "event":
                return Fits(FromEvent(value).Property, target.Property) ? ($"integrationEvent.{value}", []) : throw new StratumException($"{value} del evento no es del mismo tipo que {target.Name}.");
            case "copy":
                return Fits(FromCopy(value), target.Property) ? ($"{copyVariable}.{value}", []) : throw new StratumException($"{value} de la copia no es del mismo tipo que {target.Name}.");
            case "value":
                if (target.Property.Type == PropertyTypes.EnumType && value != "null"
                    && definition.Enums?.FirstOrDefault(e => e.Name == target.Property.Enum)?.Values.Contains(value) != true)
                {
                    throw new StratumException($"Elige el valor de {target.Name}.");
                }

                return (CodeWriter.Literal(target.Property, value), []);
            case "text" when target.Property.Type == "string":
                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new StratumException($"Escribe el texto de {target.Name}.");
                }

                var format = false;
                var used = false;
                var code = new StringBuilder("$\"");
                var last = 0;
                void Plain(string text) => code.Append(CodeWriter.Quote(text.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal))[1..^1]);
                foreach (Match m in Placeholder().Matches(value))
                {
                    var fromCopy = m.Groups["copy"].Success;
                    var name = m.Groups["name"].Value;
                    var type = fromCopy ? FromCopy(name).Type : FromEvent(name).Property.Type;
                    Plain(value[last..m.Index]);
                    var shape = m.Groups["format"].Value.Replace("\"", string.Empty, StringComparison.Ordinal).Replace("\\", string.Empty, StringComparison.Ordinal);
                    code.Append('{').Append(fromCopy ? copyVariable : "integrationEvent").Append('.').Append(name).Append(shape).Append('}');
                    format |= type is not ("string" or "guid");
                    used = true;
                    last = m.Index + m.Length;
                }

                Plain(value[last..]);
                code.Append('"');
                return !used ? (CodeWriter.Quote(value), [])
                    : format ? ($"string.Create(CultureInfo.InvariantCulture,\n            {code})", ["System.Globalization"])
                    : (code.ToString(), []);
            default:
                throw new StratumException($"Falta de dónde sale {target.Name}.");
        }
    }
}
