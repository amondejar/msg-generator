using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stratum.ServiceDefaults.Tests;

/// <summary>The permissions of "stratum access": by roles, only with their own, and without signing in.</summary>
public sealed class AccessTests
{
    private static readonly AccessRule Staff = new() { All = ["employee"] };
    private static readonly AccessRule Customers = new() { All = ["employee"], Own = ["customer"] };

    private static readonly Dictionary<Guid, string> Rows = new()
    {
        [Guid.Parse("00000000-0000-0000-0000-000000000001")] = "Ana@Shop.test",
        [Guid.Parse("00000000-0000-0000-0000-000000000002")] = "eva@shop.test",
    };

    // Who has two names of theirs has to say which one.
    private static readonly Ownership<string> Owner = new(
        "email",
        (_, value) => Task.FromResult<IReadOnlyList<string>>(value == "two@shop.test" ? ["a@shop.test", "b@shop.test"] : [value]),
        (_, id) => Task.FromResult((Rows.ContainsKey(id), (object?)Rows.GetValueOrDefault(id))));

    [Fact]
    public async Task WithoutSigningInOnlyWhatIsPublic()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/courts", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(new Uri("/orders", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(new Uri("/mine", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task EachRoleDoesItsOwnThing()
    {
        await using var app = await StartAsync();
        using var employee = As(app, "boss@shop.test", "{\"roles\":[\"offline_access\",\"Employee\"]}");
        using var customer = As(app, "ana@shop.test", "{\"roles\":[\"customer\"]}");
        using var nobody = As(app, "x@shop.test", "not json");

        Assert.Equal("Ana@Shop.test,eva@shop.test", await employee.GetStringAsync(new Uri("/orders", UriKind.Relative)));
        Assert.Equal("Ana@Shop.test", await customer.GetStringAsync(new Uri("/orders", UriKind.Relative)));
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync(new Uri("/orders", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customer.GetAsync(Order(1))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await customer.GetAsync(Order(2))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await customer.GetAsync(Order(3))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.DeleteAsync(Order(1))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.DeleteAsync(Order(1))).StatusCode);
    }

