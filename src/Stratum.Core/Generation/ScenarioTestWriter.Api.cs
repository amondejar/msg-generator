using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>The scenarios that start at the API (0.97): one is created, changed or asked an action; what it answers and what's left.</summary>
public static partial class ScenarioTestWriter
{
    /// <summary>In a reference: one that exists, one that doesn't. In what is checked: the same that was sent.</summary>
    public const string Existing = "existing";
    public const string Unknown = "unknown";
    public const string Sent = "sent";

    [GeneratedRegex(@"[\w.+-]+@[\w-]+(?:\.[\w-]+)+")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b(?<word>\p{L}+)(?:\s+(?:de|es|en|a|igual a))?\s+(?<number>-?\d+(?:[.,]\d+)?)\b")]
    private static partial Regex Measure();

    [GeneratedRegex(@"\b(20[014]|40[0349]|422)\b")]
    private static partial Regex Answer();

    [GeneratedRegex(@"\b(\d+|una|dos|tres|cuatro|cinco|tercer\w*|cuart\w*|quint\w*)\s+(vez|veces|reintento\w*|intento\w*)\b")]
    private static partial Regex Times();

    // Folded Spanish → how the code calls it: enough to propose something, the person changes it.
    private static readonly (string Word, string Name)[] Nouns =
    [
        ("jugador", "Player"), ("reserva", "Booking"), ("pago", "Payment"), ("pedido", "Order"), ("cliente", "Customer"), ("producto", "Product"), ("pista", "Court"),
        ("factura", "Invoice"), ("aviso", "Notif"), ("notificacion", "Notif"), ("club", "Club"), ("tarjeta", "Card"), ("torneo", "Tournament"), ("equipo", "Team"),
        ("socio", "Member"), ("usuario", "User"), ("empleado", "Employee"), ("proveedor", "Supplier"), ("articulo", "Item"), ("curso", "Course"), ("partido", "Match"),
    ];

    private static readonly (string Word, string Name)[] Measures =
    [
        ("nivel", "Level"), ("precio", "Price"), ("importe", "Amount"), ("cantidad", "Quantity"), ("edad", "Age"), ("total", "Total"), ("duracion", "Duration"), ("duran", "Duration"),
        ("stock", "Stock"), ("plazas", "Capacity"), ("descuento", "Discount"), ("peso", "Weight"), ("puntos", "Points"), ("numero", "Number"),
    ];

    private static readonly (string Word, string Name)[] Verbs =
    [
        ("se da de baja", "Deactivate"), ("dar de baja", "Deactivate"), ("desactiv", "Deactivate"), ("reactiv", "Reactivate"), ("activ", "Activate"), ("confirm", "Confirm"), ("cancel", "Cancel"),
        ("anul", "Void"), ("anul", "Cancel"), ("devuel", "Refund"), ("devol", "Refund"), ("reembols", "Refund"), ("reintent", "Retry"), ("archiv", "Archive"), ("aprueb", "Approve"), ("aprob", "Approve"),
        ("rechaz", "Reject"), ("captur", "Capture"), ("cobr", "Capture"), ("paga", "Pay"), ("envia", "Ship"), ("envia", "Send"), ("cierr", "Close"), ("cerr", "Close"), ("complet", "Complete"), ("termin", "Finish"),
        ("public", "Publish"), ("bloque", "Block"), ("desbloque", "Unblock"), ("suspend", "Suspend"), ("inicia", "Start"), ("empieza", "Start"), ("marca", "Mark"),
    ];

    private static readonly (string Word, string Name)[] States =
    [
        ("inactiv", "Inactive"), ("de baja", "Inactive"), ("activ", "Active"), ("cancelad", "Cancelled"), ("confirmad", "Confirmed"), ("pendient", "Pending"), ("pagad", "Paid"), ("cobrad", "Captured"), ("devuelt", "Refunded"),
        ("reembolsad", "Refunded"), ("fallid", "Failed"), ("enviad", "Sent"), ("enviad", "Shipped"), ("cerrad", "Closed"), ("abiert", "Open"), ("archivad", "Archived"), ("aprobad", "Approved"), ("rechazad", "Rejected"),
        ("completad", "Completed"), ("terminad", "Finished"), ("borrador", "Draft"), ("publicad", "Published"), ("bloquead", "Blocked"),
    ];

    private static string Folded(string text) => UserStories.Fold(text).ToLowerInvariant();

    private static string Part(IReadOnlyList<string> steps, string from, string? to)
    {
        var start = steps.ToList().FindIndex(l => l.StartsWith(from, StringComparison.Ordinal));
        var end = to is null ? -1 : steps.ToList().FindIndex(l => l.StartsWith(to, StringComparison.Ordinal));
        return start < 0 ? string.Empty : string.Join('\n', steps.Skip(start).Take((end < start ? steps.Count : end) - start));
    }

    /// <summary>The form of a scenario that starts at the API, or null if it doesn't look like one.</summary>
    private static ScenarioTestSpec? SuggestApi(ServiceDefinition definition, ChangeScenario scenario)
    {
        var steps = scenario.Body.Split('\n').Select(l => l.Trim()).ToList();
        var (given, when, then) = (Part(steps, "Dad", "Cuando"), Part(steps, "Cuando", "Entonces"), Part(steps, "Entonces", null));
        var asked = Folded(when);
        if (when.Length == 0 || Regex.IsMatch(asked, @"\b(recib|llega\b|llegan\b|evento)"))
        {
            return null;
        }

        var rejected = Regex.IsMatch(Folded(then), @"rechaz|no se (puede|guarda|crea|admite)|no deja|\berror\b|\b4\d\d\b");
        var answer = Answer().Match(then) is { Success: true } code ? int.Parse(code.Value, CultureInfo.InvariantCulture) : (int?)null;
        var notSaved = Regex.IsMatch(Folded(then), @"no se (guarda|crea)|solo (queda|hay)|sin guardar|no queda");
        var clean = definition.Architecture == Architectures.CleanDdd;

        // An action of an entity: the entity by its name, or the only one with an action that sounds like it.
        var actions = definition.Entities.SelectMany(e => (e.Operations ?? []).Select(o => (Entity: e, Operation: o)))
            .Select(x => (x.Entity, x.Operation, Score: Named(x.Operation.Name, asked) ? 3
                : Verbs.Where(v => asked.Contains(v.Word, StringComparison.Ordinal) && x.Operation.Name.StartsWith(v.Name, StringComparison.Ordinal)).Select(v => v.Word.Length).DefaultIfEmpty(0).Max() is var n and > 0 ? 1 + n / 100.0 : 0))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score + (Says(x.Entity.Name, asked) ? 0.5 : 0)).ToList();
        if (actions.Count > 0)
        {
            var (entity, operation, _) = actions[0];
            return new ScenarioTestSpec
            {
                Trigger = ScenarioTestSpec.OnApi, Entity = entity.Name, Operation = operation.Name, Status = answer ?? (rejected ? 422 : 204),
                BeforeState = StateIn(definition, entity, Folded(given)), Expect = ExpectIn(definition, entity, then),
            };
        }

        var creates = Regex.IsMatch(asked, @"\b(da de alta|dar de alta|se cre[ae]|crear|crea\b|registr|se añade|se anade|post\b|se guarda)");
        var updates = !creates && Regex.IsMatch(asked, @"\b(modific|se cambi|actualiz|se edit|put\b)");
        if (!creates && !updates)
        {
            return null;
        }

        var target = definition.Entities.Select(e => (Entity: e, At: Where(e.Name, asked))).Where(x => x.At >= 0).OrderBy(x => x.At).Select(x => x.Entity).FirstOrDefault()
            ?? definition.Entities.FirstOrDefault(e => Where(e.Name, Folded(given)) >= 0) ?? definition.Entities.FirstOrDefault();
        if (target is null)
        {
            return null;
        }

        var data = DataIn(definition, target, when);
        var before = DataIn(definition, target, given);
        // «Dado un jugador con el email X, cuando se da de alta otro con el email X»: two of them. «Dado los datos de…»: one.
        var other = updates || Regex.IsMatch(Folded(given), @"\b(ya hay|ya existe|existe un)") || before.Keys.Any(k => data.ContainsKey(k)) && !Folded(given).Contains("los datos", StringComparison.Ordinal);
        if (!other)
        {
            foreach (var (name, value) in before)
            {
                data.TryAdd(name, value);
            }

            before.Clear();
        }

        var text = Folded(scenario.Title + "\n" + given + "\n" + when);
        var broken = false;
        foreach (var reference in target.Properties.Where(p => !p.IsList && (p.ReplicaOf ?? p.References) is not null))
        {
            var of = (reference.ReplicaOf ?? reference.References)!;
            if (!Says(of, text) && !text.Contains(reference.Name.ToLowerInvariant(), StringComparison.Ordinal))
            {
                continue;
            }

            if (Regex.IsMatch(text, @"desconocid|no existe|no es de ningun|inexistente"))
            {
                (data[reference.Name], broken) = (Unknown, true);
            }
            else if (!Regex.IsMatch(text, $@"\bsin (su |un |una |indicar )?({string.Join('|', WordsOf(of).Append(reference.Name.ToLowerInvariant()).Select(Regex.Escape))})"))
            {
                data[reference.Name] = Existing;
            }
        }

        // A rule of the model the data breaks is a 400; the rest (repeated, unknown), the architecture's.
        var invalid = CodeWriter.EntityFields(definition, target).Any(f => data.GetValueOrDefault(f.Name) is { } v && f.Property.Rules is { } r
            && decimal.TryParse(v.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) && (n < r.Min || n > r.Max));
        var expect = rejected ? Nothing() : ExpectIn(definition, target, then);
        if (!rejected)
        {
            foreach (var reference in target.Properties.Where(p => !p.IsList && (p.ReplicaOf ?? p.References) is not null))
            {
                if (data.GetValueOrDefault(reference.Name) == Existing)
                {
                    expect[reference.Name] = Sent;
                }
                else if (reference.Nullable && Regex.IsMatch(Folded(then), $@"\bsin (su |un |una )?({string.Join('|', WordsOf((reference.ReplicaOf ?? reference.References)!).Select(Regex.Escape))})"))
                {
                    expect[reference.Name] = "null";
                }
            }

            foreach (var field in CodeWriter.EntityFields(definition, target).Where(f => ValueRules.IsNumber(f.Property) || f.Name.EndsWith("Name", StringComparison.Ordinal)))
            {
                if (data.ContainsKey(field.Name))
                {
                    expect.TryAdd(field.Name, Sent);
                }
            }

            if (creates && EntityCodeGen.LifecycleState(definition, target) is { } state)
            {
                expect.TryAdd(target.Lifecycle!.Property, state.Initial);
            }
        }

        return new ScenarioTestSpec
        {
            Trigger = creates ? ScenarioTestSpec.OnCreate : ScenarioTestSpec.OnUpdate, Entity = target.Name, Data = data, Before = other, BeforeData = before, Expect = expect, NotSaved = creates && (notSaved || rejected),
            Status = answer ?? (!rejected ? creates ? 201 : 204 : invalid || !broken && !other && !clean ? 400 : clean && !invalid ? 422 : 400),
        };

        static Dictionary<string, string> Nothing() => [];
    }

