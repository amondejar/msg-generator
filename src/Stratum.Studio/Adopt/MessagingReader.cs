using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stratum.Core.Adopt;

namespace Stratum.Studio.Adopt;

/// <summary>
/// The messages between services. Every system does it its own way (MassTransit, NServiceBus, CAP, a bus of its own over
/// RabbitMQ…), so what's looked for isn't a call named Publish but where an event goes: first who handles each one, which is
/// always written; then who gives one to a bus, however many methods of the system are in between; and what's created and
/// isn't seen to get there (an outbox read later, a mapper) is said to be deduced.
/// </summary>
internal sealed partial class MessagingReader(SystemSources sources)
{
    private readonly Dictionary<string, int> conduits = new(StringComparer.Ordinal);
    private readonly HashSet<string> handled = new(StringComparer.Ordinal);
    private readonly HashSet<string> questions = new(StringComparer.Ordinal);
    private readonly List<(InvocationExpressionSyntax Call, INamedTypeSymbol Type, bool Asks)> published = [];
    private readonly List<(SyntaxNode At, INamedTypeSymbol Event, string? Class, bool Question)> listeners = [];

    /// <summary>What has to be known of the whole system before asking about a service.</summary>
    public void Prepare()
    {
        var trees = sources.Read.Where(p => !p.AppHost).SelectMany(p => p.Trees).Select(t => t.GetRoot()).ToList();
        foreach (var type in trees.SelectMany(r => r.DescendantNodes().OfType<TypeDeclarationSyntax>()))
        {
            Handlers(type);
        }

        var calls = trees.SelectMany(r => r.DescendantNodes().OfType<InvocationExpressionSyntax>()).ToList();
        foreach (var call in calls)
        {
            Subscription(call);
        }

        // From the bus outwards: Publish(evt) → the method that has evt as its parameter → who calls it…
        var seen = new HashSet<InvocationExpressionSyntax>();
        for (var round = 0; round < 6; round++)
        {
            var before = conduits.Count;
            foreach (var call in calls)
            {
                if (!seen.Contains(call) && Given(call) is { } given && Follow(call, given))
                {
                    seen.Add(call);
                }
            }

            if (conduits.Count == before && round > 0)
            {
                break;
            }
        }
    }

    public (List<ReadMessage> Publishes, List<ReadMessage> Listens) Read(IReadOnlyList<SyntaxTree> trees)
    {
        var own = trees.ToHashSet();
        bool Mine(SyntaxNode node) => own.Contains(node.SyntaxTree);
        var listens = new List<ReadMessage>();
        foreach (var (at, type, handler, question) in listeners.Where(l => Mine(l.At)))
        {
            if (listens.All(l => l.Name != type.Name))
            {
                listens.Add(Message(type, at, Certainty.Sure, handler) with { Question = question });
            }
        }

        var publishes = new List<ReadMessage>();
        foreach (var (call, type, asks) in published.Where(p => Mine(p.Call)))
        {
            if (publishes.All(p => p.Name != type.Name))
            {
                publishes.Add(Message(type, call, Certainty.Sure, CodeText.Method(call)) with { Question = asks });
            }
        }

        // What it asks and waits for (MassTransit's IRequestClient<ReserveStock>).
        foreach (var tree in trees)
        {
            foreach (var asked in tree.GetRoot().DescendantNodes().OfType<GenericNameSyntax>().Where(g => g.Identifier.ValueText == "IRequestClient"))
            {
                if (asked.TypeArgumentList.Arguments is [var question] && sources.Model(question).GetTypeInfo(question).Type is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } type && publishes.All(p => p.Name != type.Name))
                {
                    publishes.Add(Message(type, asked, Certainty.Sure, CodeText.Method(asked)) with { Question = true });
                }
            }

            foreach (var creation in tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                if (sources.Model(creation).GetTypeInfo(creation).Type is INamedTypeSymbol type && IsEvent(type) && publishes.All(p => p.Name != type.Name) && !Loose(creation))
                {
                    publishes.Add(Message(type, creation, Certainty.Deduced, CodeText.Method(creation)));
                }
            }
        }