    [Fact]
    public async Task SomethingNewIsOfWhoeverCreatesIt()
    {
        await using var app = await StartAsync();
        using var employee = As(app, "boss@shop.test", "{\"roles\":[\"employee\"]}");
        using var customer = As(app, "Ana@shop.test", "{\"roles\":[\"customer\"]}");
        using var two = As(app, "two@shop.test", "{\"roles\":[\"customer\"]}");
        var orders = new Uri("/orders", UriKind.Relative);

        Assert.Equal("\"ana@shop.test\"", await (await customer.PostAsJsonAsync(orders, new { number = "1" })).Content.ReadAsStringAsync());
        Assert.Equal("\"ANA@shop.test\"", await (await customer.PostAsJsonAsync(orders, new { number = "1", customer = "ANA@shop.test" })).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PostAsJsonAsync(orders, new { number = "1", customer = "eva@shop.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await two.PostAsJsonAsync(orders, new { number = "1" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await two.PostAsJsonAsync(orders, new { number = "1", customer = "b@shop.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await employee.PostAsJsonAsync(orders, new { number = "1" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.PostAsJsonAsync(orders, new { number = "1", customer = "eva@shop.test" })).StatusCode);

        // A change: it has to be theirs, and to stay theirs.
        Assert.Equal(HttpStatusCode.OK, (await customer.PutAsJsonAsync(Order(1), new { number = "2" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PutAsJsonAsync(Order(1), new { number = "2", customer = "eva@shop.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await customer.PutAsJsonAsync(Order(2), new { number = "2", customer = "ana@shop.test" })).StatusCode);
    }

    [Fact]
    public async Task AnAddressCountsOnceItIsVerified()
    {
        await using var app = await StartAsync();
        using var customer = As(app, "ana@shop.test", "{\"roles\":[\"customer\"]}", verified: false);

        Assert.Equal(string.Empty, await customer.GetStringAsync(new Uri("/orders", UriKind.Relative)));
        Assert.Equal(HttpStatusCode.NotFound, (await customer.GetAsync(Order(1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PostAsJsonAsync(new Uri("/orders", UriKind.Relative), new { number = "1" })).StatusCode);

        await using var trusting = await StartAsync(trustEmail: true);
        using var trusted = As(trusting, "ana@shop.test", "{\"roles\":[\"customer\"]}", verified: false);
        Assert.Equal(HttpStatusCode.OK, (await trusted.GetAsync(Order(1))).StatusCode);
    }

    [Fact]
    public async Task TheSystemsServicesDoEverythingAndYourEndpointsAreForTheStaff()
    {
        await using var app = await StartAsync();
        using var service = As(app, "service", realm: null, service: true);
        using var customer = As(app, "ana@shop.test", "{\"roles\":[\"customer\"]}");
        using var employee = As(app, "boss@shop.test", "{\"roles\":[\"employee\"]}");
        var mine = new Uri("/mine", UriKind.Relative);

        Assert.Equal("Ana@Shop.test,eva@shop.test", await service.GetStringAsync(new Uri("/orders", UriKind.Relative)));
        Assert.Equal(HttpStatusCode.OK, (await service.GetAsync(mine)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync(mine)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync(mine)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customer.GetAsync(new Uri("/said", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync(new Uri("/tools", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync(new Uri("/tools", UriKind.Relative))).StatusCode);
    }

    private sealed record NewOrder(string Number, string? Customer);

    private static Uri Order(int id) => new($"/orders/00000000-0000-0000-0000-00000000000{id}", UriKind.Relative);

    private static Task<WebApplication> StartAsync(bool trustEmail = false) => TestApp.StartAsync(
        builder =>
        {
            builder.AddStratumAuthentication();
            builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, Headers>("Test", _ => { });
        },
        app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapGet("/courts", () => "all").Allow(new AccessRule { Public = true });
            var orders = app.MapGroup(string.Empty).AllowByDefault(Staff);
            orders.MapGet("/orders", (AccessScope access) => string.Join(',', Rows.Values.Where(v => access.Only<string>() is not { } own || own.Contains(v.ToLowerInvariant())))).AllowList(Customers, Owner);
            orders.MapGet("/orders/{id:guid}", (Guid id) => Rows[id]).AllowOne(Customers, Owner);
            orders.MapDelete("/orders/{id:guid}", (Guid id) => Rows[id]).Allow(Staff);
            orders.MapPost("/orders", (NewOrder order) => Results.Json(order.Customer))
                .AllowNew<string, NewOrder>(Customers, Owner, "Customer", required: true, o => o.Customer, (o, mine) => o with { Customer = mine });
            orders.MapPut("/orders/{id:guid}", (Guid id, NewOrder order) => Results.Json(order.Customer))
                .AllowChange<string, NewOrder>(Customers, Owner, "Customer", required: true, o => o.Customer, (o, mine) => o with { Customer = mine });
            orders.MapGet("/mine", () => "yours");
            orders.MapGet("/said", () => "yours too").Allow(new AccessRule { All = [AccessRule.SignedIn] });
            app.MapGet("/tools", () => "tools").AllowOnlyAll(Staff, Customers);
        },
        new Dictionary<string, string?> { ["Auth:Authority"] = "https://id.shop.test/realms/shop", ["Auth:Audience"] = "orders", ["Auth:TrustEmail"] = trustEmail ? "true" : "false" });

    private static HttpClient As(WebApplication app, string email, string? realm, bool verified = true, bool service = false)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Email", email);
        client.DefaultRequestHeaders.Add("X-Verified", verified ? "true" : "false");
        if (realm is not null)
        {
            client.DefaultRequestHeaders.Add("X-Realm", realm);
        }

        if (service)
        {
            client.DefaultRequestHeaders.Add("X-Service", "true");
        }

        return client;
    }

    /// <summary>Who calls, from the test's headers, with the claims of a Keycloak token.</summary>
    private sealed class Headers(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Email", out var email))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new("sub", "1"), new("email", email.ToString()), new("email_verified", Request.Headers["X-Verified"].ToString()) };
            if (Request.Headers.TryGetValue("X-Realm", out var realm))
            {
                claims.Add(new Claim("realm_access", realm.ToString(), "JSON"));
            }

            if (Request.Headers.ContainsKey("X-Service"))
            {
                claims.Add(new Claim(AccessRoles.ServiceClaim, "true"));
            }

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), "Test")));
        }
    }
}