    private static bool Named(string name, string folded) => Regex.IsMatch(folded, $@"\b{Regex.Escape(name.ToLowerInvariant())}");

    private static IEnumerable<string> WordsOf(string entity) =>
        Nouns.Where(n => entity.StartsWith(n.Name, StringComparison.Ordinal)).Select(n => n.Word).Append(entity.ToLowerInvariant());

    private static int Where(string entity, string folded) =>
        WordsOf(entity).Select(w => Regex.Match(folded, $@"\b{Regex.Escape(w)}") is { Success: true } m ? m.Index : -1).Where(i => i >= 0).DefaultIfEmpty(-1).Min();

    private static bool Says(string entity, string folded) => Where(entity, folded) >= 0;

    private static string? StateIn(ServiceDefinition definition, EntityDefinition entity, string folded)
    {
        if (EntityCodeGen.LifecycleState(definition, entity) is not { } state)
        {
            return null;
        }

        var values = definition.Enums!.First(e => e.Name == state.Enum).Values;
        return values.OrderByDescending(v => v.Length).FirstOrDefault(v => Named(v, folded))
            ?? States.Where(s => Regex.IsMatch(folded, $@"\b{s.Word}")).Select(s => s.Name).FirstOrDefault(values.Contains)
            ?? state.Initial;
    }

