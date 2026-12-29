using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Stratum.ServiceDefaults.Tests;

/// <summary>The services' own sign-in: a token of the provider in their calls, asked once, and only when there's an identity.</summary>
public sealed class ServiceIdentityTests
{
    [Fact]
    public async Task ItsCallsCarryItsTokenAskedOnlyOnce()
    {
        using var network = new Network();
        await using var services = Services(network, configured: true);
        var http = services.GetRequiredService<IHttpClientFactory>().CreateClient("others");

        await http.GetAsync(new Uri("http://players/api/v1/players"));
        await http.GetAsync(new Uri("http://players/api/v1/players?page=2"));

        Assert.Equal("Bearer token-1|Bearer token-1", string.Join('|', network.Seen));
        Assert.Equal(1, network.Tokens);
        Assert.Contains("grant_type=client_credentials", network.LastForm, StringComparison.Ordinal);
        Assert.Contains("client_id=shop-service-orders", network.LastForm, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAnIdentityTheyGoAsTheyAre()
    {
        using var network = new Network();
        await using var services = Services(network, configured: false);

        await services.GetRequiredService<IHttpClientFactory>().CreateClient("others").GetAsync(new Uri("http://players/api/v1/players"));

        Assert.Equal(string.Empty, Assert.Single(network.Seen));
        Assert.Equal(0, network.Tokens);
    }

    [Fact]
    public async Task AnAuthorizationOfYoursStays()
    {
        using var network = new Network();
        await using var services = Services(network, configured: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("http://players/api/v1/players"));
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer mine");

        await services.GetRequiredService<IHttpClientFactory>().CreateClient("others").SendAsync(request);

        Assert.Equal("Bearer mine", Assert.Single(network.Seen));
        Assert.Equal(0, network.Tokens);
    }

    [Fact]
    public async Task ARejectedTokenIsAskedAgainNextTime()
    {
        using var network = new Network { Answer = HttpStatusCode.Unauthorized };
        await using var services = Services(network, configured: true);
        var http = services.GetRequiredService<IHttpClientFactory>().CreateClient("others");

        await http.GetAsync(new Uri("http://players/api/v1/players"));
        await http.GetAsync(new Uri("http://players/api/v1/players"));

        Assert.Equal("Bearer token-1|Bearer token-2", string.Join('|', network.Seen));
    }

    [Fact]
    public async Task AClientTheProviderDoesntKnowIsSaidByName()
    {
        using var network = new Network { TokenAnswer = HttpStatusCode.Unauthorized };
        await using var services = Services(network, configured: true);

        var problem = await Assert.ThrowsAsync<HttpRequestException>(() => services.GetRequiredService<ServiceTokens>().GetAsync());

        Assert.Contains("shop-service-orders", problem.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider Services(Network network, bool configured)
    {
        var settings = configured
            ? new Dictionary<string, string?>
            {
                ["ServiceIdentity:Authority"] = "http://keycloak/realms/shop",
                ["ServiceIdentity:ClientId"] = "shop-service-orders",
                ["ServiceIdentity:ClientSecret"] = "a-secret-of-the-test",
            }
            : [];
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => new Shared(network)));
        services.AddHttpClient("others").AddServiceIdentity();
        return services.BuildServiceProvider();
    }

    /// <summary>The factory disposes its handlers: the network of the test goes on.</summary>
    private sealed class Shared(Network network) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => network.AnswerAsync(request);
    }

    private sealed class Network : IDisposable
    {
        public List<string> Seen { get; } = [];

        public int Tokens { get; private set; }

        public string LastForm { get; private set; } = string.Empty;

        public HttpStatusCode Answer { get; init; } = HttpStatusCode.OK;

        public HttpStatusCode TokenAnswer { get; init; } = HttpStatusCode.OK;

        public async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/realms/shop/.well-known/openid-configuration":
                    return Json("""{ "token_endpoint": "http://keycloak/realms/shop/token" }""");
                case "/realms/shop/token":
                    LastForm = await request.Content!.ReadAsStringAsync();
                    Tokens++;
                    return TokenAnswer == HttpStatusCode.OK ? Json($$"""{ "access_token": "token-{{Tokens}}", "expires_in": 300 }""") : new HttpResponseMessage(TokenAnswer);
                default:
                    Seen.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(',', values) : string.Empty);
                    return new HttpResponseMessage(Answer);
            }
        }

        public void Dispose()
        {
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
