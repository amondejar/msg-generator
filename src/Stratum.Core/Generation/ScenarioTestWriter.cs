using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>What the test of a scenario does, as a form (0.95).</summary>
public sealed record ScenarioTestSpec
{
    public const string OnEvent = "event";
    public const string OnApi = "api";
    public const string Other = "other";

    /// <summary>What the "Cuando" is: an event arrives, an action is asked to the API, or something else (written by hand).</summary>
    public string Trigger { get; init; } = Other;

    /// <summary>The event ("BookingConfirmed") and its data, as a person writes it; the ones not here get a sample.</summary>
    public string? Event { get; init; }

    public IReadOnlyDictionary<string, string> Data { get; init; } = new Dictionary<string, string>();

    /// <summary>The event arrives twice.</summary>
    public bool Twice { get; init; }

    /// <summary>The local copy that has to know the event's booking before ("Booking"), and its data.</summary>
    public string? Copy { get; init; }

    public IReadOnlyDictionary<string, string> CopyData { get; init; } = new Dictionary<string, string>();

    /// <summary>The entity that is looked at afterwards, by which property (BookingId): the one with the event's id.</summary>
    public string? Entity { get; init; }

    public string? By { get; init; }

    /// <summary>There is one before the event (an action runs on it), with this data.</summary>
    public bool Before { get; init; }

    public IReadOnlyDictionary<string, string> BeforeData { get; init; } = new Dictionary<string, string>();

    /// <summary>What it must have: each piece of data → its value; a text, that it contains it. Null entity: none must exist.</summary>
    public IReadOnlyDictionary<string, string> Expect { get; init; } = new Dictionary<string, string>();

    /// <summary>None is there afterwards.</summary>
    public bool None { get; init; }

    /// <summary>API: the action, and the answer (204, 404, 422).</summary>
    public string? Operation { get; init; }

    public int Status { get; init; } = 204;
}

/// <summary>
/// Writes the test of a scenario in tests/…/Changes/CamNNTests.cs of its service: the link with the scenario
/// ([Trait]), the service in memory, the event as the consumer would deliver it and what is checked. What the form
/// doesn't say is left in the test as something to write, and it fails until it is.
/// </summary>
public static partial class ScenarioTestWriter
{
    [GeneratedRegex(@"[^A-Za-z0-9]+")]
    private static partial Regex NotWord();