    private static Dictionary<string, string> DataIn(ServiceDefinition definition, EntityDefinition entity, string text)
    {
        var data = new Dictionary<string, string>();
        var fields = CodeWriter.EntityFields(definition, entity);
        if (Email().Match(text) is { Success: true } email && fields.FirstOrDefault(f => f.Property.Type == "string" && (f.Property.Rules?.Format == TextFormats.Email || f.Name.EndsWith("Email", StringComparison.Ordinal))) is { } mail)
        {
            data[mail.Name] = email.Value;
        }

        if (Person().Match(text) is { Success: true } who && fields.FirstOrDefault(f => f.Property.Type == "string" && f.Name.EndsWith("Name", StringComparison.Ordinal)) is { } name)
        {
            data[name.Name] = who.Groups["name"].Value;
        }

        foreach (Match m in Measure().Matches(text))
        {
            var word = Folded(m.Groups["word"].Value);
            var field = fields.FirstOrDefault(f => ValueRules.IsNumber(f.Property)
                && (Measures.Any(x => word.StartsWith(x.Word, StringComparison.Ordinal) && f.Name.Contains(x.Name, StringComparison.Ordinal)) || f.Name.Equals(word, StringComparison.OrdinalIgnoreCase)));
            if (field is not null)
            {
                data.TryAdd(field.Name, m.Groups["number"].Value.Replace(',', '.'));
            }
        }

        return data;
    }

