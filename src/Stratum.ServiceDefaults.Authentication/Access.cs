using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stratum.ServiceDefaults;

/// <summary>
/// Who can do something ("stratum access", 1.7): anyone, or whoever signed in with one of these roles; with the ones of
/// <see cref="Own"/>, only on what is theirs. An empty rule: nobody but the services of the system.
/// </summary>
public sealed class AccessRule
{
    /// <summary>In place of a role: any signed-in user.</summary>
    public const string SignedIn = "*";

    /// <summary>Without signing in (only for reads).</summary>
    public bool Public { get; init; }

    /// <summary>Roles that can do it on every row.</summary>
    public IReadOnlyList<string> All { get; init; } = [];

    /// <summary>Roles that can do it only on their own rows.</summary>
    public IReadOnlyList<string> Own { get; init; } = [];

    /// <summary>The same, only for who can do it on every row (never public): the history, your endpoints without a rule.</summary>
    public AccessRule OnlyAll() => new() { All = All };
}

/// <summary>What the request can see, once its rule is checked: everything, or only the rows of its user.</summary>
public sealed class AccessScope
{
    private object? _only;

    internal void Limit(object only) => _only = only;

    /// <summary>The values of the owner's field that are this user's (none: nothing is theirs); null: everything.</summary>
    public IReadOnlyList<TKey>? Only<TKey>() => _only switch
    {
        null => null,
        IReadOnlyList<TKey> keys => keys,
        _ => throw new InvalidOperationException($"The rows of this request belong to a {_only.GetType()}, not to a {typeof(TKey)}."),
    };
}

/// <summary>Whose each row is: the claim that says who the user is, and how to know the owner of a row.</summary>
/// <param name="claim">"sub", "email" (only if the provider says it is verified), "preferred_username"...</param>
/// <param name="keys">The values of the owner's field that belong to the user with that claim.</param>
/// <param name="ownerOf">The owner's field of a row (false: there is no such row).</param>
public sealed class Ownership<TKey>(
    string claim,
    Func<HttpContext, string, Task<IReadOnlyList<TKey>>> keys,
    Func<HttpContext, Guid, Task<(bool Found, object? Owner)>> ownerOf)
    where TKey : notnull
{
    // An address or a user name is the same in capitals; what identifies a user (sub) is exact.
    internal bool IgnoresCase => claim is "email" or "preferred_username";

    internal string Claim => claim;

    internal async Task<IReadOnlyList<TKey>> KeysAsync(HttpContext http)
    {
        var value = http.User.FindFirst(claim)?.Value;
        if (string.IsNullOrWhiteSpace(value) || (claim == "email" && !EmailCounts(http)))
        {
            return [];
        }

        return await keys(http, IgnoresCase ? value.Trim().ToLowerInvariant() : value).ConfigureAwait(false);
    }

    internal Task<(bool Found, object? Owner)> OwnerOfAsync(HttpContext http, Guid id) => ownerOf(http, id);

    internal bool IsMine(IReadOnlyList<TKey> mine, object? owner) => owner is not null && mine.Any(key =>
        key is string text ? string.Equals(text, owner as string, IgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) : key.Equals(owner));

    // Anyone can write someone else's address when registering: it only counts once the provider has checked it.
    internal static bool EmailCounts(HttpContext http) =>
        string.Equals(http.User.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase)
        || http.RequestServices.GetService<IOptions<StratumAuthOptions>>()?.Value.TrustEmail == true;
}

/// <summary>The roles of the signed-in user, wherever the provider puts them.</summary>
public static class AccessRoles
{
    /// <summary>The claim of the system's own services (their clients of "stratum identity"): they can do everything.</summary>
    public const string ServiceClaim = "stratum_service";