    [GeneratedRegex("[\"“«](?<text>[^\"”»]+)[\"”»]")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\b(?:de|para|a)\s+(?<name>\p{Lu}\p{Ll}+)\b")]
    private static partial Regex Person();

    [GeneratedRegex(@"(?<amount>\d+(?:[.,]\d+)?)\s*(?<currency>€|[A-Z]{3})\b?")]
    private static partial Regex Amount();

    // How a requirement in Spanish talks about an event: enough to propose one, the person changes it.
    private static readonly (string Word, string Event)[] Words =
    [
        ("confirm", "Confirmed"), ("cancel", "Cancelled"), ("fall", "Failed"), ("rechaz", "Failed"), ("devol", "Refunded"), ("devuel", "Refunded"), ("cobr", "Captured"),
        ("captur", "Captured"), ("crea", "Created"), ("nuev", "Created"), ("modific", "Updated"), ("cambi", "Updated"), ("borr", "Deleted"), ("elimin", "Deleted"), ("anul", "Voided"),
        ("pago", "Payment"), ("reserva", "Booking"), ("pedido", "Order"), ("factura", "Invoice"), ("cliente", "Customer"), ("producto", "Product"), ("pista", "Court"),
    ];

    /// <summary>The test file of the change in the service, relative to it.</summary>
    public static string PathOf(SpecChange change, ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(definition);
        return $"tests/{definition.Service.Name}.Api.Tests/Changes/{ClassOf(change)}.cs";
    }

    private static string ClassOf(SpecChange change) => Pascal(change.Id) + "Tests";

    /// <summary>A first answer to the form from what the scenario says and what its handler reads.</summary>
    public static ScenarioTestSpec Suggest(string serviceDirectory, ServiceDefinition definition, ChangeScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(scenario);
        var text = scenario.Title + "\n" + scenario.Body;
        var folded = UserStories.Fold(text).ToLowerInvariant();
        var operation = definition.Entities.SelectMany(e => (e.Operations ?? []).Select(o => (Entity: e, Operation: o)))
            .FirstOrDefault(x => Regex.IsMatch(folded, @"\b(422|404|409)\b") && Similar(x.Operation.Name, folded));
        if (operation.Operation is not null)
        {
            return new ScenarioTestSpec
            {
                Trigger = ScenarioTestSpec.OnApi, Entity = operation.Entity.Name, Operation = operation.Operation.Name,
                Status = int.Parse(Regex.Match(folded, @"\b(422|404|409)\b").Value, CultureInfo.InvariantCulture),
            };
        }

        var chosen = (definition.Subscriptions ?? []).Where(s => s.HasHandler)
            .Select(s => (Event: s, Score: (text.Contains(s.EventClass, StringComparison.Ordinal) ? 10 : 0)
                + Words.Where(w => folded.Contains(w.Word, StringComparison.Ordinal)).Select(w => w.Event).Distinct().Count(w => s.EventClass.Contains(w, StringComparison.Ordinal)) * 2))
            .Where(s => s.Score > 0).OrderByDescending(s => s.Score).Select(s => s.Event).FirstOrDefault();
        if (chosen is null)
        {
            return new ScenarioTestSpec { Entity = definition.Entities.FirstOrDefault()?.Name };
        }

        var handler = Path.Combine(serviceDirectory, HandlerWriter.PathOf(definition, chosen));
        var code = File.Exists(handler) ? File.ReadAllText(handler) : string.Empty;
        var fields = CodeWriter.EventFields(chosen);
        var steps = text.Split('\n').Select(l => l.Trim()).ToList();
        var thenAt = steps.FindIndex(l => l.StartsWith("Entonces", StringComparison.Ordinal));
        var before = string.Join('\n', thenAt < 0 ? steps : steps.Take(thenAt));
        var then = thenAt < 0 ? string.Empty : string.Join('\n', steps.Skip(thenAt));
        var person = Person().Match(before) is { Success: true } p ? p.Groups["name"].Value : null;
        var data = new Dictionary<string, string>();
        if (person is not null && fields.FirstOrDefault(f => f.Property.Type == "string" && f.Name.EndsWith("Name", StringComparison.Ordinal)) is { } name)
        {
            data[name.Name] = person;
        }

        if (Quoted().Match(before) is { Success: true } quoted
            && fields.FirstOrDefault(f => f.Property.Type == "string" && Regex.IsMatch(f.Name, "Reason|Error|Message|Comment|Note|Text")) is { } reason)
        {
            data[reason.Name] = quoted.Groups["text"].Value;
        }

        if (Amount().Match(before) is { Success: true } amount && fields.FirstOrDefault(f => f.Property.Type == "decimal") is { } money)
        {
            data[money.Name] = amount.Groups["amount"].Value;
            if (fields.FirstOrDefault(f => f.Name.EndsWith("Currency", StringComparison.Ordinal)) is { } currency)
            {
                data[currency.Name] = amount.Groups["currency"].Value == "€" ? "EUR" : amount.Groups["currency"].Value;
            }
        }

        var entity = definition.Entities.FirstOrDefault(e => code.Contains($"I{e.Name}Repository", StringComparison.Ordinal) || code.Contains($"db.{e.Plural}", StringComparison.Ordinal))
            ?? definition.Entities.FirstOrDefault();
        var copy = (definition.Replicas ?? []).FirstOrDefault(r => code.Contains($"I{r.Plural} ", StringComparison.Ordinal));
        var key = copy is not null && fields.Any(f => f.Name == copy.Entity + "Id") ? copy.Entity + "Id" : "Id";
        var link = entity?.Properties.FirstOrDefault(x => x.Type == "guid" && (x.Name == chosen.Entity + "Id" || x.Name == key && key != "Id"))
            ?? entity?.Properties.FirstOrDefault(x => x.Type == "guid" && fields.Any(f => f.Name == x.Name));
        var creates = entity is not null && (code.Contains($"{entity.Name}.Create(", StringComparison.Ordinal) || code.Contains($"new {entity.Name}", StringComparison.Ordinal) || code.Length == 0);
        var expect = new Dictionary<string, string>();
        foreach (var field in entity is null ? [] : CodeWriter.EntityFields(definition, entity))
        {
            if (field.Property.Type == PropertyTypes.EnumType)
            {
                var values = definition.Enums?.FirstOrDefault(e => e.Name == field.Property.Enum)?.Values ?? [];
                var said = values.OrderByDescending(v => v.Length).FirstOrDefault(v => Regex.IsMatch(then, $@"\b{Regex.Escape(v)}\b"));
                var state = EntityCodeGen.LifecycleState(definition, entity!);
                if (said is not null)
                {
                    expect[field.Name] = said;
                }
                else if (creates && state is not null && entity!.Lifecycle!.Property == field.Name)
                {
                    expect[field.Name] = state.Value.Initial;
                }
            }
            else if (field.Property.Type == "string" && field.Name.EndsWith("Name", StringComparison.Ordinal) && Person().Match(then) is { Success: true } who)
            {
                expect[field.Name] = who.Groups["name"].Value;
            }
            else if (Quoted().Match(then) is { Success: true } shown && field.Property.Type == "string" && Regex.IsMatch(field.Name, "^(Message|Text|Body|Description|Reason|Comment)$"))
            {
                expect[field.Name] = shown.Groups["text"].Value;
            }
        }

        return new ScenarioTestSpec
        {
            Trigger = ScenarioTestSpec.OnEvent, Event = chosen.EventClass, Data = data, Twice = Regex.IsMatch(folded, @"dos veces|repetid|otra vez"),
            Copy = copy?.Entity,
            CopyData = copy is null || person is null || copy.Properties.FirstOrDefault(x => x.Type == "string" && x.Name.EndsWith("Name", StringComparison.Ordinal)) is not { } copied ? new Dictionary<string, string>() : new Dictionary<string, string> { [copied.Name] = person },
            Entity = entity?.Name, By = link?.Name, Before = !creates, Expect = expect,
            None = Regex.IsMatch(UserStories.Fold(then).ToLowerInvariant(), @"no hay ningun|no se (crea|guarda)"),
        };
    }

    /// <summary>The event's data that carries the id everything hangs from (the booking of a payment), for the entity's property.</summary>
    private static string KeyOf(Subscription subscription, string? by, string? copy)
    {
        var fields = CodeWriter.EventFields(subscription);
        return by is not null && fields.Any(f => f.Name == by) ? by : copy is not null && fields.Any(f => f.Name == copy + "Id") ? copy + "Id" : "Id";
    }

    /// <summary>The test, in the change's file of the service: a new file, or one more method in the one there is.</summary>
    public static WrittenCode Write(string serviceDirectory, ServiceDefinition definition, SpecChange change, ChangeScenario scenario, ScenarioTestSpec spec)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(spec);
        if (scenario.Test is not null)
        {
            throw new StratumException($"«{scenario.Title}» ya tiene su test: {scenario.Test.Class}.{scenario.Test.Method}.");
        }

        var tests = Path.Combine(serviceDirectory, "tests", $"{definition.Service.Name}.Api.Tests");
        if (!Directory.Exists(tests))
        {
            throw new StratumException($"{definition.Service.Name} no tiene proyecto de tests (tests/{definition.Service.Name}.Api.Tests).");
        }

        var types = CodeWriter.Types(serviceDirectory);
        var path = PathOf(change, definition);
        var space = UserCode.Namespace(serviceDirectory, path);
        string Of(string type, Func<string, bool>? where = null) =>
            types[type].Select(t => t.Namespace).FirstOrDefault(where ?? (_ => true)) ?? throw new StratumException($"No se encuentra {type} en el código de {definition.Service.Name}.");
        var usings = new List<string>();
        var aliases = new List<(string, string)>();
        var helpers = new List<string>();
        var body = new StringBuilder();
        var pending = new List<string>();
        var steps = scenario.Body.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("Escenario", StringComparison.Ordinal)).ToList();
        var whenAt = steps.FindIndex(l => l.StartsWith("Cuando", StringComparison.Ordinal));
        var thenAt = steps.FindIndex(l => l.StartsWith("Entonces", StringComparison.Ordinal));
        void Comment(IEnumerable<string> lines) => body.Append(string.Concat(lines.Select(l => $"        // {l}\n")));
        var entity = spec.Entity is null ? null : CodeWriter.Entity(definition, spec.Entity);
        void Use(params string[] helper) => helpers.AddRange(helper);
        void Values(EntityDefinition e)
        {
            usings.Add(Of(e.Name));
            foreach (var p in e.Properties.Where(p => p.Type == PropertyTypes.EnumType && !p.IsList))
            {
                usings.Add(Of(p.Enum!));
            }

            foreach (var p in e.Properties.Where(p => p.IsObject && types[p.Of!].Any()))
            {
                usings.Add(Of(p.Of!));
            }
        }

