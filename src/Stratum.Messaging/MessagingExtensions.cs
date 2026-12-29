using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Stratum.Messaging;

public static class MessagingExtensions
{
    /// <summary>
    /// Integration events between services: <see cref="IEventBus"/> (outbox), the outbox dispatcher and the
    /// consumers of the registered handlers. Choose a broker (UseInMemory, Stratum.Messaging.Kafka,
    /// Stratum.Messaging.AzureServiceBus) and, with a database, Stratum.Messaging.EntityFrameworkCore for a transactional outbox.
    /// </summary>
    /// <param name="serviceName">Source of published events and subscription name (configurable in Messaging:ServiceName).</param>
    public static MessagingBuilder AddStratumMessaging(this IHostApplicationBuilder builder, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        var services = builder.Services;
        services.AddOptions<MessagingOptions>()
            .Configure(o => o.ServiceName = serviceName)
            .BindConfiguration(MessagingOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IEventBus, OutboxEventBus>();

        // Outbox and inbox in memory unless a database takes over (UseEntityFramework): without a database the
        // outbox doesn't survive a restart.
        services.TryAddSingleton<InMemoryOutbox>();
        services.TryAddScoped<IOutboxWriter>(sp => sp.GetRequiredService<InMemoryOutbox>());
        services.TryAddScoped<IOutboxStore>(sp => sp.GetRequiredService<InMemoryOutbox>());
        services.TryAddSingleton<IInbox, InMemoryInbox>();
        services.TryAddSingleton<InMemoryJournal>();
        services.TryAddScoped<IMessageJournal>(sp => sp.GetRequiredService<InMemoryJournal>());
        services.TryAddSingleton<MessagingDiagnostics>();
        services.TryAddSingleton<ProcessLimits>();
        services.TryAddSingleton<ProcessDiagnostics>();
        services.TryAddScoped<ProcessEvents>();

        var registry = services.Select(d => d.ImplementationInstance).OfType<HandlerRegistry>().FirstOrDefault();
        if (registry is null)
        {
            registry = new HandlerRegistry();
            services.AddSingleton(registry);
            services.AddSingleton<OutboxDispatcher>();
            services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcher>());
            services.AddSingleton<IntegrationEventConsumer>();
            services.AddHostedService(sp => sp.GetRequiredService<IntegrationEventConsumer>());
            services.AddSingleton<ProcessClock>();
            services.AddHostedService(sp => sp.GetRequiredService<ProcessClock>());
        }

        return new MessagingBuilder(services, registry);
    }
}

/// <summary>Fluent configuration returned by AddStratumMessaging.</summary>
public sealed class MessagingBuilder(IServiceCollection services, HandlerRegistry registry)
{
    public IServiceCollection Services { get; } = services;

    /// <summary>
    /// In-process broker: events don't leave this process (tests, or one service alone). The outbox and inbox are
    /// in memory too, unless Stratum.Messaging.EntityFrameworkCore puts them in the database.
    /// </summary>
    public MessagingBuilder UseInMemory()
    {
        Services.TryAddSingleton<InMemoryTransport>();
        Services.Replace(ServiceDescriptor.Singleton<IMessageTransport>(sp => sp.GetRequiredService<InMemoryTransport>()));
        return this;
    }

    /// <summary>
    /// The modular monolith's broker: events go between the modules of this process (<see cref="InProcessTransport.Shared"/>).
    /// </summary>
    public MessagingBuilder UseInProcess()
    {
        Services.Replace(ServiceDescriptor.Singleton<IMessageTransport>(InProcessTransport.Shared));
        return this;
    }

    /// <summary>
    /// The service's broker (<paramref name="broker"/>: UseKafka, UseAzureServiceBus, UseInMemory), unless it runs as a
    /// module of a modular monolith (<c>Messaging:Transport = in-process</c>, set by the monolith's host): then the
    /// events go between the modules of the process and the broker isn't configured at all.
    /// </summary>
    public MessagingBuilder UseBroker(IConfiguration configuration, Action<MessagingBuilder> broker)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(broker);
        if (string.Equals(configuration[$"{MessagingOptions.SectionName}:Transport"], InProcessTransportName, StringComparison.OrdinalIgnoreCase))
        {
            return UseInProcess();
        }

        broker(this);
        return this;
    }

    /// <summary>The value of Messaging:Transport for the modules of a modular monolith.</summary>
    public const string InProcessTransportName = "in-process";

    public MessagingBuilder AddHandler<TEvent, THandler>()
        where TEvent : class, IIntegrationEvent
        where THandler : class, IIntegrationEventHandler<TEvent>
    {
        if (registry.Add(typeof(TEvent), typeof(THandler)))
        {
            Services.TryAddScoped<THandler>();
        }

        return this;
    }

    /// <summary>Every IIntegrationEventHandler&lt;T&gt;, IIntegrationEventMapper and ProcessDefinition in the assembly.</summary>
    public MessagingBuilder AddFromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        foreach (var type in assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false }))
        {
            foreach (var contract in type.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IIntegrationEventHandler<>)))
            {
                if (registry.Add(contract.GetGenericArguments()[0], type))
                {
                    Services.TryAddScoped(type);
                }
            }

            if (typeof(IIntegrationEventMapper).IsAssignableFrom(type))
            {
                Services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IIntegrationEventMapper), type));
            }

            if (typeof(ProcessDefinition).IsAssignableFrom(type))
            {
                Services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(ProcessDefinition), type));
            }

            if (typeof(IProcessBacklog).IsAssignableFrom(type))
            {
                Services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IProcessBacklog), type));
            }
        }

        return this;
    }

    public MessagingBuilder Configure(Action<MessagingOptions> configure)
    {
        Services.PostConfigure(configure);
        return this;
    }
}

internal static class MessagingServices
{
    /// <summary>"kafka", "servicebus", "inMemory" or the transport's type name.</summary>
    public static string BrokerOf(IMessageTransport transport) => transport.GetType().Name switch
    {
        var n when n.Contains("Kafka", StringComparison.Ordinal) => "kafka",
        var n when n.Contains("ServiceBus", StringComparison.Ordinal) => "servicebus",
        var n when n.Contains("InMemory", StringComparison.Ordinal) => "inMemory",
        var n when n.Contains("InProcess", StringComparison.Ordinal) => "in-process",
        var n => n,
    };

    public static IMessageTransport Transport(IServiceProvider services) =>
        services.GetService<IMessageTransport>()
        ?? throw new InvalidOperationException(
            "Messaging: no broker configured. Call UseInMemory(), UseKafka(...) (Stratum.Messaging.Kafka) or " +
            "UseAzureServiceBus(...) (Stratum.Messaging.AzureServiceBus) after AddStratumMessaging.");
}