        return (publishes, listens);
    }

    /// <summary>The names of the raw topics and queues a service uses, without a class for the message.</summary>
    public void Raw(IReadOnlyList<SyntaxTree> trees, List<ReadMessage> publishes, List<ReadMessage> listens, List<Doubt> doubts)
    {
        foreach (var root in trees.Select(t => t.GetRoot()))
        {
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                // CAP, Dapr and Azure Functions say it with an attribute.
                var topic = CodeText.Argument(CodeText.Attribute(method, "CapSubscribe")) ?? CodeText.Argument(CodeText.Attribute(method, "Topic"), 1)
                    ?? method.ParameterList.Parameters.SelectMany(p => p.AttributeLists).SelectMany(l => l.Attributes)
                        .Where(a => CodeText.NameOf(a.Name) is "ServiceBusTrigger" or "RabbitMQTrigger" or "KafkaTrigger" or "EventHubTrigger" or "QueueTrigger").Select(a => CodeText.Argument(a)).FirstOrDefault();
                if (topic is not null)
                {
                    Name(topic, method, listens);
                }
            }

            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name, Expression: var receiver } || call.ArgumentList.Arguments is not [var first, ..])
                {
                    continue;
                }

                var type = sources.Model(receiver).GetTypeInfo(receiver).Type?.Name ?? string.Empty;
                var text = sources.Model(first).GetTypeInfo(first.Expression).Type?.SpecialType == SpecialType.System_String;
                if (!text)
                {
                    continue;
                }

                if (name is "ProduceAsync" or "Produce" && type.Contains("Producer", StringComparison.Ordinal) || name == "CreateSender" || name is "Publish" or "PublishAsync" && type == "ICapPublisher"
                    || name == "PublishEventAsync" && type == "DaprClient")
                {
                    Name(name == "PublishEventAsync" ? call.ArgumentList.Arguments.ElementAtOrDefault(1)?.Expression ?? first.Expression : first.Expression, call, publishes);
                }
                else if (name == "Subscribe" && type.Contains("Consumer", StringComparison.Ordinal) || name is "CreateProcessor" or "CreateReceiver")
                {
                    Name(first.Expression, call, listens);
                }
            }
        }

        void Name(ExpressionSyntax expression, SyntaxNode at, List<ReadMessage> list)
        {
            var topic = CodeText.Text(expression, sources);
            if (topic.Contains("{?}", StringComparison.Ordinal))
            {
                doubts.Add(new Doubt("events", "Usa un topic o una cola cuyo nombre no está escrito en el código (vendrá de la configuración)", "It uses a topic or queue whose name isn't written in the code (it comes from the settings)", CodeText.Line(at), sources.Place(at)));
            }
            else if (list.All(l => l.Name != topic))
            {
                list.Add(new ReadMessage(topic, sources.Place(at), Certainty.Deduced) { Topic = topic, Class = CodeText.Method(at) });
            }
        }
    }

    // class X : IConsumer<OrderPaid>, IIntegrationEventHandler<OrderPaid>, IHandleMessages<OrderPaid>
    private void Handlers(TypeDeclarationSyntax type)
    {
        if (type is InterfaceDeclarationSyntax || type.Modifiers.Any(SyntaxKind.AbstractKeyword) || type.TypeParameterList is not null)
        {
            return;
        }

        // By convention, without saying it: class OrderPaidHandler { Handle(OrderPaid message) } (Wolverine and the like).
        if (type.Identifier.ValueText.EndsWith("Handler", StringComparison.Ordinal) || type.Identifier.ValueText.EndsWith("Consumer", StringComparison.Ordinal))
        {
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Modifiers.Any(SyntaxKind.PublicKeyword) && m.Identifier.ValueText is "Handle" or "HandleAsync" or "Consume" or "ConsumeAsync"))
            {
                if (method.ParameterList.Parameters.FirstOrDefault()?.Type is { } first && sources.Model(first).GetTypeInfo(first).Type is INamedTypeSymbol heard && Concrete(heard) && IsEventName(heard)
                    && type.BaseList?.Types.Any(t => t.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(n => n.Identifier.ValueText == heard.Name)) != true)
                {
                    listeners.Add((type, heard, type.Identifier.ValueText, false));
                    handled.Add(heard.Name);
                }
            }
        }

        foreach (var based in type.BaseList?.Types.Select(t => t.Type) ?? [])
        {
            var name = CodeText.NameOf(based);
            if (CodeText.ArgumentsOf(based) is not [var message] || !HandlerName().IsMatch(name) || name.Contains("Domain", StringComparison.Ordinal))
            {
                continue;
            }

            if (CodeText.NameOf(message) is "Batch" or "Fault" && CodeText.ArgumentsOf(message) is [var inner])
            {
                message = inner;
            }

            if (sources.Model(message).GetTypeInfo(message).Type is INamedTypeSymbol symbol)
            {
                // It answers: a question, not an event.
                var question = type.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "RespondAsync" or "Respond" } && Mentions(i, symbol, type));
                listeners.Add((type, symbol, type.Identifier.ValueText, question));
                handled.Add(symbol.Name);
                if (question)
                {
                    questions.Add(symbol.Name);
                }
            }
        }
    }

    // In a class that handles several, only the ones whose Consume answers.
    private bool Mentions(InvocationExpressionSyntax answer, INamedTypeSymbol message, TypeDeclarationSyntax type) =>
        answer.FirstAncestorOrSelf<MethodDeclarationSyntax>() is not { } method
        || method.ParameterList.Parameters.Any(p => p.Type is not null && p.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(n => n.Identifier.ValueText == message.Name));

    // eventBus.Subscribe<OrderPaid, Handler>(), AddSubscription<…>(), SubscribeToIntegrationEvent<OrderPaid>(bus)
    private void Subscription(InvocationExpressionSyntax call)
    {
        var name = call.Expression switch { MemberAccessExpressionSyntax m => m.Name, SimpleNameSyntax s => s, _ => null };
        if (name is not GenericNameSyntax { TypeArgumentList.Arguments: [var message, ..] } generic || !SubscribeName().IsMatch(generic.Identifier.ValueText)
            || sources.Model(message).GetTypeInfo(message).Type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } type || type.DeclaringSyntaxReferences.Length == 0
            || sources.Owner(call).LeftOut is not null)
        {
            return;
        }

        // The messages inside a mobile app, a mediator… are nobody else's.
        if (!IsEventName(type) && !handled.Contains(type.Name))
        {
            return;
        }

        var handler = generic.TypeArgumentList.Arguments.Count > 1 && generic.TypeArgumentList.Arguments[1] is IdentifierNameSyntax h ? h.Identifier.ValueText : null;
        listeners.Add((call, type, handler, false));
        handled.Add(type.Name);
    }

    /// <summary>The event a call gives to something that publishes it: a bus, or a method of the system that ends in one.</summary>
    private ExpressionSyntax? Given(InvocationExpressionSyntax call)
    {
        var name = call.Expression switch { MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText, SimpleNameSyntax s => s.Identifier.ValueText, _ => string.Empty };
        var arguments = call.ArgumentList.Arguments;
        if (arguments.Count == 0)
        {
            return null;
        }

        var symbol = Called(call);
        if (symbol is not null && conduits.TryGetValue(Key(symbol), out var index))
        {
            return arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == symbol.Parameters.ElementAtOrDefault(index)?.Name)?.Expression ?? arguments.ElementAtOrDefault(index)?.Expression;
        }

        if (name is not ("Publish" or "PublishAsync" or "PublishBatch" or "Send" or "SendAsync" or "SendLocal" or "Raise" or "SchedulePublish" or "ScheduleSend" or "Request" or "RequestAsync" or "GetResponse"
                or "SaveEventAsync" or "SaveEvent" or "AddAsync" or "Add" or "SaveMessageAsync" or "StoreAsync" or "EnqueueAsync") || call.Expression is not MemberAccessExpressionSyntax { Expression: var receiver })
        {
            return null;
        }

        var bus = sources.Model(receiver).GetTypeInfo(receiver).Type?.Name ?? string.Empty;
        // Kept to be sent later is sent too (an outbox); a bus isn't told to add.
        var keeps = name is "SaveEventAsync" or "SaveEvent" or "AddAsync" or "Add" or "SaveMessageAsync" or "StoreAsync" or "EnqueueAsync";
        return keeps ? Outbox().IsMatch(bus) ? arguments[0].Expression : null : Bus().IsMatch(bus) && !Mediator().IsMatch(bus) ? arguments[0].Expression : null;
    }

    /// <summary>What is given is a class: published. It's the parameter of the method it's in: that method publishes what it's given.</summary>
    private bool Follow(InvocationExpressionSyntax call, ExpressionSyntax given)
    {
        var model = sources.Model(given);

        // Publish<OrderPaid>(new { … }): the class is the type argument.
        if (call.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { TypeArgumentList.Arguments: [var written, ..] } }
            && model.GetTypeInfo(written).Type is INamedTypeSymbol { TypeKind: not TypeKind.Error } named && named.DeclaringSyntaxReferences.Length > 0 && !named.IsAbstract | named.TypeKind == TypeKind.Interface)
        {
            published.Add((call, named, Asks(call)));
            return true;
        }

        if (given is IdentifierNameSyntax && model.GetSymbolInfo(given).Symbol is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Ordinary } method } parameter && !Concrete(parameter.Type))
        {
            Conduit(method, parameter.Ordinal);
            return true;
        }

        var types = Types(given, 0).Where(Concrete).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToList();
        published.AddRange(types.Select(t => (call, t, Asks(call))));
        return types.Count > 0;
    }

    private static bool Asks(InvocationExpressionSyntax call) => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Request" or "RequestAsync" or "GetResponse" };

    /// <summary>What an expression may be: its class, or the ones it's given when it's only said to be an event.</summary>
    private IEnumerable<INamedTypeSymbol> Types(ExpressionSyntax expression, int depth)
    {
        var model = sources.Model(expression);
        if (model.GetTypeInfo(expression).Type is INamedTypeSymbol { TypeKind: not TypeKind.Error } type && Concrete(type))
        {
            return [type];
        }

        return depth > 5 ? [] : expression switch
        {
            ParenthesizedExpressionSyntax p => Types(p.Expression, depth + 1),
            CastExpressionSyntax c => Types(c.Expression, depth + 1),
            AwaitExpressionSyntax a => Types(a.Expression, depth + 1),
            ConditionalExpressionSyntax c => Types(c.WhenTrue, depth + 1).Concat(Types(c.WhenFalse, depth + 1)),
            SwitchExpressionSyntax s => s.Arms.SelectMany(a => Types(a.Expression, depth + 1)),
            // dto.Adapt<OrderPlaced>(), mapper.Map<OrderPlaced>(dto): from a package, but it says what it gives.
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax { TypeArgumentList.Arguments: [.., var made] } } } => model.GetTypeInfo(made).Type is INamedTypeSymbol m ? [m] : [],
            IdentifierNameSyntax when model.GetSymbolInfo(expression).Symbol is ILocalSymbol { DeclaringSyntaxReferences: [var local] } symbol => Given(local.GetSyntax(), symbol.Name).SelectMany(v => Types(v, depth + 1)),
            _ => [],
        };
    }

    private static IEnumerable<ExpressionSyntax> Given(SyntaxNode variable, string name)
    {
        if (variable is VariableDeclaratorSyntax { Initializer.Value: var first })
        {
            yield return first;
        }

        foreach (var assignment in variable.FirstAncestorOrSelf<MemberDeclarationSyntax>()?.DescendantNodes().OfType<AssignmentExpressionSyntax>() ?? [])
        {
            if (assignment.Left is IdentifierNameSyntax left && left.Identifier.ValueText == name)
            {
                yield return assignment.Right;
            }
        }
    }

    private void Conduit(IMethodSymbol method, int index)
    {
        conduits.TryAdd(Key(method), index);
        foreach (var contract in method.ContainingType.AllInterfaces.SelectMany(i => i.GetMembers(method.Name).OfType<IMethodSymbol>())
                     .Where(m => SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(m), method)))
        {
            conduits.TryAdd(Key(contract), index);
        }
    }

    private static string Key(IMethodSymbol method)
    {
        var original = method.ReducedFrom ?? method.OriginalDefinition;
        return $"{original.ContainingType?.OriginalDefinition.ToDisplayString()}.{original.Name}/{method.OriginalDefinition.Parameters.Length}";
    }

    private IMethodSymbol? Called(InvocationExpressionSyntax call)
    {
        var info = sources.Model(call).GetSymbolInfo(call);
        return (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) as IMethodSymbol;
    }

    // An event of the system with a class of its own: not the base of all of them, nor a type parameter.
    private static bool Concrete(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsAbstract: false, TypeKind: TypeKind.Class or TypeKind.Struct, DeclaringSyntaxReferences.Length: > 0 } named && !BaseName().IsMatch(named.Name);

    private bool IsEvent(INamedTypeSymbol type) => Concrete(type) && !IsInside(type) && !questions.Contains(type.Name) && (handled.Contains(type.Name) || IsEventName(type));

    // An event of the domain, that doesn't leave the service, even if the one that does is called the same.
    private static bool IsInside(INamedTypeSymbol type) =>
        type.Name.EndsWith("DomainEvent", StringComparison.Ordinal) || type.Interfaces.Concat(CodeText.Bases(type)).Any(b => b.Name is "IDomainEvent" or "DomainEvent" or "DomainEventBase" or "INotification") && !IsEventName(type);

    private static bool IsEventName(INamedTypeSymbol type) =>
        type.Name.EndsWith("IntegrationEvent", StringComparison.Ordinal) || CodeText.Bases(type).Any(b => b.Name == "IntegrationEvent" || b.Name == "IntegrationEventBase") || type.AllInterfaces.Any(i => i.Name is "IIntegrationEvent");

    // Made to be thrown away or to be read back (a deserializer's sample, a log): not published.
    private static bool Loose(BaseObjectCreationExpressionSyntax creation) => creation.Parent is ExpressionStatementSyntax;

    private ReadMessage Message(INamedTypeSymbol type, SyntaxNode at, Certainty certainty, string? by) => new(type.Name, sources.Place(at is TypeDeclarationSyntax t ? t.Identifier.GetLocation() : at.GetLocation()), certainty)
    {
        FullName = type.ToDisplayString(),
        Fields = type.DeclaringSyntaxReferences.Length == 0 ? null : CodeText.Fields(type),
        Class = by,
        Topic = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>().Select(d => CodeText.Argument(CodeText.Attribute(d, "EntityName", "Topic", "MessageUrn", "EventName")))
            .Where(a => a is not null).Select(a => CodeText.Text(a, sources)).FirstOrDefault(),
    };

    [GeneratedRegex("^I(Consumer|HandleMessages|AmStartedByMessages|AmInitiatedBy|Subscriber|\\w*(Integration|Message|BusEvent)\\w*(Handler|Consumer|Listener|Subscriber)|EventConsumer|EventListener)$")]
    private static partial Regex HandlerName();

    [GeneratedRegex("^(Add|Create|Register)?Subscri(be|ption|beTo|beAsync)\\w*$")]
    private static partial Regex SubscribeName();

    [GeneratedRegex("Bus|PublishEndpoint|SendEndpoint|MessageSession|MessageHandlerContext|ConsumeContext|EventPublisher|MessagePublisher|MessageSender|EventProducer|OutboxPublisher")]
    private static partial Regex Bus();

    [GeneratedRegex("Outbox|EventLog|MessageStore")]
    private static partial Regex Outbox();

    [GeneratedRegex("Mediat|^IPublisher$|^ISender$|DomainEvent|ServiceBusSender|ServiceBusClient")]
    private static partial Regex Mediator();

    [GeneratedRegex("^I?(Integration)?(Event|Message|IntegrationEvent)(Base)?$|^(Outbox|Inbox)|^(Email|Sms|Mail)Message$")]
    private static partial Regex BaseName();
}