        Comment(whenAt < 0 ? steps.Take(Math.Max(0, thenAt)) : steps.Take(whenAt));
        var key = "id";
        if (spec.Trigger == ScenarioTestSpec.OnEvent)
        {
            var subscription = CodeWriter.Event(definition, spec.Event ?? throw new StratumException("Elige el evento."));
            var eventSpace = Of(subscription.EventClass, n => n.Contains(".IntegrationEvents", StringComparison.Ordinal));
            var handlerSpace = Of(subscription.EventClass + "Handler", n => n.Contains(".Events", StringComparison.Ordinal));
            var by = spec.By;
            var field = KeyOf(subscription, by, spec.Copy);
            key = EntityCodeGen.Camel(field == "Id" ? subscription.Entity : field[..^2]);
            usings.AddRange([eventSpace, handlerSpace, "Stratum.Messaging"]);
            aliases.AddRange([(subscription.EventClass, eventSpace), (subscription.EventClass + "Handler", handlerSpace)]);
            body.Append($"        var {key} = Guid.NewGuid();\n");
            if (spec.Copy is { } copyName)
            {
                var copy = definition.Replicas?.FirstOrDefault(r => r.Entity == copyName) ?? throw new StratumException($"No hay copia local de {copyName}.");
                usings.Add(Of(copy.Name));
                body.Append($"        await SaveAsync(new {copy.Name}\n        {{\n            Id = {key},\n");
                foreach (var p in copy.Properties)
                {
                    body.Append($"            {p.Name} = {(p.IsList ? "[]" : p.IsObject ? PropertyTypes.Sample(p, definition.Types) : Data(p, p.Name, spec.CopyData))},\n");
                }

                body.Append("            LastEventAt = DateTimeOffset.UnixEpoch,\n        });\n");
                Use("SaveAsync");
            }

            if (spec.Before && entity is not null)
            {
                Values(entity);
                body.Append("        await SaveAsync(").Append(CodeWriter.New(definition, entity, f => f.Name == by ? key : Data(f.Property, f.Name, spec.BeforeData, Initial(definition, entity, f)), "        ")).Append(");\n");
                Use("SaveAsync");
            }

            body.Append('\n');
            Comment(whenAt < 0 ? [] : thenAt < 0 ? steps.Skip(whenAt) : steps.Skip(whenAt).Take(thenAt - whenAt));
            var arguments = new List<string> { $"Id: {(field == "Id" ? key : "Guid.NewGuid()")}" };
            foreach (var p in subscription.Properties)
            {
                arguments.Add($"{p.Name}: " + (p.Name == field ? key
                    : p.IsList ? "[]"
                    : p.IsObject && p.Nullable ? "null"
                    : p.IsObject ? $"new {subscription.EventClass}.{p.Of}({string.Join(", ", (p.Fields ?? []).Select(f => $"{f.Name}: {(f.IsList ? "[]" : Data(f, $"{p.Name}.{f.Name}", spec.Data))}"))})"
                    : Data(p, p.Name, spec.Data)));
            }

            var variable = EntityCodeGen.Camel(subscription.EventClass);
            body.Append($"        var {variable} = new {subscription.EventClass}({string.Join(", ", arguments)});\n");
            var deliver = $"        await DeliverAsync<{subscription.EventClass}Handler, {subscription.EventClass}>({variable});\n";
            body.Append(deliver);
            if (spec.Twice)
            {
                body.Append(deliver);
            }

            Use("DeliverAsync");
            body.Append('\n');
            Comment(thenAt < 0 ? [] : steps.Skip(thenAt));
            if (entity is null || by is null)
            {
                pending.Add("comprueba el resultado");
            }
            else
            {
                Values(entity);
                var found = EntityCodeGen.Camel(entity.Name) is var f && f == key ? "found" : f;
                Use("ReadAsync");
                if (spec.None)
                {
                    body.Append($"        Assert.Empty(await ReadAsync<{entity.Name}>(e => e.{by} == {key}));\n");
                }
                else
                {
                    var checks = CodeWriter.EntityFields(definition, entity).Where(x => !string.IsNullOrWhiteSpace(spec.Expect.GetValueOrDefault(x.Name))).ToList();
                    body.Append($"        {(checks.Count > 0 ? $"var {found} = " : string.Empty)}Assert.Single(await ReadAsync<{entity.Name}>(e => e.{by} == {key}));\n");
                    foreach (var check in checks)
                    {
                        var value = CodeWriter.Literal(check.Property, spec.Expect[check.Name]);
                        body.Append(check.Property.Type == "string" && !check.Name.EndsWith("Name", StringComparison.Ordinal) && !(check.Property.Nullable && value == "null")
                            ? $"        Assert.Contains({value}, {found}.{check.Name}, StringComparison.Ordinal);\n"
                            : value == "null" ? $"        Assert.Null({found}.{check.Name});\n"
                            : value is "true" or "false" ? $"        Assert.{(value == "true" ? "True" : "False")}({found}.{check.Name});\n"
                            : $"        Assert.Equal({value}, {found}.{check.Name});\n");
                    }

                    if (checks.Count == 0 && !spec.Twice)
                    {
                        pending.Add("comprueba qué tiene");
                    }
                }
            }
        }
        else if (spec.Trigger == ScenarioTestSpec.OnApi && entity is not null && spec.Operation is not null)
        {
            var operation = entity.Operations?.FirstOrDefault(o => o.Name == spec.Operation) ?? throw new StratumException($"{entity.Name} no tiene la acción {spec.Operation}.");
            Values(entity);
            usings.Add("System.Net");
            body.Append("        using var client = factory.CreateClient();\n");
            var created = EntityCodeGen.Camel(entity.Name);
            body.Append($"        var {created} = ").Append(CodeWriter.New(definition, entity, f => Data(f.Property, f.Name, spec.BeforeData, Initial(definition, entity, f)), "        ")).Append($";\n        await SaveAsync({created});\n");
            Use("SaveAsync");
            body.Append($"        Assert.Fail({CodeWriter.Quote($"Test por completar: deja {entity.Name} como dice el «Dado» (con sus acciones: por la API, o antes de guardarlo). Después, quita esta línea.")});\n");
            body.Append('\n');
            Comment(whenAt < 0 ? [] : thenAt < 0 ? steps.Skip(whenAt) : steps.Skip(whenAt).Take(thenAt - whenAt));
            var url = $"new Uri($\"/api/v1/{EntityCodeGen.Kebab(entity.Plural)}/{{{created}.Id}}/{EntityCodeGen.Kebab(operation.Name)}\", UriKind.Relative)";
            if (operation.Parameters.Count == 0)
            {
                body.Append($"        var response = await client.PostAsync({url}, null);\n");
            }
            else
            {
                usings.AddRange(["System.Net.Http.Json", Of($"{operation.Name}{entity.Name}Request")]);
                body.Append($"        var response = await client.PostAsJsonAsync({url},\n            new {operation.Name}{entity.Name}Request({string.Join(", ", operation.Parameters.Select(p => $"{p.Name}: {PropertyTypes.Sample(p, definition.Types, contract: true)}"))}));\n");
            }

            body.Append('\n');
            Comment(thenAt < 0 ? [] : steps.Skip(thenAt));
            body.Append($"        Assert.Equal(HttpStatusCode.{(System.Net.HttpStatusCode)spec.Status}, response.StatusCode);\n");
        }
        else
        {
            body.Append("        using var client = factory.CreateClient();\n\n");
            Comment(whenAt < 0 ? [] : steps.Skip(whenAt));
            pending.Add("prepara el «Dado», haz el «Cuando» y comprueba el «Entonces»");
        }

