using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace {{Service}}.Api.Tests;

/// <summary>
/// The service running in memory, with test replacements for its external dependencies.
/// Generated parts (e.g. the SQLite database) live in ApiFactory.g.cs. Rows for your tests: SeedTestData, in ApiFactory.Seed.cs.
/// </summary>
public sealed partial class ApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigureServices(services =>
        {
            ConfigureTestServices(services);
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        OnHostCreated(host);
        return host;
    }

    partial void ConfigureTestServices(IServiceCollection services);

    partial void OnHostCreated(IHost host);
}