    private static Dictionary<string, string> ExpectIn(ServiceDefinition definition, EntityDefinition entity, string then)
    {
        var expect = DataIn(definition, entity, then);
        var folded = Folded(then);
        foreach (var field in entity.Properties.Where(p => p.Type == PropertyTypes.EnumType && !p.IsList))
        {
            var values = definition.Enums?.FirstOrDefault(e => e.Name == field.Enum)?.Values ?? [];
            if ((values.OrderByDescending(v => v.Length).FirstOrDefault(v => Regex.IsMatch(then, $@"\b{Regex.Escape(v)}\b"))
                ?? States.Where(s => Regex.IsMatch(folded, $@"\b{s.Word}")).Select(s => s.Name).FirstOrDefault(values.Contains)) is { } value)
            {
                expect[field.Name] = value;
            }
        }

        return expect;
    }

    /// <summary>The actions that take the entity from its first state to <paramref name="state"/>, the shortest way (null: there's none).</summary>
    public static IReadOnlyList<EntityOperation>? PathTo(ServiceDefinition definition, EntityDefinition entity, string? state)
    {
        if (string.IsNullOrEmpty(state) || EntityCodeGen.LifecycleState(definition, entity) is not { } start || state == start.Initial)
        {
            return [];
        }

        var ways = new Queue<(string At, List<EntityOperation> Way)>([(start.Initial, [])]);
        var seen = new HashSet<string>(StringComparer.Ordinal) { start.Initial };
        while (ways.TryDequeue(out var now))
        {
            foreach (var t in entity.Lifecycle!.Transitions.Where(t => t.From.Contains(now.At) && seen.Add(t.To)))
            {
                List<EntityOperation> way = [.. now.Way, entity.Operations!.First(o => o.Name == t.Operation)];
                if (t.To == state)
                {
                    return way;
                }

                ways.Enqueue((t.To, way));
            }
        }

        return null;
    }

