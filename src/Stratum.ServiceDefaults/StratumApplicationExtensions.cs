using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Stratum.Ddd;

namespace Stratum.ServiceDefaults;

public static class StratumApplicationExtensions
{
    private static readonly Type[] HandlerContracts =
    [
        typeof(ICommandHandler<,>),
        typeof(IQueryHandler<,>),
        typeof(IDomainEventHandler<>),
    ];

    /// <summary>
    /// Registers every command, query and domain event handler found in <paramref name="assemblies"/>
    /// (scoped), plus the <see cref="IDomainEventPublisher"/>. No mediator: endpoints inject the handler they need.
    /// </summary>
    public static IServiceCollection AddStratumApplication(this IServiceCollection services, params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assemblies);

        services.TryAddScoped<IDomainEventPublisher, DomainEventPublisher>();

        var handlers =
            from type in assemblies.SelectMany(a => a.DefinedTypes)
            where type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false }
            from contract in type.ImplementedInterfaces
            where contract.IsGenericType && HandlerContracts.Contains(contract.GetGenericTypeDefinition())
            select (contract, type.AsType());

        foreach (var (contract, implementation) in handlers)
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped(contract, implementation));
        }

        return services;
    }
}

/// <summary>Calls every <see cref="IDomainEventHandler{TEvent}"/> registered for the event's runtime type, in order.</summary>
internal sealed class DomainEventPublisher(IServiceProvider services) : IDomainEventPublisher
{
    private delegate Task Invoker(IServiceProvider services, IDomainEvent domainEvent, CancellationToken cancellationToken);

    private static readonly ConcurrentDictionary<Type, Invoker> Invokers = new();

    public Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        return Invokers.GetOrAdd(domainEvent.GetType(), CreateInvoker)(services, domainEvent, cancellationToken);
    }

    private static Invoker CreateInvoker(Type eventType) =>
        typeof(DomainEventPublisher)
            .GetMethod(nameof(PublishTyped), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(eventType)
            .CreateDelegate<Invoker>();

    private static async Task PublishTyped<TEvent>(IServiceProvider services, IDomainEvent domainEvent, CancellationToken cancellationToken)
        where TEvent : IDomainEvent
    {
        foreach (var handler in services.GetServices<IDomainEventHandler<TEvent>>())
        {
            await handler.HandleAsync((TEvent)domainEvent, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary><see cref="DomainException"/> → 422 Unprocessable Entity, with the rule's message as <c>detail</c>.</summary>
internal sealed class DomainExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not DomainException domainException)
        {
            return false;
        }

        httpContext.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails =
            {
                Status = StatusCodes.Status422UnprocessableEntity,
                Title = "A business rule was violated.",
                Detail = domainException.Message,
            },
        }).ConfigureAwait(false);
    }
}

/// <summary>
/// EF Core's DbUpdateConcurrencyException (someone saved the row after this request read it) → 412 Precondition
/// Failed when the request said which version it had (If-Match), 409 Conflict otherwise. Matched by name: this
/// package doesn't depend on EF Core.
/// </summary>
internal sealed class ConcurrencyExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    private const string ConcurrencyException = "Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException";

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!IsConcurrency(exception))
        {
            return false;
        }

        var status = httpContext.Request.Headers.IfMatch.Count > 0 ? StatusCodes.Status412PreconditionFailed : StatusCodes.Status409Conflict;
        httpContext.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails =
            {
                Status = status,
                Title = "It changed meanwhile.",
                Detail = "Someone else saved it after you read it: reload it and repeat your change.",
            },
        }).ConfigureAwait(false);
    }

    private static bool IsConcurrency(Exception exception)
    {
        for (var type = exception.GetType(); type is not null; type = type.BaseType)
        {
            if (type.FullName == ConcurrencyException)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Two requests with the same unique value at once: both pass the check and the database's unique index rejects the
/// second (DbUpdateException) → 409 Conflict. Matched by name and by the database's code (PostgreSQL 23505, SQL Server
/// 2601 and 2627, SQLite 2067, MongoDB E11000): this package doesn't depend on EF Core.
/// </summary>
internal sealed class UniqueValueExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception.GetType().FullName != "Microsoft.EntityFrameworkCore.DbUpdateException" || !IsRepeated(exception.InnerException))
        {
            return false;
        }

        httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails =
            {
                Status = StatusCodes.Status409Conflict,
                Title = "It already exists.",
                Detail = "Another one with the same unique value was saved first.",
            },
        }).ConfigureAwait(false);
    }

    private static bool IsRepeated(Exception? exception) =>
        exception is System.Data.Common.DbException { SqlState: "23505" }
        || exception?.GetType().Namespace == "MongoDB.Driver" && exception.Message.Contains("E11000", StringComparison.Ordinal)
        || exception?.GetType().Name == "SqlException" && Code(exception, "Number") is 2601 or 2627
        || exception?.GetType().Name == "SqliteException" && Code(exception, "SqliteExtendedErrorCode") is 2067;

    private static int? Code(Exception exception, string property) => exception.GetType().GetProperty(property)?.GetValue(exception) as int?;
}