        if (pending.Count > 0)
        {
            body.Append($"        Assert.Fail({CodeWriter.Quote("Test por completar: " + string.Join("; ", pending) + ". Después, quita esta línea.")});\n");
        }

        var full = Path.Combine(serviceDirectory, path);
        var existing = File.Exists(full) ? File.ReadAllText(full).Replace("\r\n", "\n", StringComparison.Ordinal) : null;
        var method = Pascal(scenario.Title);
        method = method.Length == 0 || char.IsDigit(method[0]) ? "Escenario" + method : method;
        for (var i = 2; existing is not null && Regex.IsMatch(existing, $@"\b{method}\("); i++)
        {
            method = Regex.Replace(method, @"_\d+$", string.Empty) + "_" + i.ToString(CultureInfo.InvariantCulture);
        }

        var test = $"    [Fact]\n    [Trait(\"Escenario\", {CodeWriter.Quote($"{change.Id} · {scenario.Title}")})]\n    public async Task {method}()\n    {{\n{body.ToString().TrimEnd()}\n    }}";
        if (!body.ToString().Contains("await ", StringComparison.Ordinal))
        {
            test = test.Replace("public async Task ", "public void ", StringComparison.Ordinal);
        }

        var context = $"{definition.Service.Name}DbContext";
        if (helpers.Count > 0)
        {
            usings.AddRange([Of(context), "Microsoft.Extensions.DependencyInjection"]);
        }

