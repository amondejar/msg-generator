using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Stratum.ServiceDefaults;

/// <summary>
/// "ServiceIdentity" configuration section: who this service is for the others, when it calls them on its own account and not a
/// user's (OAuth client credentials). Without it, its calls go without a token.
/// </summary>
public sealed class ServiceIdentityOptions
{
    public const string SectionName = "ServiceIdentity";

    /// <summary>OIDC issuer: the same as the others' Auth:Authority.</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>A secret: an environment variable (ServiceIdentity__ClientSecret), never appsettings.json.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Only if the provider asks for one (Entra ID: api://.../.default).</summary>
    public string? Scope { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}

/// <summary>The token of this service, asked to the provider when needed and kept until it's about to expire (singleton).</summary>
public sealed class ServiceTokens(IHttpClientFactory clients, IOptionsMonitor<ServiceIdentityOptions> options, TimeProvider time) : IDisposable
{
    internal const string HttpClientName = "stratum-service-identity";

    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _token;
    private DateTimeOffset _until;

    /// <returns>Null when the service has no identity configured.</returns>
    /// <exception cref="HttpRequestException">The provider doesn't give it: it isn't up, or it doesn't know this client.</exception>
    public async Task<string?> GetAsync(CancellationToken cancellationToken = default)
    {
        var identity = options.CurrentValue;
        if (!identity.IsConfigured)
        {
            return null;
        }

        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is not null && time.GetUtcNow() < _until)
            {
                return _token;
            }

            var http = clients.CreateClient(HttpClientName);
            var authority = identity.Authority!.TrimEnd('/');
            var provider = await http.GetFromJsonAsync<Provider>(new Uri($"{authority}/.well-known/openid-configuration"), cancellationToken).ConfigureAwait(false);
            if (provider?.TokenEndpoint is not { Length: > 0 } endpoint)
            {
                throw new HttpRequestException($"{authority} doesn't say where to ask for tokens.");
            }

            Dictionary<string, string> form = new() { ["grant_type"] = "client_credentials", ["client_id"] = identity.ClientId!, ["client_secret"] = identity.ClientSecret! };
            if (!string.IsNullOrWhiteSpace(identity.Scope))
            {
                form["scope"] = identity.Scope;
            }

            using var content = new FormUrlEncodedContent(form);
            using var response = await http.PostAsync(new Uri(endpoint), content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{authority} answered {(int)response.StatusCode} to the client {identity.ClientId}: it doesn't exist there, its secret is another, or it can't sign in on its own account.", null, response.StatusCode);
            }

            var token = await response.Content.ReadFromJsonAsync<Token>(cancellationToken).ConfigureAwait(false);
            _token = token?.AccessToken is { Length: > 0 } access ? access : throw new HttpRequestException($"{authority} answered without a token.");
            _until = time.GetUtcNow().AddSeconds(Math.Max(0, token.ExpiresIn - 30));
            return _token;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The next one is asked again (the other service didn't take this one).</summary>
    internal void Forget() => _token = null;

    public void Dispose() => _one.Dispose();

    private sealed record Provider([property: JsonPropertyName("token_endpoint")] string? TokenEndpoint);

    private sealed record Token([property: JsonPropertyName("access_token")] string? AccessToken, [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

public static class ServiceIdentityExtensions
{
    /// <summary>
    /// The calls of this HttpClient carry this service's own token ("ServiceIdentity"), unless they already have an Authorization
    /// header. For the calls it makes on its own account (a copy's initial load, a job); what a user asks for goes with the user's.
    /// </summary>
    public static IHttpClientBuilder AddServiceIdentity(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddOptions<ServiceIdentityOptions>().BindConfiguration(ServiceIdentityOptions.SectionName);
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(ServiceTokens.HttpClientName);
        services.TryAddSingleton<ServiceTokens>();
        services.TryAddTransient<ServiceIdentityHandler>();
        return builder.AddHttpMessageHandler<ServiceIdentityHandler>();
    }

    private sealed class ServiceIdentityHandler(ServiceTokens tokens) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.Contains("Authorization") ? null : await tokens.GetAsync(cancellationToken).ConfigureAwait(false);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (token is not null && response.StatusCode == HttpStatusCode.Unauthorized)
            {
                tokens.Forget();
            }

            return response;
        }
    }
}