    public static bool IsService(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return string.Equals(user.FindFirst(ServiceClaim)?.Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>realm_access.roles (Keycloak), roles (Entra ID, Auth0) and role.</summary>
    public static IReadOnlySet<string> Of(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in user.Claims)
        {
            if (claim.Type is "roles" or "role" or ClaimTypes.Role)
            {
                roles.Add(claim.Value);
            }
            else if (claim.Type == "realm_access")
            {
                foreach (var role in RealmRoles(claim.Value))
                {
                    roles.Add(role);
                }
            }
        }

        return roles;
    }

    private static IEnumerable<string> RealmRoles(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array
                ? [.. roles.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>The rules on the endpoints. They run before the endpoint's code: what isn't allowed never reaches it.</summary>
public static class AccessEndpoints
{
    private enum Verdict { All, Own, SignIn, Refused }

    /// <summary>Marks an endpoint that already has its rule, for <see cref="AllowByDefault"/>.</summary>
    private sealed class HasRule;

    /// <summary>The endpoint is for who the rule says (its "own" roles need one of the others, that know whose each row is).</summary>
    public static RouteHandlerBuilder Allow(this RouteHandlerBuilder endpoint, AccessRule rule) =>
        With(endpoint, rule, async (context, next, verdict) => verdict == Verdict.All ? await next(context).ConfigureAwait(false) : Refuse(context.HttpContext));

    /// <summary>A list: who only sees theirs gets only theirs (the endpoint filters with <see cref="AccessScope.Only{TKey}"/>).</summary>
    public static RouteHandlerBuilder AllowList<TKey>(this RouteHandlerBuilder endpoint, AccessRule rule, Ownership<TKey> owner)
        where TKey : notnull =>
        With(endpoint, rule, async (context, next, verdict) =>
        {
            if (verdict == Verdict.Own)
            {
                context.HttpContext.RequestServices.GetRequiredService<AccessScope>().Limit(await owner.KeysAsync(context.HttpContext).ConfigureAwait(false));
            }

            return await next(context).ConfigureAwait(false);
        });

    /// <summary>An endpoint over the row {id}: somebody else's doesn't exist for who only sees theirs (404).</summary>
    public static RouteHandlerBuilder AllowOne<TKey>(this RouteHandlerBuilder endpoint, AccessRule rule, Ownership<TKey> owner)
        where TKey : notnull =>
        With(endpoint, rule, async (context, next, verdict) =>
            verdict == Verdict.All || await IsMineAsync(context.HttpContext, owner).ConfigureAwait(false) ? await next(context).ConfigureAwait(false) : Results.NotFound());

    /// <summary>
    /// A new row: who only sees theirs can leave the owner out (it's them), and can't put anybody else's. Who sees everything
    /// has to say whose it is, when the field is required.
    /// </summary>
    public static RouteHandlerBuilder AllowNew<TKey, TRequest>(
        this RouteHandlerBuilder endpoint, AccessRule rule, Ownership<TKey> owner, string field, bool required, Func<TRequest, object?> get, Func<TRequest, TKey, TRequest> set)
        where TKey : notnull =>
        With(endpoint, rule, async (context, next, verdict) =>
            await OwnerInBodyAsync(context, verdict, owner, field, required, get, set).ConfigureAwait(false) ?? await next(context).ConfigureAwait(false));

    /// <summary>A change of the row {id}: the row has to be theirs, and to stay theirs.</summary>
    public static RouteHandlerBuilder AllowChange<TKey, TRequest>(
        this RouteHandlerBuilder endpoint, AccessRule rule, Ownership<TKey> owner, string field, bool required, Func<TRequest, object?> get, Func<TRequest, TKey, TRequest> set)
        where TKey : notnull =>
        With(endpoint, rule, async (context, next, verdict) =>
            verdict == Verdict.Own && !await IsMineAsync(context.HttpContext, owner).ConfigureAwait(false)
                ? Results.NotFound()
                : await OwnerInBodyAsync(context, verdict, owner, field, required, get, set).ConfigureAwait(false) ?? await next(context).ConfigureAwait(false));

    /// <summary>
    /// The endpoints of the group without a rule of their own (yours): for who <paramref name="rule"/> says. Another rule for one:
    /// <c>.Allow(...)</c>; for everybody, <c>.AllowAnonymous()</c>.
    /// </summary>
    public static RouteGroupBuilder AllowByDefault(this RouteGroupBuilder group, AccessRule rule)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(rule);
        group.AddEndpointFilter(async (context, next) =>
        {
            var metadata = context.HttpContext.GetEndpoint()?.Metadata;
            return metadata?.GetMetadata<HasRule>() is not null
                   || metadata?.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null
                   || Decide(context.HttpContext, rule) == Verdict.All
                ? await next(context).ConfigureAwait(false)
                : Refuse(context.HttpContext);
        });
        return group;
    }

    /// <summary>Any endpoint (the service's MCP tools): only for who can do everything these rules cover.</summary>
    public static TBuilder AllowOnlyAll<TBuilder>(this TBuilder endpoint, params AccessRule[] rules)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(rules);
        endpoint.RequireAuthorization(policy => policy.RequireAuthenticatedUser().RequireAssertion(context =>
            AccessRoles.IsService(context.User) || rules.All(rule => Holds(AccessRoles.Of(context.User), rule.All))));
        return endpoint;
    }

    private static RouteHandlerBuilder With(
        RouteHandlerBuilder endpoint, AccessRule rule, Func<EndpointFilterInvocationContext, EndpointFilterDelegate, Verdict, ValueTask<object?>> allowed)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(rule);
        endpoint.WithMetadata(new HasRule());
        if (rule.Public)
        {
            endpoint.AllowAnonymous();
        }

        return endpoint.AddEndpointFilter(async (context, next) => Decide(context.HttpContext, rule) switch
        {
            Verdict.SignIn => Results.Unauthorized(),
            Verdict.Refused => Refuse(context.HttpContext),
            var verdict => await allowed(context, next, verdict).ConfigureAwait(false),
        });
    }

    private static Verdict Decide(HttpContext http, AccessRule rule)
    {
        if (rule.Public)
        {
            return Verdict.All;
        }

        if (http.User.Identity?.IsAuthenticated != true)
        {
            return Verdict.SignIn;
        }

        var roles = AccessRoles.Of(http.User);
        return AccessRoles.IsService(http.User) || Holds(roles, rule.All) ? Verdict.All
            : Holds(roles, rule.Own) ? Verdict.Own
            : Verdict.Refused;
    }

    private static bool Holds(IReadOnlySet<string> roles, IReadOnlyList<string> wanted) => wanted.Any(role => role == AccessRule.SignedIn || roles.Contains(role));

    private static async Task<bool> IsMineAsync<TKey>(HttpContext http, Ownership<TKey> owner)
        where TKey : notnull
    {
        if (!Guid.TryParse(http.Request.RouteValues["id"]?.ToString(), out var id))
        {
            return false;
        }

        var mine = await owner.KeysAsync(http).ConfigureAwait(false);
        return mine.Count > 0 && await owner.OwnerOfAsync(http, id).ConfigureAwait(false) is (true, var of) && owner.IsMine(mine, of);
    }

    private static async Task<IResult?> OwnerInBodyAsync<TKey, TRequest>(
        EndpointFilterInvocationContext context, Verdict verdict, Ownership<TKey> owner, string field, bool required, Func<TRequest, object?> get, Func<TRequest, TKey, TRequest> set)
        where TKey : notnull
    {
        var at = Enumerable.Range(0, context.Arguments.Count).FirstOrDefault(i => context.Arguments[i] is TRequest, -1);
        if (at < 0)
        {
            return verdict == Verdict.All ? null : Refuse(context.HttpContext);
        }

        var request = (TRequest)context.Arguments[at]!;
        var given = get(request);
        var missing = given is null or "" || given is Guid id && id == Guid.Empty;
        if (verdict == Verdict.All)
        {
            return missing && required && given is not Guid
                ? Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [$"The {field} field is required."] })
                : null;
        }