        if (helpers.Contains("ReadAsync"))
        {
            usings.AddRange(["System.Linq.Expressions", "Microsoft.EntityFrameworkCore"]);
        }

        var missing = helpers.Distinct().Where(h => existing is null || !Regex.IsMatch(existing, $@"\b{h}<|\b{h}\(object")).Select(h => Helper(h, context)).ToList();
        string text;
        if (existing is null)
        {
            text = string.Join('\n', CodeWriter.Usings(usings, types, space, [.. aliases])) + (usings.Count > 0 ? "\n\n" : string.Empty)
                + $"namespace {space};\n\n/// <summary>Los escenarios de {change.Id} · {change.Title} que cumple {definition.Service.Name} (docs/cambios).</summary>\n"
                + $"public sealed class {ClassOf(change)}(ApiFactory factory) : IClassFixture<ApiFactory>\n{{\n{string.Join("\n\n", [test, .. missing])}\n}}\n";
        }
        else
        {
            if (!existing.Contains("ApiFactory factory", StringComparison.Ordinal))
            {
                throw new StratumException($"{path} no tiene la forma que espera Stratum (una clase con ApiFactory factory): escribe ahí el test a mano, o cambia el nombre del archivo.");
            }

            // The test after the other tests and before the helpers; a new helper, at the end.
            var lines = existing.Split('\n').ToList();
            var helper = lines.FindIndex(l => l.StartsWith("    private ", StringComparison.Ordinal) && l.Contains('(', StringComparison.Ordinal) && !l.TrimEnd().EndsWith(';'));
            while (helper > 0 && lines[helper - 1].StartsWith("    /", StringComparison.Ordinal))
            {
                helper--;
            }

            if (helper > 0)
            {
                lines.InsertRange(helper, [.. test.Split('\n'), string.Empty]);
                text = missing.Count > 0 ? CodeWriter.Insert(string.Join('\n', lines), string.Join("\n\n", missing)) : string.Join('\n', lines);
            }
            else
            {
                text = CodeWriter.Insert(existing, string.Join("\n\n", [test, .. missing]));
            }

            lines = [.. text.Split('\n')];
            var add = CodeWriter.Usings(usings, types, space, [.. aliases]).Where(u => !lines.Contains(u)).ToLookup(u => u.StartsWith("using System", StringComparison.Ordinal));
            lines.InsertRange(lines.FindLastIndex(l => Regex.IsMatch(l, @"^using [\w.]+;")) + 1, add[false]);
            lines.InsertRange(lines.FindLastIndex(l => l.StartsWith("using System", StringComparison.Ordinal)) + 1, add[true]);
            text = string.Join('\n', lines);
        }

