using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Stratum.ServiceDefaults;

internal static class ProblemDetailsExtensions
{
    /// <summary>
    /// Every error leaves the service with the same shape: <c>application/problem+json</c> (RFC 9457)
    /// including <c>traceId</c> and <c>correlationId</c>, so a client can always quote them in a bug report.
    /// </summary>
    public static IServiceCollection AddStratumProblemDetails(this IServiceCollection services) =>
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            var http = context.HttpContext;
            context.ProblemDetails.Instance ??= $"{http.Request.Method} {http.Request.Path}";
            context.ProblemDetails.Extensions.TryAdd("traceId", Activity.Current?.Id ?? http.TraceIdentifier);

            if (http.Items.TryGetValue(CorrelationIdMiddleware.ItemKey, out var correlationId))
            {
                context.ProblemDetails.Extensions.TryAdd("correlationId", correlationId);
            }

            // In Development, a 500 says what failed (the exception and its inner ones, and where): whoever called
            // (Scalar, a test, the backoffice) sees it without opening the logs. Never outside Development.
            if (context.Exception is { } exception && (context.ProblemDetails.Status ?? http.Response.StatusCode) >= 500
                && http.RequestServices.GetService<IHostEnvironment>()?.IsDevelopment() == true)
            {
                context.ProblemDetails.Extensions.TryAdd("exception", Describe(exception));
            }
        });

    /// <summary>"InvalidOperationException: … → PostgresException: …", then the first frames of the stack.</summary>
    private static string Describe(Exception exception)
    {
        var chain = new List<string>();
        for (var current = exception; current is not null && chain.Count < 5; current = current.InnerException)
        {
            chain.Add($"{current.GetType().Name}: {current.Message}");
        }

        var frames = (exception.StackTrace ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(4);
        return string.Join(" → ", chain) + (frames.Any() ? " | " + string.Join(" | ", frames) : string.Empty);
    }
}