    /// <summary>What <see cref="WriteApi"/> leaves for the rest of the file.</summary>
    private sealed record ApiParts(StringBuilder Body, List<string> Usings, List<string> Helpers, List<string> Pending, Func<string, string> Of);

    private static void WriteApi(ServiceDefinition definition, EntityDefinition entity, ScenarioTestSpec spec, IReadOnlyList<string> steps, ApiParts parts)
    {
        var (body, usings, helpers, pending, of) = parts;
        var whenAt = steps.ToList().FindIndex(l => l.StartsWith("Cuando", StringComparison.Ordinal));
        var thenAt = steps.ToList().FindIndex(l => l.StartsWith("Entonces", StringComparison.Ordinal));
        void Comment(IEnumerable<string> lines) => body.Append(string.Concat(lines.Select(l => $"        // {l}\n")));
        var name = entity.Name;
        var path = $"/api/v1/{EntityCodeGen.Kebab(entity.Plural)}";
        var status = $"HttpStatusCode.{(System.Net.HttpStatusCode)spec.Status}";
        var done = spec.Status < 400;
        usings.AddRange(["System.Net", "System.Net.Http.Json", of(name + "Request")]);
        foreach (var p in entity.Properties.Where(p => p.Type == PropertyTypes.EnumType))
        {
            usings.Add(of(p.Enum!));
        }

        foreach (var p in entity.Properties.Where(p => (p.IsObject || p.IsObjectList) && PropertyTypes.SingleValueOf(p, definition.Types) is null))
        {
            usings.Add(of(PropertyTypes.ContractName(p.Of!)));
        }

        Comment(whenAt < 0 ? [] : steps.Take(whenAt));
        body.Append($"        using var client = factory.{(definition.Features.Auth ? "CreateAuthenticatedClient" : "CreateClient")}();\n");
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);

        string Parent(string target)
        {
            if (parents.TryGetValue(target, out var known))
            {
                return known;
            }

            // A row of this service it needs first: saved as it is, without going through its API.
            var parent = CodeWriter.Entity(definition, target);
            var variable = parents[target] = EntityCodeGen.Camel(target) is var v && v is "client" or "request" or "response" or "saved" ? v + "Row" : v;
            var needed = parent.Properties.Where(p => p.References is not null && !p.IsList && !p.Nullable && p.References != target).ToDictionary(p => p.Name, p => Parent(p.References!) + ".Id");
            usings.Add(of(target));
            foreach (var p in parent.Properties.Where(p => p.Type == PropertyTypes.EnumType && !p.IsList))
            {
                usings.Add(of(p.Enum!));
            }

            foreach (var p in parent.Properties.Where(p => p.IsObject))
            {
                usings.Add(of(p.Of!));
            }

            body.Append($"        var {variable} = ").Append(CodeWriter.New(definition, parent,
                f => needed.GetValueOrDefault(f.Name) ?? (f.Property.References is not null ? "null" : ValueRules.IsUnique(f.Property) ? One(f.Property) : Data(f.Property, f.Name, new Dictionary<string, string>(), Initial(definition, parent, f))), "        "))
                .Append($";\n        await SaveAsync({variable});\n");
            helpers.Add("SaveAsync");
            return variable;
        }

        string One(PropertyDefinition p)
        {
            helpers.Add("samples");
            return PropertyTypes.UniqueSample(p, "Interlocked.Increment(ref samples)");
        }