        var mine = await owner.KeysAsync(context.HttpContext).ConfigureAwait(false);
        if (mine.Count == 0)
        {
            return Refuse(context.HttpContext, owner.Claim == "email" && !Ownership<TKey>.EmailCounts(context.HttpContext)
                ? "Tu correo no está verificado."
                : $"No hay ninguna ficha tuya a la que ponerlo ({field}).");
        }

        if (missing && mine.Count == 1)
        {
            context.Arguments[at] = set(request, mine[0]);
            return null;
        }

        return missing ? Results.ValidationProblem(new Dictionary<string, string[]> { [field] = ["Tienes más de uno: di cuál."] })
            : owner.IsMine(mine, given) ? null
            : Refuse(context.HttpContext, $"Solo puedes hacerlo a tu nombre ({field}).");
    }

    private static IResult Refuse(HttpContext http, string? detail = null)
    {
        Log.Refused(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Stratum.Access"),
            http.GetEndpoint()?.DisplayName ?? http.Request.Path, http.User.FindFirst("sub")?.Value ?? "?", string.Join(", ", AccessRoles.Of(http.User)));
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "No tienes permiso", detail: detail ?? "Tu usuario no puede hacer esto.");
    }
}

internal static partial class Log
{
    [LoggerMessage(Level = LogLevel.Information, Message = "{Endpoint}: refused to {User} (roles: {Roles})")]
    public static partial void Refused(ILogger logger, string endpoint, string user, string roles);
}