        return new WrittenCode([CodeWriter.Written(serviceDirectory, path, text)], false);
    }

    private static string? Initial(ServiceDefinition definition, EntityDefinition entity, CodeField field) =>
        EntityCodeGen.LifecycleState(definition, entity) is { } state && entity.Lifecycle!.Property == field.Name ? $"{state.Enum}.{state.Initial}" : null;

    /// <summary>The value the person wrote for it, or a sample that says something.</summary>
    private static string Data(PropertyDefinition property, string name, IReadOnlyDictionary<string, string> data, string? otherwise = null) =>
        data.GetValueOrDefault(name) is { Length: > 0 } value ? CodeWriter.Literal(property, value)
        : otherwise ?? (property.Type.ToLowerInvariant() switch
        {
            "datetime" when property.Rules is null => "new DateTimeOffset(2027, 3, 1, 10, 0, 0, TimeSpan.Zero)",
            "decimal" when property.Rules is null => "45m",
            "string" when property.Rules is null && name.EndsWith("Name", StringComparison.Ordinal) => "\"Ana\"",
            "string" when property.Rules is null && name.EndsWith("Currency", StringComparison.Ordinal) => "\"EUR\"",
            _ => PropertyTypes.Sample(property with { ReplicaOf = null }),
        });

    private static string Helper(string name, string context) => name switch
    {
        "DeliverAsync" => $$"""
                // El evento, como lo entregaría el consumidor (en los tests no hay broker), y el guardado que haría el inbox.
                private async Task DeliverAsync<THandler, TEvent>(TEvent integrationEvent)
                    where THandler : IIntegrationEventHandler<TEvent>
                    where TEvent : IntegrationEvent
                {
                    using var scope = factory.Services.CreateScope();
                    var handler = ActivatorUtilities.CreateInstance<THandler>(scope.ServiceProvider);
                    var context = new MessageContext(Guid.NewGuid().ToString(), typeof(TEvent).Name, "test", null, 1);
                    await handler.HandleAsync(integrationEvent, context, CancellationToken.None);
                    await scope.ServiceProvider.GetRequiredService<{{context}}>().SaveChangesAsync();
                }
            """,
        "SaveAsync" => $$"""
                private async Task SaveAsync(object entity)
                {
                    using var scope = factory.Services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<{{context}}>();
                    db.Add(entity);
                    await db.SaveChangesAsync();
                }
            """,
        _ => $$"""
                private async Task<List<T>> ReadAsync<T>(Expression<Func<T, bool>> which)
                    where T : class
                {
                    using var scope = factory.Services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<{{context}}>();
                    return await db.Set<T>().AsNoTracking().Where(which).ToListAsync();
                }
            """,
    };

    private static bool Similar(string operation, string folded) =>
        operation switch
        {
            "Retry" => folded.Contains("reintent", StringComparison.Ordinal),
            _ => folded.Contains(UserStories.Fold(operation).ToLowerInvariant(), StringComparison.Ordinal)
                || Words.Any(w => folded.Contains(w.Word, StringComparison.Ordinal) && w.Event.Length > 4 && w.Event.StartsWith(operation[..Math.Min(5, operation.Length)], StringComparison.OrdinalIgnoreCase)),
        };

    private static string Pascal(string text) =>
        string.Concat(NotWord().Split(UserStories.Fold(text)).Where(w => w.Length > 0).Select((w, i) =>
            w.All(char.IsUpper) && w.Length > 1 ? w[0] + w[1..].ToLowerInvariant() : char.ToUpperInvariant(w[0]) + w[1..]));
}