        string Value(PropertyDefinition p, string field, IReadOnlyDictionary<string, string> data)
        {
            var given = data.GetValueOrDefault(field) is { Length: > 0 } v ? v : null;
            if ((p.ReplicaOf ?? p.References) is { } target && !p.IsList)
            {
                return given == Unknown ? "Guid.NewGuid()"
                    : given is null && p.Nullable || given == "null" ? "null"
                    : p.ReplicaOf is not null ? $"TestReplicas.{target}" : $"{Parent(target)}.Id";
            }

            if (p.IsList)
            {
                return p.IsLink ? "[]" : PropertyTypes.Sample(p, definition.Types, contract: true);
            }

            if (PropertyTypes.SingleValueOf(p, definition.Types) is { } single)
            {
                return (data.GetValueOrDefault(field) ?? data.GetValueOrDefault($"{field}.{single.Name}")) is { Length: > 0 } text ? CodeWriter.Literal(single with { Nullable = p.Nullable }, text) : PropertyTypes.Sample(p, definition.Types, contract: true);
            }

            if (p.IsObject)
            {
                var inner = definition.Types?.FirstOrDefault(t => t.Name == p.Of)?.Properties ?? [];
                return p.Nullable && !inner.Any(f => data.ContainsKey($"{field}.{f.Name}")) ? "null"
                    : $"new {PropertyTypes.ContractName(p.Of!)}({string.Join(", ", inner.Select(f => $"{f.Name}: {Value(f, $"{field}.{f.Name}", data)}"))})";
            }

            return given is not null ? CodeWriter.Literal(p, given)
                : EntityCodeGen.LifecycleState(definition, entity) is { } state && entity.Lifecycle!.Property == field ? $"{state.Enum}.{state.Initial}"
                : ValueRules.IsUnique(p) || p.Rules?.Format == TextFormats.Email && p.Rules.Example is null ? One(p)
                : p.Nullable ? "null"
                : Data(p, p.Name, new Dictionary<string, string>());
        }

        string Request(IReadOnlyDictionary<string, string> data)
        {
            var values = entity.Properties.Select(p => $"            {p.Name}: {Value(p, p.Name, data)}").ToList();
            return $"new {name}Request(\n{string.Join(",\n", values)})";
        }

        string Relative(string address) => $"new Uri({address}, UriKind.Relative)";

        string Ask(EntityOperation operation, string address, IReadOnlyDictionary<string, string> data)
        {
            var url = $"new Uri($\"{address}/{EntityCodeGen.Kebab(operation.Name)}\", UriKind.RelativeOrAbsolute)";
            return operation.Parameters.Count == 0
                ? $"client.PostAsync({url}, null)"
                : $"client.PostAsJsonAsync({url}, new {operation.Name}{name}Request({string.Join(", ", operation.Parameters.Select(p =>
                    $"{p.Name}: {(data.GetValueOrDefault(p.Name) is { Length: > 0 } v ? CodeWriter.Literal(p, v) : PropertyTypes.Sample(p, definition.Types, contract: true))}"))}))";
        }

        void Read(string address)
        {
            usings.Add(of(name + "Response"));
            body.Append($"        var saved = await client.GetFromJsonAsync<{name}Response>({address});\n        Assert.NotNull(saved);\n");
            foreach (var check in CodeWriter.EntityFields(definition, entity).Where(f => !string.IsNullOrWhiteSpace(spec.Expect.GetValueOrDefault(f.Name))))
            {
                var expected = spec.Expect[check.Name];
                var single = check.Name.Contains('.', StringComparison.Ordinal) && entity.Properties.FirstOrDefault(p => p.Name == check.Name.Split('.')[0]) is { } holder && PropertyTypes.SingleValueOf(holder, definition.Types) is not null;
                var actual = "saved." + (single ? check.Name.Split('.')[0] : check.Name);
                var value = expected == Sent ? $"request.{check.Name}" : expected == "null" ? "null" : CodeWriter.Literal(check.Property, expected);
                body.Append(value == "null" ? $"        Assert.Null({actual});\n"
                    : value is "true" or "false" ? $"        Assert.{(value == "true" ? "True" : "False")}({actual});\n"
                    : $"        Assert.Equal({value}, {actual});\n");
            }
        }

        var when = whenAt < 0 ? [] : thenAt < 0 ? steps.Skip(whenAt).ToList() : steps.Skip(whenAt).Take(thenAt - whenAt).ToList();
        if (spec.Trigger == ScenarioTestSpec.OnCreate)
        {
            if (spec.Before)
            {
                var other = Request(spec.BeforeData);
                body.Append($"        await CreateAsync(client, \"{path}\", {other});\n");
                helpers.Add("CreateAsync");
            }

            var request = Request(spec.Data);   // before the line: it may save what it needs first
            body.Append($"        var request = {request};\n");
            if (spec.NotSaved)
            {
                usings.Add(of(name));
                helpers.Add("ReadAsync");
                body.Append($"        var before = (await ReadAsync<{name}>(_ => true)).Count;\n");
            }

            body.Append('\n');
            Comment(when);
            body.Append($"        using var response = await client.PostAsJsonAsync({Relative($"\"{path}\"")}, request);\n\n");
            Comment(thenAt < 0 ? [] : steps.Skip(thenAt));
            body.Append($"        Assert.Equal({status}, response.StatusCode);\n");
            if (spec.NotSaved)
            {
                body.Append($"        Assert.Equal(before, (await ReadAsync<{name}>(_ => true)).Count);\n");
            }
            else if (done)
            {
                Read("response.Headers.Location");
            }

            return;
        }

        var variableOf = EntityCodeGen.Camel(name) is var camel && camel is "client" or "request" or "response" or "saved" ? camel + "Url" : camel;
        var missing = spec.Status == 404;
        if (missing)
        {
            body.Append($"        var {variableOf} = $\"{path}/{{Guid.NewGuid()}}\";\n");
        }
        else
        {
            var first = Request(spec.BeforeData);
            body.Append($"        var {variableOf} = await CreateAsync(client, \"{path}\", {first});\n");
            helpers.Add("CreateAsync");
            var way = PathTo(definition, entity, spec.BeforeState) ?? throw new StratumException($"Ninguna acción de {name} lo deja en {spec.BeforeState}.");
            foreach (var step in way)
            {
                if (step.Parameters.Count > 0)
                {
                    usings.Add(of($"{step.Name}{name}Request"));
                }

                body.Append($"        Assert.Equal(HttpStatusCode.NoContent, (await {Ask(step, $"{{{variableOf}}}", new Dictionary<string, string>())}).StatusCode);\n");
            }

            if (Times().IsMatch(Folded(string.Join('\n', steps.Take(Math.Max(0, whenAt))))))
            {
                body.Append($"        Assert.Fail({CodeWriter.Quote($"Test por completar: deja {name} como dice el «Dado» (repite las acciones que haga falta). Después, quita esta línea.")});\n");
            }
        }

        if (spec.Trigger == ScenarioTestSpec.OnUpdate)
        {
            var changed = Request(spec.Data);
            body.Append($"        var request = {changed};\n\n");
            Comment(when);
            body.Append($"        using var response = await client.PutAsJsonAsync({(missing ? Relative(variableOf) : variableOf)}, request);\n\n");
        }
        else
        {
            var operation = entity.Operations?.FirstOrDefault(o => o.Name == spec.Operation) ?? throw new StratumException($"{name} no tiene la acción {spec.Operation}.");
            if (operation.Parameters.Count > 0)
            {
                usings.Add(of($"{operation.Name}{name}Request"));
            }

            body.Append('\n');
            Comment(when);
            body.Append($"        using var response = await {Ask(operation, $"{{{variableOf}}}", spec.Data)};\n\n");
        }

        Comment(thenAt < 0 ? [] : steps.Skip(thenAt));
        body.Append($"        Assert.Equal({status}, response.StatusCode);\n");
        if (!missing && (done || spec.Expect.Values.Any(v => !string.IsNullOrWhiteSpace(v))))
        {
            Read(variableOf);
        }

        if (done && spec.Trigger == ScenarioTestSpec.OnApi && !spec.Expect.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
        {
            pending.Add("comprueba qué ha cambiado");
        }
    }
}
